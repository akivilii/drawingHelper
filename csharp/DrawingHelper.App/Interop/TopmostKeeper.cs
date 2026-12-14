using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DrawingHelper.App.Interop;

/// <summary>
/// WPF's Topmost can silently drop below a game window (e.g. Minecraft Java) that re-asserts its own
/// z-order. While enabled, this re-applies HWND_TOPMOST when the window loses focus and on a short timer,
/// without activating the window, so focus stays in the game.
/// </summary>
public sealed class TopmostKeeper : IDisposable
{
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private readonly Window _window;
    private readonly DispatcherTimer _timer;
    private bool _enabled;

    public TopmostKeeper(Window window)
    {
        _window = window;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) };
        _timer.Tick += (_, _) => Reassert();
        _window.Deactivated += OnDeactivated;
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (value)
            {
                Reassert();
                _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_enabled) return;
        // Let the other app finish raising its window first, then go back on top.
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, Reassert);
    }

    private void Reassert()
    {
        if (!_enabled || _window.WindowState == WindowState.Minimized) return;
        IntPtr hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
    }

    public void Dispose()
    {
        _timer.Stop();
        _window.Deactivated -= OnDeactivated;
    }
}
