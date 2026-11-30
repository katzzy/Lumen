using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Lumen.Core;
using Lumen.Serial;
using Microsoft.Win32;

namespace Lumen;

public partial class MainWindow : Window
{
    private static readonly Geometry MaximizeIcon = Geometry.Parse("M 3.5,3.5 H 12.5 V 12.5 H 3.5 Z");
    private static readonly Geometry RestoreIcon = Geometry.Parse("M 3.5,6.5 H 10.5 V 13.5 H 3.5 Z M 6.5,6.5 V 3.5 H 13.5 V 10.5 H 10.5");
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
        public long SearchRow = -1;
        public int SearchColumn = -1;
        public string SearchQuery = "";
        public string HexSearchQuery = "";
        public long HexSearchStart = -1;
    }

    private readonly DispatcherTimer render = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer deviceUpdate = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
    private string? storePath;
    private Workspace? active;
    private Session? displayedSession;
    private const int RefreshStopped = 0, RefreshRunning = 1, RefreshPending = 2;
    private int refreshState;
    private (SessionProfile Profile, bool Demo, SessionState State, bool Hex, bool Locked, string Detail, string Feedback, string? LogError)? displayedStatus;
    private long displayedReceived = -1;
    private TransferProgress? displayedProgress;
    private readonly HashSet<Task> pendingUiWork = [];
    private string[] devices = [];
    private SessionProfile[] saved = [];
    private PortNotifications? notifications;
    private ContextMenu? openMenu;
    private bool changingScroll, closing, canClose;
    private int portGeneration;

    public MainWindow()
    {
        InitializeComponent();
        Console.TextInput += TerminalTextInput;
        Console.PreviewKeyDown += TerminalKey;
        Console.ViewportChanged += (_, _) => SyncScroll();
        Console.ContextMenu = Menu(
            ("Copy selection", () => Copy()), ("Paste", () => Paste()),
            ("Select visible", () => { Console.SelectVisible(); return Task.CompletedTask; }));
        InputMethod.SetIsInputMethodSuspended(Console, false);
        ShowStart();
        SourceInitialized += (_, _) => notifications = new(this, () => { deviceUpdate.Stop(); deviceUpdate.Start(); });
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            MaximizeGlyph.Data = maximized ? RestoreIcon : MaximizeIcon;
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

    private Workspace AddTab(SessionProfile profile, bool demo = false)
    {
        var tab = new Workspace(profile, RequestRefresh) { Demo = demo };
        var item = new TabItem { Tag = tab };
        UpdateTabHeading(item, tab);
        item.PreviewMouseRightButtonUp += TabMenuClick;
        Tabs.Items.Add(item);
        Tabs.SelectedItem = item;
        return tab;
    }

    private IEnumerable<TabItem> VisibleSessionTabs() =>
        Tabs.Items.OfType<TabItem>().Where(item => item.Visibility == Visibility.Visible);

    private Workspace ShowStart()
    {
        var start = Tabs.Items.OfType<TabItem>().FirstOrDefault(item => item.Tag is Workspace { IsStart: true });
        if (start?.Tag is not Workspace workspace) return AddTab(new());
        Tabs.SelectedItem = start;
        return workspace;
    }

    private void HomeClick(object sender, RoutedEventArgs e)
    {
        ShowStart().Input.Reset();
        Console.Focus();
        Refresh();
    }

    private void UpdateTabHeading(TabItem item, Workspace tab)
    {
        bool start = tab.IsStart;
        item.Header = start ? "Start" : tab.Profile.Name;
        item.Visibility = start ? Visibility.Collapsed : Visibility.Visible;
        item.Uid = start ? "HOME" : tab.Demo ? "DEMO" : tab.Profile.Ssh is not null ? "SSH" : "COM";
        item.ToolTip = start ? "Start a session" : $"{item.Uid} · {tab.Profile.Name}";
        AutomationProperties.SetName(item, (string)item.ToolTip);
        RequestTabLayout();
    }

    private void TabsWheel(object sender, MouseWheelEventArgs e)
    {
        if (Tabs.Template.FindName("TabScroll", Tabs) is not ScrollViewer scroll || scroll.ScrollableWidth <= 0) return;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    private void TabSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Tabs) || Tabs.SelectedItem is not TabItem { Tag: Workspace next }) return;
        if (active is { } old)
        {
            if (old.Input.Mode == PromptMode.Password) old.Input.Reset(PromptMode.Password);
            old.Offset = Console.Following ? null : Console.Offset;
        }
        active = next;
        RequestTabLayout();
        BindTerminal(next);
        SearchPanel.Visibility = Visibility.Collapsed;
        Query.Text = next.Hex ? next.HexSearchQuery : next.SearchQuery;
        Refresh(force: true);
        if (IsLoaded) Console.Focus();
    }

    private async Task RefreshPorts()
    {
        int generation = ++portGeneration;
        string[] found = await Task.Run(WindowsSerial.Ports);
        if (generation != portGeneration || closing) return;
        devices = found;
    }

    private async Task Connect(Workspace tab)
    {
        tab.Report(tab.Stamp, null);
        if (tab.Session.State != SessionState.Offline)
        {
            tab.ManualGeneration++;
            tab.Input.Reset();
            await tab.Session.StopAsync();
            return;
        }
        if (tab.Profile.Ssh is not null)
        {
            PreparePassword(tab);
            return;
        }
        if (!tab.Demo && tab.Profile.Port.Length == 0) throw new InvalidOperationException("Select a COM port first.");
        tab.ManualGeneration++;
        tab.Input.Reset();
        if (tab.Demo)
            await tab.Session.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(
                encoding: tab.Profile.Encoding)), false);
        else
        {
            await tab.Session.StartAsync(token =>
            {
                token.ThrowIfCancellationRequested();
                var profile = Volatile.Read(ref tab.Profile);
                return WindowsSerial.OpenAsync(profile.Port, profile.Settings, token);
            }, tab.Profile.Reconnect);
        }
        Console.Focus();
    }

    private Task ConnectFromMenu(Workspace tab)
    {
        if (tab.Session.State == SessionState.Offline && !tab.Demo && tab.Profile.Ssh is null && tab.Profile.Port.Length == 0)
            return NewSession();
        return Connect(tab);
    }

    private void TabMenuClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TabItem item) return;
        e.Handled = true;
        ShowTabMenu(item, PlacementMode.MousePoint);
    }

    private void ShowTabMenu(TabItem item, PlacementMode placement)
    {
        if (item.Tag is not Workspace tab) return;
        var menu = TabActionsMenu(item, tab);
        OpenMenu(item, menu, placement);
    }

    private ContextMenu TabActionsMenu(TabItem item, Workspace tab)
    {
        var choices = new List<(string, Func<Task>)>
        {
            (tab.Session.State == SessionState.Offline ? "Connect" : "Disconnect", async () =>
            {
                Tabs.SelectedItem = item;
                await Run(() => ConnectFromMenu(tab));
            }),
            ("Session settings…", async () =>
            {
                Tabs.SelectedItem = item;
                await Run(() => EditSessionSettings(tab));
            })
        };
        if (!tab.Demo) choices.Add(("Save session", async () =>
        {
            Tabs.SelectedItem = item;
            await Run(() => SaveProfile(tab));
        }));
        choices.Add(("-", () => Task.CompletedTask));
        choices.Add(("Close tab", () => CloseTab(item)));
        return Menu(choices.ToArray());
    }

    private async void DemoClick(object sender, RoutedEventArgs e) => await Run(OpenDemo);

    private async Task OpenDemo()
    {
        var tab = AddTab(new("Memory demo", Reconnect: false), demo: true);
        await Connect(tab);
    }

    private async void NewClick(object sender, RoutedEventArgs e) => await Run(NewSession);

    private async void CloseTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TabItem item }) await CloseTab(item);
    }

    private async Task CloseTab(TabItem item)
    {
        if (item.Tag is not Workspace { IsStart: false } tab) return;
        await Run(async () =>
        {
            tab.Transfer?.Cancel();
            tab.Script?.Cancel();
            tab.Input.Reset();
            await tab.Session.StopAsync();
            int index = Tabs.Items.IndexOf(item);
            if (index < 0) return;
            if (ReferenceEquals(Tabs.SelectedItem, item))
            {
                var sessions = VisibleSessionTabs().ToArray();
                int current = Array.IndexOf(sessions, item);
                var next = current + 1 < sessions.Length ? sessions[current + 1]
                    : current > 0 ? sessions[current - 1] : null;
                if (next is null) ShowStart();
                else Tabs.SelectedItem = next;
            }
            Tabs.Items.Remove(item);
            RequestTabLayout();
        });
    }

    private async Task EditSessionSettings(Workspace tab)
    {
        if (tab.Session.State != SessionState.Offline)
            throw new InvalidOperationException("Disconnect to edit the profile. The session menu has live baud and line controls.");
        var profile = tab.Profile.Ssh is null ? Form.Edit(this, tab.Profile, devices) : Form.EditSsh(this, tab.Profile);
        if (profile is null) return;
        await ApplyProfile(tab, profile);
        tab.Report(tab.Stamp, "Session settings updated.");
    }

    private async Task ApplyProfile(Workspace tab, SessionProfile profile)
    {
        if (tab.Profile.Encoding != profile.Encoding || tab.Profile.History != profile.History)
        {
            await tab.Session.StopAsync();
            tab.ManualGeneration++;
            tab.Session = new(profile.Encoding, profile.History) { Locked = tab.Session.Locked };
            tab.Offset = null;
        }
        tab.Profile = profile;
        var item = Tabs.Items.OfType<TabItem>().FirstOrDefault(candidate => ReferenceEquals(candidate.Tag, tab));
        if (item is not null) UpdateTabHeading(item, tab);
        if (ReferenceEquals(active, tab)) BindTerminal(tab);
    }

    private void ToggleLock(Workspace tab)
    {
        tab.Session.Locked = !tab.Session.Locked;
        if (tab.Session.Locked) tab.Script?.Cancel();
        tab.Report(tab.Stamp, tab.Session.Locked ? "Session locked. Sending is disabled." : "Session unlocked.");
        Refresh(force: true);
    }

    private void ToggleHex(Workspace tab)
    {
        tab.Hex = !tab.Hex;
        tab.Offset = null;
        BindTerminal(tab);
        Query.Text = tab.Hex ? tab.HexSearchQuery : tab.SearchQuery;
        Console.Focus();
        Refresh(force: true);
    }

    private void BindTerminal(Workspace tab)
    {
        if (displayedSession != tab.Session)
        {
            if (displayedSession is not null) displayedSession.Changed -= RequestRefresh;
            displayedSession = tab.Session;
            displayedSession.Changed += RequestRefresh;
        }
        Console.Bind(tab.Session, tab.Hex, tab.Profile.Highlights, tab.Offset);
    }

    private void RequestRefresh()
    {
        if (Interlocked.Exchange(ref refreshState, RefreshPending) != RefreshStopped) return;
        Dispatcher.InvokeAsync(() => { if (!closing) render.Start(); }, DispatcherPriority.Input);
    }

    private void RenderPending(object? sender, EventArgs args)
    {
        if (Interlocked.CompareExchange(ref refreshState, RefreshRunning, RefreshPending) == RefreshPending)
            Refresh();
        else if (Interlocked.CompareExchange(ref refreshState, RefreshStopped, RefreshRunning) == RefreshRunning)
            render.Stop();
    }

    private void Refresh(bool force = false)
    {
        if (active is not { } tab || closing) return;
        if (Console.UpdateViewport(force)) SyncScroll();
        var session = tab.Session;
        var state = session.State;
        long received = session.Received;
        Query.Tag = tab.Hex ? "Find hexadecimal bytes" : "Find in scrollback";
        DrawPrompt(tab);
        bool showStart = state == SessionState.Offline && received == 0 && tab.IsStart && tab.Input.Mode == PromptMode.None;
        EmptyState.Visibility = showStart ? Visibility.Visible : Visibility.Collapsed;
        StatusBar.Visibility = showStart ? Visibility.Collapsed : Visibility.Visible;
        var status = (tab.Profile, tab.Demo, state, tab.Hex, session.Locked, session.Detail, tab.Feedback, session.LogError);
        if (displayedStatus != status)
        {
            displayedStatus = status;
            UpdateStatus(status);
        }
        if (displayedReceived != received)
        {
            displayedReceived = received;
            Counters.Text = $"RX {received:N0} B";
        }
        var progress = tab.Transfer is null ? null : tab.Progress;
        if (displayedProgress == progress) return;
        displayedProgress = progress;
        TransferBar.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        if (progress is null) return;
        TransferProgressBar.IsIndeterminate = progress.Total is null;
        TransferProgressBar.Maximum = Math.Max(1, progress.Total ?? 1);
        TransferProgressBar.Value = Math.Min(TransferProgressBar.Maximum, progress.Bytes);
        TransferText.Text = $"{progress.Bytes:N0} B · {progress.Retries} retries";
    }

    private void UpdateStatus((SessionProfile Profile, bool Demo, SessionState State, bool Hex, bool Locked,
        string Detail, string Feedback, string? LogError) values)
    {
        var (profile, demo, state, hex, locked, detail, feedback, logError) = values;
        string target = profile.Ssh is { } endpoint ? "SSH " + endpoint.Display : demo ? "Memory loopback" : profile.Port;
        if (profile.Ssh is null && !demo && profile.Port.Length != 0)
        {
            var settings = profile.Settings;
            string stop = settings.StopBits switch { StopBits.OneAndHalf => "1.5", StopBits.Two => "2", _ => "1" };
            target += $"  /  {settings.Baud} baud · {settings.DataBits}{settings.Parity.ToString()[0]}{stop}";
        }
        string status = state == SessionState.Online ? $"{target}  /  {profile.Encoding}" :
            target.Length == 0 ? state.ToString() : $"{state}  /  {target}";
        if (hex) status += "  /  Hex";
        if (locked) status += "  /  Locked";
        string details = string.Join("   ·   ", new[] { detail, feedback, logError }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        string message = details.Length == 0 ? status : status + "   ·   " + details;
        string tone = state switch
        {
            SessionState.Online => "Online",
            SessionState.Connecting or SessionState.Retrying => "Warning",
            _ when detail.Length > 0 => "Error",
            _ => "Muted"
        };
        if (!Equals(StatusDot.Tag, tone))
        {
            StatusDot.Tag = tone;
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, tone);
        }
        if (Status.Text != message)
        {
            Status.Text = message;
            if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(Status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void SyncScroll()
    {
        if (changingScroll || Scroll is null) return;
        changingScroll = true;
        try
        {
            var (first, last) = Console.Bounds();
            Scroll.Minimum = first;
            Scroll.Maximum = last;
            Scroll.ViewportSize = Console.VisibleRows;
            Scroll.LargeChange = Console.VisibleRows;
            Scroll.Value = Console.Offset;
            Scroll.Visibility = first == last ? Visibility.Hidden : Visibility.Visible;
        }
        finally { changingScroll = false; }
    }

    private void ScrollChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!changingScroll && Console is not null) Console.ScrollTo((long)e.NewValue);
    }

    private async Task Run(Func<Task> task)
    {
        if (closing) return;
        var tab = active;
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

    private async void TerminalTextInput(object sender, TextCompositionEventArgs e)
    {
        if (e.Handled || active is not { } tab || e.Text.Length == 0 || char.IsControl(e.Text[0])) return;
        e.Handled = true;
        if (InsertPromptText(tab, e.Text)) return;
        if (tab.IsStart || IsSshConnecting(tab)) return;
        await Run(() => TerminalSend(e.Text));
    }

    private async Task TerminalSend(string text)
    {
        if (active is not { } tab) return;
        var stamp = tab.Stamp;
        try { await tab.Session.SendAsync(tab.Session.Encoding.GetBytes(text)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new IOException("Send failed. " + ex.Message, ex); }
        if (tab.Feedback.StartsWith("Send failed.", StringComparison.Ordinal)) tab.Report(stamp, null);
    }

    private async void TerminalKey(object sender, KeyEventArgs e)
    {
        if (active is not { } tab || e.Key is Key.ImeProcessed or Key.DeadCharProcessed or Key.System) return;
        var modifiers = Keyboard.Modifiers;
        string? data;
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
        { e.Handled = true; await Run(Copy); return; }
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.V ||
            modifiers == ModifierKeys.Shift && e.Key == Key.Insert)
        { e.Handled = true; await Run(Paste); return; }
        if ((HasPrompt(tab) || IsSshConnecting(tab)) &&
            (modifiers == ModifierKeys.Control && e.Key == Key.C || modifiers == ModifierKeys.None &&
                e.Key is Key.Escape or Key.Enter or Key.Back or Key.Delete or Key.Home or Key.End or Key.Left or Key.Right or Key.Up or Key.Down))
        {
            e.Handled = true;
            await Run(() => PromptKey(tab, e.Key, modifiers));
            return;
        }
        if (tab.IsStart && !HasPrompt(tab)) return;
        if (modifiers == ModifierKeys.Shift && e.Key is Key.PageDown or Key.PageUp)
        {
            Console.ScrollTo(Console.Offset + (e.Key == Key.PageUp ? -Console.VisibleRows : Console.VisibleRows));
            e.Handled = true;
            return;
        }
        if (modifiers == ModifierKeys.Shift && e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
        { Console.MoveSelection(e.Key); e.Handled = true; return; }
        if (modifiers == ModifierKeys.Control && e.Key == Key.C && Console.HasSelection)
        { e.Handled = true; await Run(Copy); return; }
        if (modifiers == ModifierKeys.Control && e.Key is >= Key.A and <= Key.Z)
            data = ((char)(e.Key - Key.A + 1)).ToString();
        else if (modifiers != ModifierKeys.None) return;
        else if (e.Key == Key.Enter) data = TerminalInput.Ending(tab.Profile.Newline);
        else
        {
            bool application;
            lock (tab.Session.Terminal.Sync) application = tab.Session.Terminal.ApplicationCursor;
            data = TerminalInput.Key(e.Key.ToString(), application);
        }
        if (data is not null)
        { e.Handled = true; if (data.Length != 0) await Run(() => TerminalSend(data)); }
    }

    private Task Copy()
    {
        string text = Console.SelectedText();
        if (text.Length > 0) Clipboard.SetText(text);
        return Task.CompletedTask;
    }

    private async Task Paste()
    {
        if (active is not { } tab || !Clipboard.ContainsText()) return;
        var stamp = tab.Stamp;
        string text = Clipboard.GetText();
        if (InsertPromptText(tab, text)) return;
        if (tab.IsStart || IsSshConnecting(tab)) return;
        var profile = tab.Profile;
        await tab.Session.PasteAsync(text, TerminalInput.Ending(profile.Newline), profile.PasteDelayMs, profile.Echo);
        tab.Report(stamp, "Paste sent.");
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
        if (e.Key == Key.F) { OpenFind(); e.Handled = true; }
        if (e.Key == Key.T) { NewClick(this, e); e.Handled = true; }
        if (e.Key == Key.W && Tabs.SelectedItem is TabItem item) { _ = CloseTab(item); e.Handled = true; }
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

    private void OpenFind()
    {
        SearchPanel.Visibility = Visibility.Visible;
        Query.Focus();
        Query.SelectAll();
    }
    private void FindClose(object sender, RoutedEventArgs e) { SearchPanel.Visibility = Visibility.Collapsed; Console.Focus(); }
    private async void FindNext(object sender, RoutedEventArgs e) => await Run(() => Find(false));
    private async void FindPrevious(object sender, RoutedEventArgs e) => await Run(() => Find(true));
    private async void QueryKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { FindClose(sender, e); e.Handled = true; }
        if (e.Key == Key.Enter) { e.Handled = true; await Run(() => Find(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))); }
    }

    private async Task Find(bool reverse)
    {
        if (active is not { } tab || Query.Text.Length == 0) return;
        string query = Query.Text;
        if (tab.Hex)
        {
            await FindHex(tab, query, reverse);
            return;
        }
        long start = tab.SearchQuery == query ? tab.SearchRow : Console.Offset;
        int column = tab.SearchQuery == query ? tab.SearchColumn : reverse ? int.MaxValue : -1;
        var terminal = tab.Session.Terminal;
        var result = await Task.Run<(long Row, int Begin, int End)>(() =>
        {
            long first;
            ReadOnlyMemory<Cell>[] lines;
            lock (terminal.Sync)
            {
                lines = new ReadOnlyMemory<Cell>[(int)(terminal.EndRow - terminal.FirstRow)];
                (first, _) = terminal.ReadRows(terminal.FirstRow, lines);
            }
            if (lines.Length != 0)
            {
                long end = first + lines.Length;
                long row = Math.Clamp(start, first, end - 1);
                for (long i = 0; i <= end - first; i++)
                {
                    var cells = lines[(int)(row - first)].Span;
                    var map = new List<int>();
                    var buffer = new System.Text.StringBuilder();
                    for (int c = 0; c < cells.Length; c++)
                    {
                        string text = cells[c].Text ?? " ";
                        buffer.Append(text);
                        for (int j = 0; j < text.Length; j++) map.Add(c);
                    }
                    string line = buffer.ToString().TrimEnd();
                    int before = i == 0 ? column : reverse ? int.MaxValue : -1;
                    int at = reverse
                        ? FindBackward(line, query, map, before)
                        : FindForward(line, query, map, before);
                    if (at >= 0) return (row, map[at], map[at + query.Length - 1]);
                    row += reverse ? -1 : 1;
                    if (row < first) row = end - 1;
                    else if (row >= end) row = first;
                }
            }
            return (Row: -1L, Begin: 0, End: 0);
        });
        if (!ReferenceEquals(active, tab) || Query.Text != query || tab.Hex || tab.Session.Terminal != terminal) return;
        tab.SearchQuery = query;
        tab.SearchRow = result.Row;
        tab.SearchColumn = result.Begin;
        if (result.Row >= 0) Console.Highlight(result.Row, result.Begin, result.End);
        tab.Report(tab.Stamp, result.Row >= 0 ? null : "No matching output.");
    }

    private async Task FindHex(Workspace tab, string query, bool reverse)
    {
        byte[] needle = TerminalInput.ParseHex(query);
        var session = tab.Session;
        int width = Console.HexColumns;
        bool repeat = tab.HexSearchQuery == query && tab.HexSearchStart >= 0;
        long start = repeat ? tab.HexSearchStart : (Console.Offset + (reverse ? Console.VisibleRows : 0)) * width;
        long match = await Task.Run(() =>
        {
            if (needle.Length == 0) return -1L;
            var (offset, bytes) = session.RecentBytes();
            var data = bytes.AsSpan();
            long next = start - offset + (repeat && !reverse ? 1 : 0);
            int from = (int)Math.Clamp(next, 0, bytes.Length);
            // Reverse search may match a sequence starting before the boundary and ending after it.
            int limit = (int)Math.Clamp(next + needle.Length - 1L, 0, bytes.Length);
            int found = reverse ? data[..limit].LastIndexOf(needle) : data[from..].IndexOf(needle);
            if (found >= 0) return offset + found + (reverse ? 0 : from);
            found = reverse ? data.LastIndexOf(needle) : data.IndexOf(needle);
            return found < 0 ? -1 : offset + found;
        });
        if (!ReferenceEquals(active, tab) || Query.Text != query || !tab.Hex || tab.Session != session) return;
        bool selected = match >= 0 && Console.HighlightHex(match, needle.Length);
        tab.HexSearchQuery = query;
        tab.HexSearchStart = selected ? match : -1;
        tab.Report(tab.Stamp, selected ? null : "No matching output.");
    }

    private static int FindForward(string line, string query, List<int> map, int column)
    {
        int start = map.FindIndex(x => x > column);
        return start < 0 || start >= line.Length ? -1 : line.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
    }
    private static int FindBackward(string line, string query, List<int> map, int column)
    {
        int next = line.LastIndexOf(query, StringComparison.OrdinalIgnoreCase);
        while (next >= 0 && map[next] >= column)
            next = next == 0 ? -1 : line[..(next + query.Length - 1)].LastIndexOf(query, StringComparison.OrdinalIgnoreCase);
        return next;
    }

    private ContextMenu Menu(params (string Label, Func<Task> Action)[] choices)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("SessionMenu") };
        foreach (var (label, action) in choices)
        {
            if (label == "-")
            {
                menu.Items.Add(new Separator { Style = (Style)FindResource("SessionMenuSeparator") });
                continue;
            }
            var item = new MenuItem { Header = label, Style = (Style)FindResource("SessionMenuItem") };
            item.Click += async (_, _) => await Run(action);
            menu.Items.Add(item);
        }
        return menu;
    }

    private void OpenMenu(FrameworkElement button, ContextMenu menu, PlacementMode placement = PlacementMode.Bottom)
    {
        if (openMenu is { IsOpen: true } previous && !ReferenceEquals(previous, menu)) previous.IsOpen = false;
        openMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(openMenu, menu)) openMenu = null;
        };
        menu.PlacementTarget = button;
        menu.Placement = placement;
        menu.IsOpen = true;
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
        foreach (var tab in tabs) { tab.Transfer?.Cancel(); tab.Script?.Cancel(); tab.Input.Reset(); }
        try
        {
            await Task.WhenAll(tabs.Select(tab => tab.Session.StopAsync()));
            try { await Task.WhenAll(pendingUiWork.ToArray()); }
            catch (Exception) { /* The originating UI handlers report these failures. */ }
        }
        finally { canClose = true; Close(); }
    }
}
