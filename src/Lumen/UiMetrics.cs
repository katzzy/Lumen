namespace Lumen;

/// <summary>
/// Layout numbers shared by the code-behind and the window XAML. The XAML
/// documents the value it uses; the constants here are what the responsive code
/// compares against, so the two cannot drift silently.
/// </summary>
internal static class UiMetrics
{
    /// <summary>Sidebar width when expanded (also the initial value in MainWindow.xaml).</summary>
    public const double SidebarWidth = 256;

    public const double SidebarDividerWidth = 1;

    /// <summary>Sidebar width plus the divider: what the workspace loses when expanded.</summary>
    public const double SidebarWithDividerWidth = SidebarWidth + SidebarDividerWidth;

    /// <summary>Below this window width the sidebar auto-collapses.</summary>
    public const double NarrowWindowWidth = 900;

    public const double ThroughputVisibleWidth = 760;

    public const double CursorVisibilityWidth = 720;

    /// <summary>Workspace width (window minus sidebar) below which the toolbar compacts.</summary>
    public const double CompactWorkspaceWidth = 900;

    /// <summary>Workspace width below which the action buttons are hidden.</summary>
    public const double TinyWorkspaceWidth = 700;

    /// <summary>Workspace width below which the DTR/RTS/DSR indicators are hidden.</summary>
    public const double VeryTinyWorkspaceWidth = 480;

    /// <summary>Width the status bar keeps for identity/throughput/cursor when sizing the message.</summary>
    public const double StatusBarReservedWidth = 360;

    public const double StatusTextMinWidth = 160;

    public const double StatusTextMaxWidth = 540;

    /// <summary>Height reserved at the bottom of the terminal panes for the command bar.</summary>
    public const double CommandBarHeight = 54;
}
