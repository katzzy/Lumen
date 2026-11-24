using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Lumen.Serial;

namespace Lumen;

/// <summary>
/// Win32 interop used by the main window: the window procedure (device-change
/// notifications and the maximized-bounds fix), the DWM backdrop attributes and the
/// P/Invoke declarations they need. Split out of MainWindow.xaml.cs so that file
/// stays about the window itself.
/// </summary>
public partial class MainWindow
{
    private const int WmDeviceChange = 0x0219;
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 2;

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyDwmEffects();
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private void ApplyDwmEffects()
    {
        try
        {
            // 20: immersive dark mode, 33: rounded corners (Windows 11).
            int dark = 1;
            _ = DwmSetWindowAttribute(_hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
            int round = 2;
            _ = DwmSetWindowAttribute(_hwnd, DwmWindowCornerPreference, ref round, sizeof(int));
        }
        catch
        {
            // Windows 10 or older: keep the flat border
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDeviceChange)
        {
            foreach (var tab in _tabs)
            {
                if (tab.Session.Transport is SerialConnection serial) serial.NotifyDevicesChanged();
            }
            _deviceRefreshTimer.Stop();
            _deviceRefreshTimer.Start();
        }
        else if (msg == WmGetMinMaxInfo)
        {
            ApplyMaximizedBounds(hwnd, lParam);
            handled = true;
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Keeps a maximized borderless window inside the monitor work area.
    /// </summary>
    private static void ApplyMaximizedBounds(IntPtr hwnd, IntPtr lParam)
    {
        try
        {
            var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return;

            var work = info.rcWork;
            var screen = info.rcMonitor;
            mmi.ptMaxPosition.X = work.Left - screen.Left;
            mmi.ptMaxPosition.Y = work.Top - screen.Top;
            mmi.ptMaxSize.X = work.Right - work.Left;
            mmi.ptMaxSize.Y = work.Bottom - work.Top;
            mmi.ptMaxTrackSize.X = work.Right - work.Left;
            mmi.ptMaxTrackSize.Y = work.Bottom - work.Top;
            Marshal.StructureToPtr(mmi, lParam, true);
        }
        catch
        {
            // keep the default behavior
        }
    }

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmWindowCornerPreference = 33;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    // Win32 interop layouts, not WPF geometry: System.Windows.Point/Rect use a
    // different layout (size vs right/bottom), so they cannot back these structs.
    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Win32Point ptReserved;
        public Win32Point ptMaxSize;
        public Win32Point ptMaxPosition;
        public Win32Point ptMinTrackSize;
        public Win32Point ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public Win32Rect rcMonitor;
        public Win32Rect rcWork;
        public uint dwFlags;
    }
}
