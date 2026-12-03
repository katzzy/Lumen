using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow : Window
{
    private sealed class Workspace(SessionProfile profile, Action requestRefresh)
    {
        public SessionProfile Profile = profile;
        public Guid SavedProfileId = profile.Id;
        public Session Session = new(profile.Encoding, profile.History);
        public bool Demo, Hex;
        public bool IsStart => !Demo && Profile is { Name: "New session", Port: "", Ssh: null };
        public long? Offset;
        public readonly LineInput Input = new();
        private (int Manual, long Link) feedbackStamp;
        private string? linkFeedback;
        public int ManualGeneration;
        public (int Manual, long Link) Stamp => (ManualGeneration, Session.ConnectionGeneration);
        public string Feedback => feedbackStamp == Stamp ? linkFeedback ?? "" : "";
        public void Report((int Manual, long Link) stamp, string? message)
        {
            if (stamp != Stamp) return;
            feedbackStamp = stamp;
            linkFeedback = message;
            requestRefresh();
        }
        public readonly List<string> History = [];
        public int HistoryPosition;
        public CancellationTokenSource? Transfer, Script;
        public TransferProgress? Progress;
        public SftpWindow? Files;
        public long SearchRow = -1;
        public int SearchColumn = -1;
        public string SearchQuery = "";
        public string HexSearchQuery = "";
        public long HexSearchStart = -1;

        public void CancelOperations()
        {
            Transfer?.Cancel();
            Script?.Cancel();
            Input.Reset();
            Files?.Close();
        }
    }

    private readonly DispatcherTimer deviceUpdate = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
    private Workspace? active;
    private readonly HashSet<Task> pendingUiWork = [];
    private PortNotifications? notifications;
    private bool closing, canClose;

    public MainWindow()
    {
        InitializeComponent();
        Console.TextInput += TerminalTextInput;
        Console.PreviewKeyDown += TerminalKey;
        Console.ViewportChanged += (_, _) => SyncScroll();
        Console.ContextMenu = BuildMenu([
            new("Copy selection", Copy), new("Paste", Paste),
            Command("Select visible", Console.SelectVisible)
        ]);
        InputMethod.SetIsInputMethodSuspended(Console, false);
        ShowStart();
        SourceInitialized += (_, _) => notifications = new(this, () => { deviceUpdate.Stop(); deviceUpdate.Start(); });
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            MaximizeGlyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty, maximized ? "RestoreIcon" : "MaximizeIcon");
            MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
            AutomationProperties.SetName(MaximizeButton, (string)MaximizeButton.ToolTip);
        };
        deviceUpdate.Tick += async (_, _) => { deviceUpdate.Stop(); await Run(RefreshPorts); };
        render.Tick += RenderPending;
        ContentRendered += FirstRender;
        Closing += CloseWindow;
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void WindowCloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void WindowResized(object sender, SizeChangedEventArgs e)
    {
        if (Tabs is not null) RequestTabLayout();
    }

    private bool tabLayoutRequested;

    private void RequestTabLayout()
    {
        if (tabLayoutRequested) return;
        tabLayoutRequested = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            tabLayoutRequested = false;
            double room = Math.Floor(TitleBar.ActualWidth - CaptionControls.ActualWidth - ToolsButton.ActualWidth -
                ToolsButton.Margin.Right - HomeButton.ActualWidth - HomeButton.Margin.Right - NewButton.ActualWidth);
            if (RemoteFilesButton.IsVisible) room -= RemoteFilesButton.ActualWidth + RemoteFilesButton.Margin.Right;
            var items = VisibleSessionTabs().ToArray();
            if (items.Length == 0) return;
            const double maxWidth = 220;
            var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
            foreach (var tab in items)
            {
                tab.MaxWidth = maxWidth;
                tab.Measure(unconstrained);
            }

            if (items.Length == 1)
                items[0].MaxWidth = Math.Clamp(room, items[0].MinWidth, maxWidth);
            else if (Tabs.SelectedItem is TabItem selected && items.Sum(tab => tab.DesiredSize.Width) > room)
            {
                var others = items.Where(tab => tab != selected).ToArray();
                double otherMinimum = others.Sum(tab => tab.MinWidth);
                // The strip can scroll when it cannot show every tab at its minimum width.
                double reserve = room >= selected.MinWidth + otherMinimum ? otherMinimum : others.Min(tab => tab.MinWidth);
                double selectedWidth = Math.Clamp(room - reserve, selected.MinWidth, Math.Max(selected.MinWidth, selected.DesiredSize.Width));
                double extra = Math.Max(0, Math.Floor((room - selectedWidth - otherMinimum) / others.Length));
                selected.MaxWidth = selectedWidth;
                foreach (var tab in others) tab.MaxWidth = Math.Min(tab.MinWidth + extra, maxWidth);
            }
            Tabs.UpdateLayout();
            if (Tabs.SelectedItem is TabItem { Visibility: Visibility.Visible } selectedTab) selectedTab.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private async void FirstRender(object? sender, EventArgs args)
    {
        ContentRendered -= FirstRender;
        if (CheckDiagnostics()) return;
        Console.Focus();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        _ = Run(RefreshPorts);
        await Run(LoadSaved);
    }

    private async Task Run(Func<Task> task, Workspace? target = null)
    {
        if (closing) return;
        var tab = target ?? active;
        var stamp = tab?.Stamp ?? default;
        Task? pending = null;
        try
        {
            pending = task();
            pendingUiWork.Add(pending);
            await pending;
        }
        catch (OperationCanceledException ex) { tab?.Report(stamp, "Canceled. " + ex.Message); }
        catch (Exception ex) { tab?.Report(stamp, ex.Message); }
        finally { if (pending is not null) pendingUiWork.Remove(pending); }
        Refresh();
    }

    private void WindowKey(object sender, KeyEventArgs e)
    {
        if ((e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) &&
            Keyboard.FocusedElement is TabItem focused && Tabs.Items.Contains(focused))
        {
            ShowTabMenu(focused, PlacementMode.Bottom);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.F) { CloseCommands(); OpenFind(); e.Handled = true; }
        if (e.Key == Key.T) { CloseCommands(); NewClick(this, e); e.Handled = true; }
        if (e.Key == Key.W && Tabs.SelectedItem is TabItem item)
        {
            _ = Run(() => CloseTab(item));
            e.Handled = true;
        }
        if (e.Key == Key.Tab)
        {
            SelectNextSession();
            e.Handled = true;
        }
    }

    private void SelectNextSession()
    {
        var sessions = VisibleSessionTabs().ToArray();
        if (sessions.Length == 0) return;
        int selected = Array.IndexOf(sessions, Tabs.SelectedItem as TabItem);
        Tabs.SelectedItem = sessions[(selected + 1) % sessions.Length];
    }

    private async void CloseWindow(object? sender, CancelEventArgs e)
    {
        if (canClose) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        if (displayedSession is not null) displayedSession.Changed -= RequestRefresh;
        await Dispatcher.Yield(DispatcherPriority.Normal);
        render.Stop();
        deviceUpdate.Stop();
        notifications?.Dispose();
        var tabs = Tabs.Items.OfType<TabItem>().Select(item => (Workspace)item.Tag).ToArray();
        foreach (var tab in tabs) tab.CancelOperations();
        try
        {
            await Task.WhenAll(tabs.Select(tab => tab.Session.StopAsync()));
            try { await Task.WhenAll(pendingUiWork.ToArray()); }
            catch (Exception) { /* The originating UI handlers report these failures. */ }
        }
        finally { canClose = true; Close(); }
    }
}
