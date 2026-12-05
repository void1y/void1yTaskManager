using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace void1yTaskManager;

public partial class MainWindow : Window
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mod, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;

    // процессы
    readonly ObservableCollection<ProcRow> _rows = new();
    readonly Dictionary<int, ProcRow> _byPid = new();
    readonly ListCollectionView? _view;
    string _search = "";

    // датчики
    readonly ObservableCollection<SensorRow> _sensors = new();
    readonly Dictionary<string, SensorRow> _sensorById = new();
    readonly ListCollectionView? _sensorView;
    Dictionary<string, double> _vals = new();

    // оверлей
    OverlayWindow? _overlay;
    readonly List<OverlayChoice> _choices = new();

    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly GameBoost _boost = new();
    readonly AppSettings _settings = AppSettings.Load();
    SystemMonitor? _monitor;
    HwndSource? _src;
    bool _busy, _ready;

    private void Author_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://t.me/void1y") { UseShellExecute = true }); } catch { }
    }

    public MainWindow()
    {
        InitializeComponent();
        ApplyTheme(_settings.Theme);

        // процессы
        ProcList.ItemsSource = _rows;
        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_rows);
        _view.IsLiveSorting = true;
        _view.Filter = o => _search.Length == 0 ||
                            ((ProcRow)o).Name.Contains(_search, StringComparison.OrdinalIgnoreCase);
        ApplySort();

        // датчики (сгруппированы по устройствам)
        SensorList.ItemsSource = _sensors;
        _sensorView = (ListCollectionView)CollectionViewSource.GetDefaultView(_sensors);
        _sensorView.SortDescriptions.Add(new SortDescription("Hardware", ListSortDirection.Ascending));
        _sensorView.SortDescriptions.Add(new SortDescription("Name", ListSortDirection.Ascending));
        _sensorView.GroupDescriptions.Add(new PropertyGroupDescription("Hardware"));
        _sensorView.Filter = o => MatchSensor((SensorRow)o);

        // оверлей: настройки
        foreach (var m in SensorMetrics.All)
        {
            var c = new OverlayChoice { Key = m.Key, Label = m.Label, IsChecked = _settings.OverlayKeys.Contains(m.Key) };
            c.Changed += OnChoicesChanged;
            _choices.Add(c);
        }
        ChoiceList.ItemsSource = _choices;
        OpacitySlider.Value = _settings.OverlayOpacity;
        LockCheck.IsChecked = _settings.OverlayClickThrough;
        switch (_settings.OverlayCorner)
        {
            case 0: CornerTL.IsChecked = true; break;
            case 1: CornerTR.IsChecked = true; break;
            case 2: CornerBL.IsChecked = true; break;
            case 3: CornerBR.IsChecked = true; break;
        }
        _ready = true;

        _timer.Tick += async (_, _) => await TickAsync();
        Loaded += async (_, _) =>
        {
            // инициализация датчиков занимает время — делаем в фоне
            _monitor = await Task.Run(() => new SystemMonitor());
            await TickAsync();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (_src != null) { UnregisterHotKey(_src.Handle, 1); UnregisterHotKey(_src.Handle, 2); }
            _overlay?.Close();
            _monitor?.Dispose();
        };
    }

    // ───── горячие клавиши (работают и из игры) ─────
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _src = (HwndSource)PresentationSource.FromVisual(this);
        _src.AddHook(WndProc);
        RegisterHotKey(_src.Handle, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x4F); // Ctrl+Alt+O
        RegisterHotKey(_src.Handle, 2, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x4C); // Ctrl+Alt+L
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == 1) ToggleOverlay();
            else if (id == 2) LockCheck.IsChecked = LockCheck.IsChecked != true;
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ───── тема ─────
    void ApplyTheme(string theme)
    {
        var md = Application.Current.Resources.MergedDictionaries;
        md[0] = new ResourceDictionary { Source = new Uri($"/void1yTaskManager;component/Themes/{theme}.xaml", UriKind.Relative) };
        ThemeBtn.Content = theme == "Dark" ? "☀" : "☾";
        _settings.Theme = theme;
    }

    void Theme_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(_settings.Theme == "Dark" ? "Light" : "Dark");
        _settings.Save();
    }

    // ───── навигация ─────
    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (NavProcs == null || NavMon == null || NavSensors == null || NavOverlay == null || NavBoost == null ||
            PageProcs == null || PageMon == null || PageSensors == null || PageOverlay == null || PageBoost == null) return;
        PageProcs.Visibility = NavProcs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageMon.Visibility = NavMon.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSensors.Visibility = NavSensors.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageOverlay.Visibility = NavOverlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageBoost.Visibility = NavBoost.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavBoost.IsChecked == true) RefreshBoost();
    }

    // ───── процессы ─────
    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        _search = SearchBox.Text.Trim();
        _view?.Refresh();
    }

    void Sort_Checked(object sender, RoutedEventArgs e) => ApplySort();

    void ApplySort()
    {
        if (_view == null || SortCpu == null || SortMem == null || SortName == null) return;
        _view.SortDescriptions.Clear();
        _view.LiveSortingProperties.Clear();
        string prop = "Cpu";
        var dir = ListSortDirection.Descending;
        if (SortMem.IsChecked == true) prop = "MemMb";
        else if (SortName.IsChecked == true) { prop = "Name"; dir = ListSortDirection.Ascending; }
        _view.SortDescriptions.Add(new SortDescription(prop, dir));
        _view.LiveSortingProperties.Add(prop);
    }

    void EndProc_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ProcRow row) return;
        var ask = MessageBox.Show($"Завершить «{row.Name}» (PID {row.Pid})?\nНесохранённые данные будут потеряны.",
            "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ask != MessageBoxResult.Yes) return;
        try { using var p = Process.GetProcessById(row.Pid); p.Kill(true); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Не удалось завершить", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    // ───── датчики ─────
    bool MatchSensor(SensorRow r)
    {
        if (FilAll?.IsChecked == true) return true;
        if (FilTemp?.IsChecked == true) return r.Category == "temp";
        if (FilLoad?.IsChecked == true) return r.Category == "load";
        if (FilClock?.IsChecked == true) return r.Category == "clock";
        if (FilFan?.IsChecked == true) return r.Category == "fan";
        if (FilPower?.IsChecked == true) return r.Category == "power";
        return true;
    }

    void Filter_Checked(object sender, RoutedEventArgs e) => _sensorView?.Refresh();

    // ───── опрос системы ─────
    async Task TickAsync()
    {
        if (_busy || _monitor == null) return;
        _busy = true;
        try
        {
            var snap = await Task.Run(_monitor.Collect);
            Apply(snap);
        }
        catch { }
        finally { _busy = false; }
    }

    double? V(string key) => _vals.TryGetValue(key, out var v) ? v : null;

    void Apply(Snapshot s)
    {
        // процессы
        var alive = new HashSet<int>();
        foreach (var p in s.Procs)
        {
            alive.Add(p.Pid);
            double mb = p.MemBytes / 1048576.0;
            if (_byPid.TryGetValue(p.Pid, out var row)) { row.Cpu = p.Cpu; row.MemMb = mb; }
            else
            {
                row = new ProcRow { Pid = p.Pid, Name = p.Name, Cpu = p.Cpu, MemMb = mb };
                _byPid[p.Pid] = row;
                _rows.Add(row);
            }
        }
        foreach (var pid in _byPid.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            _rows.Remove(_byPid[pid]);
            _byPid.Remove(pid);
        }

        // датчики
        var seen = new HashSet<string>();
        foreach (var x in s.Sensors)
        {
            if (!seen.Add(x.Id)) continue;
            if (_sensorById.TryGetValue(x.Id, out var sr)) { sr.Value = x.Value; sr.Min = x.Min; sr.Max = x.Max; }
            else
            {
                sr = new SensorRow { Id = x.Id, Hardware = x.Hardware, Name = x.Name, TypeName = x.Type.ToString() };
                sr.Value = x.Value; sr.Min = x.Min; sr.Max = x.Max;
                _sensorById[x.Id] = sr;
                _sensors.Add(sr);
            }
        }
        foreach (var id in _sensorById.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _sensors.Remove(_sensorById[id]);
            _sensorById.Remove(id);
        }

        _vals = SensorMetrics.Compute(s.Sensors, s.RamPercent);

        // шапка и страница «Мониторинг»
        TopStat.Text = $"CPU {s.TotalCpu:F0}%  ·  RAM {s.RamPercent:F0}%";
        CpuVal.Text = $"{s.TotalCpu:F0}%"; CpuBar.Value = s.TotalCpu;
        RamVal.Text = $"{s.RamPercent:F0}%"; RamBar.Value = s.RamPercent;
        RamDetail.Text = $"{s.RamUsedGb:F1} из {s.RamTotalGb:F1} ГБ";
        ShowTemp(CpuTempVal, CpuTempBar, V("cpu_temp"));
        ShowTemp(GpuTempVal, GpuTempBar, V("gpu_temp"));

        // оверлей
        if (_overlay?.IsVisible == true)
        {
            UpdateOverlayValues();
            _overlay.KeepOnTop();
        }
    }

    void ShowTemp(TextBlock label, ProgressBar bar, double? t)
    {
        label.Text = t.HasValue ? $"{t.Value:F0} °C" : "—";
        bar.Value = t ?? 0;
        string key = t >= 85 ? "DangerBrush" : t >= 70 ? "WarnBrush" : "InkBrush";
        label.Foreground = (Brush)FindResource(key);
    }

    // ───── оверлей ─────
    void EnsureOverlay()
    {
        if (_overlay != null) return;
        _overlay = new OverlayWindow { Opacity = _settings.OverlayOpacity, ClickThrough = _settings.OverlayClickThrough };
        _overlay.SizeChanged += (_, _) => PlaceOverlay();
        _overlay.Dragged += () =>
        {
            _settings.OverlayCorner = 4;
            _settings.OverlayLeft = _overlay!.Left;
            _settings.OverlayTop = _overlay.Top;
            _settings.Save();
            CornerTL.IsChecked = false; CornerTR.IsChecked = false;
            CornerBL.IsChecked = false; CornerBR.IsChecked = false;
        };
    }

    void ToggleOverlay()
    {
        if (_overlay != null && _overlay.IsVisible)
        {
            _overlay.Hide();
        }
        else
        {
            EnsureOverlay();
            RebuildOverlayRows();
            UpdateOverlayValues();
            _overlay!.Show();
            PlaceOverlay();
            _overlay.KeepOnTop();
        }
        OverlayToggleBtn.Content = _overlay?.IsVisible == true ? "Скрыть оверлей" : "Показать оверлей";
    }

    void PlaceOverlay()
    {
        if (_overlay == null) return;
        var wa = SystemParameters.WorkArea;
        const double m = 16;
        int c = _settings.OverlayCorner;
        if (c == 4) { _overlay.Left = _settings.OverlayLeft; _overlay.Top = _settings.OverlayTop; return; }
        _overlay.Left = (c == 0 || c == 2) ? wa.Left + m : wa.Right - _overlay.ActualWidth - m;
        _overlay.Top = (c == 0 || c == 1) ? wa.Top + m : wa.Bottom - _overlay.ActualHeight - m;
    }

    void RebuildOverlayRows()
    {
        if (_overlay == null) return;
        _overlay.Rows.Clear();
        foreach (var c in _choices.Where(c => c.IsChecked))
        {
            var info = SensorMetrics.All.First(m => m.Key == c.Key);
            _overlay.Rows.Add(new OverlayRow { Key = c.Key, Label = info.Short });
        }
    }

    void UpdateOverlayValues()
    {
        if (_overlay == null) return;
        foreach (var r in _overlay.Rows)
        {
            if (_vals.TryGetValue(r.Key, out var v))
            {
                r.Text = SensorMetrics.Format(r.Key, v);
                r.Fg = SensorMetrics.ColorFor(r.Key, v);
            }
            else r.Text = "—";
        }
    }

    void OnChoicesChanged()
    {
        if (!_ready) return;
        _settings.OverlayKeys = _choices.Where(c => c.IsChecked).Select(c => c.Key).ToList();
        _settings.Save();
        if (_overlay?.IsVisible == true) { RebuildOverlayRows(); UpdateOverlayValues(); }
    }

    void OverlayToggle_Click(object sender, RoutedEventArgs e) => ToggleOverlay();

    void Lock_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool on = LockCheck.IsChecked == true;
        _settings.OverlayClickThrough = on;
        _settings.Save();
        if (_overlay != null) _overlay.ClickThrough = on;
    }

    void Corner_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.OverlayCorner = CornerTL.IsChecked == true ? 0 : CornerTR.IsChecked == true ? 1 : CornerBL.IsChecked == true ? 2 : 3;
        _settings.Save();
        PlaceOverlay();
    }

    void Opacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        _settings.OverlayOpacity = e.NewValue;
        _settings.Save();
        if (_overlay != null) _overlay.Opacity = e.NewValue;
    }

    // ───── игровой буст ─────
    void RefreshBoost_Click(object sender, RoutedEventArgs e) => RefreshBoost();
    void Game_Selected(object sender, SelectionChangedEventArgs e) { }

    void RefreshBoost()
    {
        var selected = (GameList.SelectedItem as BoostItem)?.Name;
        var previous = (CandList.ItemsSource as IEnumerable<BoostItem>)?.ToDictionary(i => i.Name, i => i.IsChecked, StringComparer.OrdinalIgnoreCase);

        var games = _boost.ScanGames();
        GameList.ItemsSource = games;
        if (selected != null) GameList.SelectedItem = games.FirstOrDefault(g => g.Name == selected);

        CandList.ItemsSource = _boost.ScanCandidates(selected, name =>
            previous != null && previous.TryGetValue(name, out var was) ? was
            : _settings.HasBoostSelection ? _settings.BoostNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            : GameBoost.IsDefault(name));
    }

    async void Boost_Click(object sender, RoutedEventArgs e)
    {
        var items = CandList.ItemsSource as IEnumerable<BoostItem>;
        var names = items?.Where(i => i.IsChecked).Select(i => i.Name).ToList() ?? new();
        var game = (GameList.SelectedItem as BoostItem)?.Name;
        if (names.Count == 0 && game == null)
        {
            ShowStatus("Выберите игру и/или отметьте, что закрыть.");
            return;
        }
        if (names.Count > 0)
        {
            var ask = MessageBox.Show($"Закрыть выбранные приложения ({names.Count})?\nПрограммы с окнами могут спросить про сохранение.",
                "Игровой буст", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ask != MessageBoxResult.Yes) return;
        }
        _settings.BoostNames = names;
        _settings.HasBoostSelection = true;
        _settings.Save();

        BoostBtn.IsEnabled = false;
        ShowStatus("Закрываю приложения…");
        try { ShowStatus(await _boost.EnableAsync(names, game, PrioCheck.IsChecked == true, PowerCheck.IsChecked == true)); }
        catch (Exception ex) { ShowStatus("Ошибка: " + ex.Message); }
        finally { BoostBtn.IsEnabled = true; }
        RefreshBoost();
    }

    void Restore_Click(object sender, RoutedEventArgs e) => ShowStatus(_boost.Restore());

    void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusBox.Visibility = Visibility.Visible;
    }
}
