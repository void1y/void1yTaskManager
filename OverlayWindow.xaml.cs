using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace void1yTaskManager;

public partial class OverlayWindow : Window
{
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public ObservableCollection<OverlayRow> Rows { get; } = new();
    public event Action? Dragged;

    IntPtr _hwnd;
    bool _clickThrough;

    public OverlayWindow()
    {
        InitializeComponent();
        Items.ItemsSource = Rows;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyStyles();
        };
    }

    /// <summary>Если true — мышь «проходит сквозь» окно (клики идут в игру), перетащить его нельзя.</summary>
    public bool ClickThrough
    {
        get => _clickThrough;
        set { _clickThrough = value; ApplyStyles(); }
    }

    void ApplyStyles()
    {
        if (_hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        ex |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;      // не в Alt+Tab, не забирает фокус у игры
        if (_clickThrough) ex |= WS_EX_TRANSPARENT; else ex &= ~WS_EX_TRANSPARENT;
        SetWindowLong(_hwnd, GWL_EXSTYLE, ex);
    }

    /// <summary>Снова поднять поверх остальных окон (игры иногда перебивают Topmost).</summary>
    public void KeepOnTop()
    {
        if (_hwnd != IntPtr.Zero)
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0013); // NOSIZE | NOMOVE | NOACTIVATE
    }

    void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_clickThrough || e.ButtonState != MouseButtonState.Pressed) return;
        DragMove();
        Dragged?.Invoke();
    }
}
