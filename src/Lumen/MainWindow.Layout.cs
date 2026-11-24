using System.Windows;

namespace Lumen;

/// <summary>
/// Responsive window chrome: sidebar collapse, toolbar density and overlay sizing.
/// </summary>
public partial class MainWindow
{
    private void SidebarToggle_Click(object sender, RoutedEventArgs e) =>
        SetSidebarCollapsed(!_sidebarCollapsed, userInitiated: true);

    private void SetSidebarCollapsed(bool collapsed, bool userInitiated = false)
    {
        if (userInitiated) _sidebarManualState = collapsed;
        _sidebarCollapsed = collapsed;
        SidebarColumn.Width = collapsed ? new GridLength(0) : new GridLength(UiMetrics.SidebarWidth);
        SidebarDividerColumn.Width = collapsed ? new GridLength(0) : new GridLength(UiMetrics.SidebarDividerWidth);
        Sidebar.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SidebarDivider.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SidebarToggleButton.ToolTip = collapsed ? "显示会话栏" : "隐藏会话栏";
        UpdateToolbarDensity();
    }

    private void UpdateResponsiveLayout()
    {
        if (!IsLoaded || ActualWidth <= 0) return;

        bool narrow = ActualWidth < UiMetrics.NarrowWindowWidth;
        if (_sidebarManualState is null && narrow != _lastNarrowLayout)
        {
            SetSidebarCollapsed(narrow);
        }
        _lastNarrowLayout = narrow;

        UpdateToolbarDensity();
        ThroughputText.Visibility = ActualWidth >= UiMetrics.ThroughputVisibleWidth ? Visibility.Visible : Visibility.Collapsed;
        CursorText.Visibility = ActualWidth >= UiMetrics.CursorVisibilityWidth ? Visibility.Visible : Visibility.Collapsed;
        StatusText.MaxWidth = Math.Clamp(ActualWidth - UiMetrics.StatusBarReservedWidth, UiMetrics.StatusTextMinWidth, UiMetrics.StatusTextMaxWidth);

        if (OverlayHost.Visibility == Visibility.Visible &&
            OverlayHost.Children.Count > 0 &&
            OverlayHost.Children[0] is FrameworkElement content)
        {
            ApplyOverlaySize(content);
        }
    }

    private void UpdateToolbarDensity()
    {
        if (QuickCommandButton is null) return;
        double workspace = Math.Max(0, ActualWidth - (_sidebarCollapsed ? 0 : UiMetrics.SidebarWithDividerWidth));
        bool compact = workspace < UiMetrics.CompactWorkspaceWidth;
        bool tiny = workspace < UiMetrics.TinyWorkspaceWidth;
        bool veryTiny = workspace < UiMetrics.VeryTinyWorkspaceWidth;
        QuickCommandButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        var actionVisibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        SendBytesButton.Visibility = actionVisibility;
        TransferButton.Visibility = actionVisibility;
        HexToggle.Visibility = actionVisibility;

        var signalVisibility = veryTiny ? Visibility.Collapsed : Visibility.Visible;
        DtrToggle.Visibility = signalVisibility;
        RtsToggle.Visibility = signalVisibility;
        DsrText.Visibility = signalVisibility;
    }

    private void ApplyOverlaySize(FrameworkElement content)
    {
        double width = OverlayHost.ActualWidth > 0 ? OverlayHost.ActualWidth : ActualWidth;
        double height = OverlayHost.ActualHeight > 0 ? OverlayHost.ActualHeight : ActualHeight;
        content.MaxWidth = Math.Max(320, width - 24);
        content.MaxHeight = Math.Max(300, height - 24);
    }

}