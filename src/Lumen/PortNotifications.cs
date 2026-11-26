using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Lumen;

internal sealed class PortNotifications : IDisposable
{
    private readonly HwndSource source;
    private readonly Action changed;
    private readonly IntPtr subscription;

    public PortNotifications(Window window, Action changed)
    {
        this.changed = changed;
        var hwnd = new WindowInteropHelper(window).Handle;
        source = HwndSource.FromHwnd(hwnd);
        source.AddHook(WindowMessage);
        var filter = new DeviceInterface
        {
            Size = Marshal.SizeOf<DeviceInterface>(),
            DeviceType = 5,
            Class = new Guid("86e0d1e0-8089-11d0-9ce4-08003e301f73")
        };
        subscription = RegisterDeviceNotification(hwnd, ref filter, 0);
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x219 && wParam.ToInt64() is 7 or 0x8000 or 0x8004)
            changed();
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (subscription != IntPtr.Zero) UnregisterDeviceNotification(subscription);
        source.RemoveHook(WindowMessage);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DeviceInterface
    {
        public int Size, DeviceType, Reserved;
        public Guid Class;
        public short Name;
    }
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterDeviceNotification(IntPtr recipient, ref DeviceInterface filter, int flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(IntPtr notification);
}
