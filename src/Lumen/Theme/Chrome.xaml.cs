using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Lumen.Theme;

public partial class Chrome : ResourceDictionary
{
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmCornerRound = 2;

    private void CloseDialog(object sender, RoutedEventArgs e) =>
        Window.GetWindow((DependencyObject)sender)?.Close();

    private void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window) return;
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        // Windows 11 rounds the window and shadows it; older builds ignore these attributes.
        int round = DwmCornerRound;
        _ = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref round, sizeof(int));
        int dark = 1;
        _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
        int border = 0x00372E2E;
        _ = DwmSetWindowAttribute(handle, DwmBorderColor, ref border, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
}
