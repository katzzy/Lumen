using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow
{
    private bool CheckDiagnostics()
    {
        string[] args = Environment.GetCommandLineArgs();
        if (args.Length != 3 || args[1] is not ("--smoke" or "--benchmark" or "--sftp-smoke")) return false;
        string output = Path.GetFullPath(args[2]);
        _ = args[1] == "--sftp-smoke" ? RunSftpDiagnostics(output) : RunDiagnostics(args[1], output);
        return true;
    }

    private async Task RunDiagnostics(string mode, string output)
    {
        try
        {
            Directory.CreateDirectory(output);
            var dpi = VisualTreeHelper.GetDpi(this);
            if (mode == "--smoke")
            {
                await RenderWait();
                await CheckStartTab();
                CheckTextSearch();
                if (Icon is not BitmapFrame { PixelWidth: > 0 })
                    throw new InvalidOperationException("The Lumen window icon did not load.");
                if (AppMark.Source is not DrawingImage { Drawing: DrawingGroup } mark)
                    throw new InvalidOperationException("The in-window Lumen mark should use vector geometry.");
                CheckActionPair(StartNewButton, StartSavedButton);
                var iconPreview = new DrawingVisual();
                var iconSize = new Size(AppMark.ActualWidth, AppMark.ActualHeight);
                using (var drawing = iconPreview.RenderOpen()) drawing.DrawImage(mark, new Rect(iconSize));
                Capture(iconPreview, iconSize, Path.Combine(output, "app-mark-200-percent.png"), 192);
                Capture(Path.Combine(output, "empty.png"), dpi.PixelsPerInchX);
                NewButton.Focus();
                await RenderWait();
                CheckCaptionButton(NewButton, TitleBar.ActualHeight);
                Capture(Path.Combine(output, "start-focus.png"), dpi.PixelsPerInchX);
                var tip = new ToolTip { PlacementTarget = NewButton, Content = NewButton.ToolTip, IsOpen = true };
                try
                {
                    await Until(() => tip.IsVisible && tip.ActualWidth > 0);
                    CheckCorners(tip.Template.FindName("TipSurface", tip) as Border, "CardCorners");
                    Capture(tip, Path.Combine(output, "new-session-tooltip.png"), dpi.PixelsPerInchX);
                }
                finally { tip.IsOpen = false; }
                MaximizeButton.Focus();
                await RenderWait();
                Capture(Path.Combine(output, "caption-focus.png"), dpi.PixelsPerInchX);
                CheckDialogTheme(output, dpi.PixelsPerInchX);
                var setup = active!;
                await ApplyProfile(setup, setup.Profile with { Encoding = "GB18030", History = 1234 });
                var configuredSession = setup.Session;
                Console.Focus();
                BeginSshShell();
                if (!Console.AutomationText().Contains("lumen> ssh ") || EmptyState.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("The explicit SSH command prompt did not open.");
                ComposeTerminalText("tester@example.invalid");
                await SubmitPrompt(setup);
                if (setup.Input.Mode != PromptMode.Password || setup.Profile.Ssh?.Host != "example.invalid" ||
                    setup.Profile.Encoding != "GB18030" || setup.Profile.History != 1234 || setup.Session != configuredSession)
                    throw new InvalidOperationException("Inline SSH launch failed.");
                ComposeTerminalText("smoke-placeholder-secret");
                if (setup.Input.SecretLength == 0 || Console.AutomationText().Contains("smoke-placeholder-secret"))
                    throw new InvalidOperationException("The SSH password prompt is not hidden.");
                var oldSecret = setup.Input.Secret!;
                var sshTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
                AddTab(new("Password switch test"), demo: true);
                var otherTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
                Tabs.SelectedItem = sshTab;
                if (setup.Input.Mode != PromptMode.Password || setup.Input.SecretLength != 0 || oldSecret.Any(c => c != '\0'))
                    throw new InvalidOperationException("Switching tabs left a password behind or exited password mode.");
                ComposeTerminalText("fresh-");
                if (!InsertPromptText(setup, "paste") || !Console.AutomationText().Contains("Password:") ||
                    Console.AutomationText().Contains("fresh-") || Console.AutomationText().Contains("paste"))
                    throw new InvalidOperationException("Typing or pasting after returning to SSH exposed the password.");
                await RenderWait();
                Capture(Path.Combine(output, "ssh-password.png"), dpi.PixelsPerInchX);
                byte[] submitted = setup.Input.TakePassword();
                try
                {
                    if (!submitted.AsSpan().SequenceEqual("fresh-paste"u8) || setup.Input.SecretLength != 0)
                        throw new InvalidOperationException("Submitting the password reused characters typed before switching tabs.");
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(submitted); }
                await CloseTab(otherTab);
                using var trustDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var trust = AskHostTrust(setup, new Lumen.Ssh.SshHostKey("ssh-ed25519",
                    "SHA256:0000000000000000000000000000000000000000000"), trustDeadline.Token);
                await Until(() => setup.Input.Mode == PromptMode.Trust);
                ComposeTerminalText("no");
                await SubmitPrompt(setup);
                if (setup.Input.Mode == PromptMode.Trust || Console.AutomationText().Contains("Trust this key?"))
                    throw new InvalidOperationException("The host key prompt was not dismissed on submission.");
                if (await trust) throw new InvalidOperationException("Declined host key was accepted.");

                var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                await setup.Session.StartAsync(async token =>
                {
                    accepted.SetResult(await AskHostTrust(setup, new Lumen.Ssh.SshHostKey("ssh-ed25519",
                        "SHA256:1111111111111111111111111111111111111111111"), token));
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("The simulated handshake was not canceled.");
                }, reconnect: false);
                await Until(() => setup.Input.Mode == PromptMode.Trust);
                ComposeTerminalText("yes");
                await PromptKey(setup, System.Windows.Input.Key.Enter, System.Windows.Input.ModifierKeys.None);
                await PromptKey(setup, System.Windows.Input.Key.Enter, System.Windows.Input.ModifierKeys.None);
                if (setup.Input.Mode != PromptMode.None || Console.AutomationText().Contains("Trust this key?") ||
                    !await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("Host key acceptance did not return to the connecting state.");
                await setup.Session.StopAsync();
                await setup.Session.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(welcome: false)), reconnect: false);
                await Until(() => setup.Session.State == SessionState.Online && Status.Text.Contains("GB18030"));
                long beforeEcho = setup.Session.Revision;
                await TerminalSend("中文");
                await Until(() => setup.Session.Received == 4 && Console.DrawnRevision > beforeEcho &&
                    Console.DrawnRevision == setup.Session.Revision);
                if (!setup.Session.RecentBytes().Bytes.AsSpan().SequenceEqual(new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }) ||
                    !Console.AutomationText().Contains("中文"))
                    throw new InvalidOperationException("The converted SSH session did not round-trip GB18030 text. Bytes: " +
                        Convert.ToHexString(setup.Session.RecentBytes().Bytes) + ", first row: " +
                        Terminal.Text(setup.Session.Terminal.At(setup.Session.Terminal.ScreenRow)));
                await CloseTab((System.Windows.Controls.TabItem)Tabs.SelectedItem);
                await CheckSavedSessions(output, dpi.PixelsPerInchX);
            }
            AddTab(new("Memory demo", Reconnect: false), demo: true);
            var tab = active!;
            await Connect(tab);
            var terminal = tab.Session.Terminal;
            bool contains(string text) => terminal.Copy(0, 0, terminal.EndRow - 1, 400).Contains(text, StringComparison.Ordinal);
            await Until(() => contains("内存回环") && Console.DrawnRevision == tab.Session.Revision);
            if (mode == "--smoke")
            {
                var demoTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
                if (SavedSessionsMenu(tab).Items.OfType<System.Windows.Controls.MenuItem>().Any(item => Equals(item.Header, "Save current session")) ||
                    TabActionsMenu(demoTab, tab).Items.OfType<System.Windows.Controls.MenuItem>().Any(item => Equals(item.Header, "Save session")))
                    throw new InvalidOperationException("The temporary demo offered to save an unsupported profile.");
                await tab.Session.SendAsync(tab.Session.Encoding.GetBytes("\x1b[32mOK\x1b[0m  Link established\r\n192.168.1.1 login: "));
                await Until(() => contains("Link established") && Console.DrawnRevision == tab.Session.Revision);
                CheckTitleAlignment();
                Capture(Path.Combine(output, "dark.png"), dpi.PixelsPerInchX);
                await CheckSessionCommands(output, dpi.PixelsPerInchX);
                Width = 450;
                Height = MinHeight;
                await RenderWait();
                CheckTitleAlignment();
                ShowCommands(tab);
                await RenderWait();
                var commandOrigin = CommandsSurface.TranslatePoint(new Point(), Root);
                if (commandOrigin.X < 0 || commandOrigin.Y + CommandsSurface.ActualHeight > Root.ActualHeight ||
                    CommandList.Items.Count == 0)
                    throw new InvalidOperationException("The command panel was clipped in a narrow window.");
                Capture(Path.Combine(output, "session-commands-narrow.png"), dpi.PixelsPerInchX);
                CloseCommands();
                Height = 530;
                await RenderWait();
                var narrowTitle = (TextBlock)demoTab.Template.FindName("title", demoTab);
                var titleMeasure = new TextBlock
                {
                    Text = narrowTitle.Text, FontFamily = narrowTitle.FontFamily, FontSize = narrowTitle.FontSize,
                    FontStyle = narrowTitle.FontStyle, FontWeight = narrowTitle.FontWeight, FontStretch = narrowTitle.FontStretch
                };
                TextOptions.SetTextFormattingMode(titleMeasure, TextOptions.GetTextFormattingMode(narrowTitle));
                titleMeasure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Capture(Path.Combine(output, "narrow.png"), dpi.PixelsPerInchX);
                if (narrowTitle.ActualWidth + 1 < titleMeasure.DesiredSize.Width)
                    throw new InvalidOperationException($"The selected tab title had {narrowTitle.ActualWidth:F1} of " +
                        $"{titleMeasure.DesiredSize.Width:F1} needed pixels at 450 pixels. Tab limit: {demoTab.MaxWidth:F1}.");
                Capture(Path.Combine(output, "narrow-150-percent-surface.png"), 144);
                var extraTabs = new List<TabItem>();
                for (int i = 0; i < 3; i++)
                {
                    AddTab(new($"Long session name for the narrow title bar {i + 1}"), demo: true);
                    extraTabs.Add((TabItem)Tabs.SelectedItem);
                }
                await RenderWait();
                CheckTitleAlignment();
                if (Tabs.Template.FindName("TabScroll", Tabs) is not ScrollViewer { ScrollableWidth: > 0, HorizontalOffset: > 0 })
                    throw new InvalidOperationException("The overflowing strip did not scroll to the selected tab.");
                Capture(Path.Combine(output, "narrow-many-tabs.png"), dpi.PixelsPerInchX);
                Tabs.SelectedItem = demoTab;
                foreach (var extra in extraTabs) await CloseTab(extra);
                Width = 820;
                Height = 550;
                await RenderWait();
                ToggleHex(tab);
                int hexWidth = Console.HexColumns;
                if (hexWidth != 16) throw new InvalidOperationException("The wide Hex view does not show 16 bytes per row.");
                long beforeHex = tab.Session.Received;
                int padding = hexWidth - 1 - (int)(beforeHex % hexWidth);
                var crossing = new byte[padding + 2];
                crossing[^2] = 0xA5;
                crossing[^1] = 0x5A;
                await tab.Session.SendAsync(crossing);
                await Until(() => tab.Session.Received == beforeHex + crossing.Length && Console.DrawnRevision == tab.Session.Revision);
                Query.Text = "A5 5A";
                await Find(false);
                if (Console.SelectedText() != "A5 5A" || tab.HexSearchStart != beforeHex + padding)
                    throw new InvalidOperationException("Hex search did not select and copy both rows of the match.");
                await RenderWait();
                Capture(Path.Combine(output, "hex.png"), dpi.PixelsPerInchX);
                Width = 450;
                await RenderWait();
                if (Console.HexColumns == hexWidth || Console.SelectedText() != "A5 5A")
                    throw new InvalidOperationException("Resizing shifted the Hex match away from its original bytes.");
                await CheckHexMatchExpiry();
                Width = 820;
                await RenderWait();
                ToggleHex(tab);
                long scrollHead;
                lock (terminal.Sync) scrollHead = terminal.ScreenRow + terminal.CursorY + 1;
                string scrollText = "\r\nreview-scroll-head\r\n" +
                    string.Concat(Enumerable.Repeat("review-scroll-fill\r\n", Console.VisibleRows * 2)) +
                    "review-scroll-tail\r\n";
                await tab.Session.SendAsync(tab.Session.Encoding.GetBytes(scrollText));
                await Until(() => contains("review-scroll-tail") && Console.DrawnRevision == tab.Session.Revision &&
                    Counters.Text == $"RX {tab.Session.Received:N0} B");
                await RenderWait();
                if (Scroll.Template.FindName("PART_Track", Scroll) is not Track { Thumb.ActualHeight: > 0 })
                    throw new InvalidOperationException("The themed scroll bar did not lay out its thumb.");
                long tail = Console.Offset;
                ScrollBar.PageUpCommand.Execute(null, Scroll);
                if (Console.Offset >= tail)
                    throw new InvalidOperationException("The themed scroll bar did not page through scrollback.");
                Console.ScrollTo(scrollHead);
                await RenderWait();
                if (!Console.AutomationText().Contains("review-scroll-head"))
                    throw new InvalidOperationException("Scrollback did not show the retained terminal row.");
                AddTab(new("Scrollback switch test"), demo: true);
                var scratchTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
                await RenderWait();
                if (Console.AutomationText().Contains("review-scroll-head"))
                    throw new InvalidOperationException("Switching tabs reused terminal rows from the previous session.");
                Tabs.SelectedItem = demoTab;
                await RenderWait();
                if (Console.Offset != scrollHead || !Console.AutomationText().Contains("review-scroll-head"))
                    throw new InvalidOperationException("Returning to the terminal did not restore the scrolled view.");
                await CloseTab(scratchTab);
                Console.ScrollTo(Console.Bounds().Last);
                double terminalHeight = Console.ActualHeight;
                OpenFind();
                await RenderWait();
                if (Console.ActualHeight != terminalHeight)
                    throw new InvalidOperationException("Find changed the terminal viewport height.");
                Capture(Path.Combine(output, "find.png"), dpi.PixelsPerInchX);
                Query.Text = "Link";
                await Find(false);
                if (!Console.SelectedText().Contains("Link")) throw new InvalidOperationException("Search selection missing.");
                SearchPanel.Visibility = Visibility.Collapsed;
                using (var transfer = new CancellationTokenSource())
                {
                    tab.Transfer = transfer;
                    tab.Progress = new(4096, 8192, 0);
                    Refresh();
                    await RenderWait();
                    if (!TransferBar.IsVisible || TransferProgressBar.Value != 4096)
                        throw new InvalidOperationException("The transfer bar did not show its active progress.");
                    Capture(Path.Combine(output, "transfer.png"), dpi.PixelsPerInchX);
                    tab.Transfer = null;
                    tab.Progress = null;
                    Refresh();
                }
                ComposeTerminalText("smoke");
                await Until(() => contains("smoke"));
                BeginHex();
                ComposeTerminalText("686578");
                await SubmitPrompt(tab);
                await Until(() => contains("smokehex"));
                tab.Session.Locked = true;
                try { await TerminalSend("unexpected"); throw new InvalidOperationException("Lock did not prevent sending."); }
                catch (IOException ex) when (ex.InnerException is InvalidOperationException) { }
                Activate();
                await RenderWait();
                MaximizeClick(this, new RoutedEventArgs());
                await Until(() => WindowState == WindowState.Maximized);
                MaximizeClick(this, new RoutedEventArgs());
                await Until(() => WindowState == WindowState.Normal);
                MinimizeClick(this, new RoutedEventArgs());
                await Until(() => WindowState == WindowState.Minimized);
                SystemCommands.RestoreWindow(this);
                await Until(() => WindowState == WindowState.Normal);
                var tabs = Tabs.Items.Count;
                var current = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
                var tabMenu = TabActionsMenu(current, tab);
                OpenMenu(current, tabMenu);
                await RenderWait();
                Capture(tabMenu, Path.Combine(output, "tab-menu.png"), dpi.PixelsPerInchX);
                var disconnect = tabMenu.Items.OfType<System.Windows.Controls.MenuItem>().Single(entry => Equals(entry.Header, "Disconnect"));
                tabMenu.IsOpen = false;
                disconnect.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                await Until(() => tab.Session.State == SessionState.Offline);
                if (tab.Session.State != SessionState.Offline || tabs != 2) throw new InvalidOperationException("Tab lifecycle failed.");
                File.WriteAllText(Path.Combine(output, "smoke.json"), JsonSerializer.Serialize(new
                { Passed = true, ActualDpi = dpi.PixelsPerInchX, Checks = "session strip and Start, recent session ordering, narrow title bar, grouped session commands and keyboard dismissal, Saved sessions, shared dialog styles, collapsed serial settings and live summary, frame and flow validation, low-height scrolling and fixed actions, same-name save and recovery, SSH password and host-key prompts, GB18030 loopback, Hex matching and expiry, terminal search and transfer progress" }));
            }
            else
            {
                await Task.Delay(1000);
                using var process = Process.GetCurrentProcess();
                long idleWorkingSet = process.WorkingSet64, idlePrivate = process.PrivateMemorySize64;
                var latency = new List<double>();
                byte[] bytes = "echo\r\n"u8.ToArray();
                for (int i = 0; i < 40; i++)
                {
                    long previous = Console.DrawnRevision;
                    long start = Stopwatch.GetTimestamp();
                    await tab.Session.SendAsync(bytes);
                    await Until(() => Console.DrawnRevision > previous);
                    latency.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                byte[] chunk = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(
                    "[  OK  ] sustained serial-like input 0123456789 abcdefghijklmnopqrstuvwxyz\r\n", 54)));
                long before = tab.Session.Received;
                long burstStarted = Stopwatch.GetTimestamp();
                long count = 0;
                long frames = 0;
                long prior = Console.DrawnRevision;
                void frame(object? _, EventArgs e)
                {
                    long rev = Console.DrawnRevision;
                    if (rev != prior) { frames++; prior = rev; }
                }
                CompositionTarget.Rendering += frame;
                try
                {
                    count = await Task.Run(async () =>
                    {
                        long sent = 0;
                        while (Stopwatch.GetElapsedTime(burstStarted) < TimeSpan.FromSeconds(10))
                        {
                            await tab.Session.SendAsync(chunk);
                            sent += chunk.Length;
                            await Task.Delay(2);
                        }
                        return sent;
                    });
                    await Until(() => tab.Session.Received == before + count && Console.DrawnRevision == tab.Session.Revision);
                }
                finally { CompositionTarget.Rendering -= frame; }
                double duration = Stopwatch.GetElapsedTime(burstStarted).TotalSeconds;
                File.WriteAllText(Path.Combine(output, "performance.json"), JsonSerializer.Serialize(new
                {
                    SamplesMs = latency, IdleWorkingSetBytes = idleWorkingSet, IdlePrivateBytes = idlePrivate,
                    BurstBytes = count, BurstSeconds = duration, BurstBytesPerSecond = count / duration,
                    RenderUpdatesWithData = frames, ActualDpi = dpi.PixelsPerInchX
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            Close();
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(output, "failure.txt"), ex.ToString());
            Application.Current.Shutdown(1);
        }
    }

    private void ComposeTerminalText(string text)
    {
        var manager = System.Windows.Input.InputManager.Current;
        Console.RaiseEvent(new System.Windows.Input.TextCompositionEventArgs(manager.PrimaryKeyboardDevice,
            new System.Windows.Input.TextComposition(manager, Console, text))
        { RoutedEvent = System.Windows.Input.TextCompositionManager.TextInputEvent });
    }

    private static void CheckTextSearch()
    {
        using var terminal = new Terminal(10, 2, 0, "UTF-8");
        terminal.Feed("好x x\r\nX"u8);
        if (FindText(terminal, "x", 0, -1, reverse: false) != new TextMatch(0, 2, 2) ||
            FindText(terminal, "X", 0, 2, reverse: false) != new TextMatch(0, 4, 4) ||
            FindText(terminal, "x", 1, 0, reverse: false) != new TextMatch(0, 2, 2) ||
            FindText(terminal, "x", 0, 4, reverse: true) != new TextMatch(0, 2, 2) ||
            FindText(terminal, "x", 0, 2, reverse: true) != new TextMatch(1, 0, 0))
            throw new InvalidOperationException("Text search should map matches to terminal cells and wrap in both directions.");
    }

    private async Task CheckSessionCommands(string output, double dpi)
    {
        ToolsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await RenderWait();
        if (!CommandsOverlay.IsVisible || !CommandQuery.IsKeyboardFocused ||
            CommandList.Items.OfType<SessionCommand>().Any(command => command.Label == "Refresh COM ports"))
            throw new InvalidOperationException("Session commands did not open, focus its search, or filter by connection type.");

        CheckCorners(CommandsSurface, "PopupCorners");
        Capture(Path.Combine(output, "session-tools.png"), dpi);
        CommandQuery.Text = "logging";
        if (CommandList.Items.Count != 3 || CommandList.Items.OfType<SessionCommand>().Any(command => command.Group != "Logging"))
            throw new InvalidOperationException("Searching by a command group did not return its rows.");
        Press(Key.Down);
        if (CommandList.SelectedIndex != 1)
            throw new InvalidOperationException("The down arrow did not select the next command.");
        CommandQuery.Text = "no command matches this";
        if (CommandList.Items.Count != 0 || !NoCommands.IsVisible)
            throw new InvalidOperationException("An empty search result did not show feedback.");
        Press(Key.Escape);
        if (CommandsOverlay.IsVisible)
            throw new InvalidOperationException("Escape did not dismiss Session commands.");

        ToolsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        CommandQuery.Text = "manage";
        if (CommandList.SelectedItem is not SessionCommand { Label: "Manage saved sessions…" })
            throw new InvalidOperationException("Session commands did not select the filtered management entry.");
        Press(Key.Enter);
        await Until(() => !CommandsOverlay.IsVisible && openMenu is { IsOpen: true });
        if (openMenu!.PlacementTarget != ToolsButton ||
            !openMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Reload saved sessions")))
            throw new InvalidOperationException("The commands panel did not open Saved sessions.");
        openMenu.IsOpen = false;

        void Press(Key key)
        {
            var source = PresentationSource.FromVisual(CommandQuery)
                ?? throw new InvalidOperationException("The command search was not connected to the window.");
            CommandQuery.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
        }
    }

    private static async Task CheckHexMatchExpiry()
    {
        await using var session = new Session("UTF-8", 0);
        await session.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(welcome: false)), reconnect: false);
        await Until(() => session.State == SessionState.Online);
        var view = new TerminalView();
        view.Bind(session, showHex: true, highlights: null, viewOffset: null);
        await Send([0xA5]);
        await Send([0x5A]);
        if (!view.HighlightHex(0, 2) || view.SelectedText() != "A5 5A")
            throw new InvalidOperationException("The Hex expiry fixture could not select its initial match.");

        byte[] chunk = new byte[4096];
        for (int i = 0; i < 23; i++) await Send(chunk);
        await Send(chunk[..4095]);
        if (!session.ContainsRecentRange(1, 2) || view.HasSelection || view.SelectedText() != "")
            throw new InvalidOperationException("Copy accepted a partially expired Hex match before the next refresh.");
        view.UpdateViewport(force: true);
        if (view.HasSelection || view.SelectedText() != "" || view.HighlightHex(0, 2))
            throw new InvalidOperationException("Refreshing or applying a stale Hex search retained a partial match.");
        if (!view.HighlightHex(1, 1) || view.SelectedText() != "5A")
            throw new InvalidOperationException("The first retained byte should remain searchable.");

        await Send([0]);
        view.UpdateViewport(force: true);
        if (view.HasSelection || view.SelectedText() != "" || view.HighlightHex(session.Received, 1))
            throw new InvalidOperationException("A fully expired or out-of-range Hex match could still be selected.");

        async Task Send(byte[] bytes)
        {
            long target = session.Received + bytes.Length;
            await session.SendAsync(bytes);
            await Until(() => session.Received == target);
        }
    }

    private async Task CheckStartTab()
    {
        var start = (TabItem)Tabs.SelectedItem;
        var startWorkspace = active!;
        if (!startWorkspace.IsStart || EmptyState.Visibility != Visibility.Visible || !StartSavedButton.IsVisible || StatusBar.IsVisible ||
            Console.AutomationText().Contains("lumen>") || start.Visibility != Visibility.Collapsed || VisibleSessionTabs().Any())
            throw new InvalidOperationException("Start should show its landing page with an empty session strip.");

        AddTab(new("First session"), demo: true);
        var first = (TabItem)Tabs.SelectedItem;
        AddTab(new("Second session"), demo: true);
        var second = (TabItem)Tabs.SelectedItem;
        HomeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await RenderWait();
        if (!ReferenceEquals(Tabs.SelectedItem, start) || !EmptyState.IsVisible || VisibleSessionTabs().Count() != 2)
            throw new InvalidOperationException("The app icon did not return to Start with both sessions open.");
        CheckSelectionLine(first, selected: false);
        CheckSelectionLine(second, selected: false);
        SelectNextSession();
        if (!ReferenceEquals(Tabs.SelectedItem, first)) throw new InvalidOperationException("Session cycling did not leave Start.");
        SelectNextSession();
        if (!ReferenceEquals(Tabs.SelectedItem, second)) throw new InvalidOperationException("Session cycling did not select the second session.");
        SelectNextSession();
        if (!ReferenceEquals(Tabs.SelectedItem, first)) throw new InvalidOperationException("Session cycling included the hidden Start page.");
        CheckSelectionLine(first, selected: true);
        CheckSelectionLine(second, selected: false);
        await CloseTab(first);
        if (!ReferenceEquals(Tabs.SelectedItem, second) || EmptyState.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Closing the selected session did not activate the next session.");
        await CloseTab(second);
        await RenderWait();
        if (VisibleSessionTabs().Any() || active?.IsStart != true || !EmptyState.IsVisible || Console.AutomationText().Contains("lumen>"))
            throw new InvalidOperationException("Closing the last session did not restore Start.");
    }

    private void CheckTitleAlignment()
    {
        var tab = (TabItem)Tabs.SelectedItem;
        CheckSelectionLine(tab, selected: true);
        CheckLabelAlignment(tab, "title");
        FrameworkElement[] controls = [AppMark, tab, NewButton, MaximizeButton];
        foreach (var control in controls)
        {
            var center = control.TranslatePoint(new Point(control.ActualWidth / 2, control.ActualHeight / 2), TitleBar);
            if (Math.Abs(center.Y - TitleBar.ActualHeight / 2) > 1.5)
                throw new InvalidOperationException($"Title bar alignment drifted: {control.Name} at {center.Y:F1}.");
        }
        foreach (var button in CaptionControls.Children.OfType<Button>())
            CheckCaptionButton(button, TitleBar.ActualHeight);
        CheckCaptionButton(NewButton, TitleBar.ActualHeight);
    }

    private static void CheckSelectionLine(TabItem tab, bool selected)
    {
        if (tab.Template.FindName("TabSurface", tab) is not Border { Height: 34 } surface ||
            surface.Background is not SolidColorBrush background ||
            (background.Color.A > 0) != selected ||
            surface.CornerRadius != new CornerRadius(7))
            throw new InvalidOperationException("Session selection should fill only the active tab's rounded chip.");
    }

    private static void CheckActionPair(Button first, Button second)
    {
        if (Math.Abs(first.ActualWidth - second.ActualWidth) > 1 || Math.Abs(first.ActualHeight - second.ActualHeight) > 1)
            throw new InvalidOperationException("Paired actions should have equal dimensions.");
        CheckLabelAlignment(first, "ButtonLabel", centerHorizontally: true);
        CheckLabelAlignment(second, "ButtonLabel", centerHorizontally: true);
    }

    private static void CheckLabelAlignment(Control control, string part, bool centerHorizontally = false)
    {
        var label = (FrameworkElement)control.Template.FindName(part, control);
        var center = label.TranslatePoint(new Point(label.ActualWidth / 2, label.ActualHeight / 2), control);
        if (Math.Abs(center.Y - control.ActualHeight / 2) > 1.5 ||
            (centerHorizontally && Math.Abs(center.X - control.ActualWidth / 2) > 1.5))
            throw new InvalidOperationException($"Label alignment drifted for '{control.Name}'.");
    }

    private static void CheckCaptionButton(Button button, double hitHeight)
    {
        if (button.Template.FindName("CaptionSurface", button) is not Border surface)
            throw new InvalidOperationException("Caption controls should expose their shared highlight surface.");
        if (surface.CornerRadius != new CornerRadius(6) || button.FocusVisualStyle is not null ||
            Math.Abs(surface.ActualWidth - 34) > 1 || Math.Abs(surface.ActualHeight - 32) > 1 ||
            Math.Abs(button.ActualHeight - hitHeight) > 1 ||
            button.Content is not System.Windows.Shapes.Path { Data: not null })
            throw new InvalidOperationException($"Caption controls should use the shared rounded highlight and retain their hit area. " +
                $"name={button.Name} size={surface.ActualWidth:F1}x{surface.ActualHeight:F1} corners={surface.CornerRadius} " +
                $"height={button.ActualHeight:F1}/{hitHeight:F1} focus={button.FocusVisualStyle} content={button.Content?.GetType().Name}");
        var center = surface.TranslatePoint(new Point(surface.ActualWidth / 2, surface.ActualHeight / 2), button);
        if (Math.Abs(center.X - button.ActualWidth / 2) > 1 || Math.Abs(center.Y - button.ActualHeight / 2) > 1)
            throw new InvalidOperationException("The caption highlight is not centered over the glyph.");
    }

    private void CheckDialogTheme(string output, double dpi)
    {
        var settings = new FormDialog(this, "Session settings", 452);
        settings.Text("Session _name", "Router console");
        settings.Choice("_Encoding", new[] { "UTF-8", "GB18030" }, "UTF-8");
        settings.Flag("Reconnect automatically", true);
        Check(settings, "settings.png", dialog => ((Button)dialog.Template.FindName("DialogClose", dialog))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        if (settings.Response != Confirmation.Cancel)
            throw new InvalidOperationException("Closing a dialog from its caption changed the result.");

        var confirm = FormDialog.CreateConfirmation(this, "Replace saved session",
            "A saved session named “Router console” already exists.", "Replace", "Open only");
        Check(confirm, "confirmation.png", dialog =>
        {
            var footer = ((DockPanel)dialog.Content).Children.OfType<StackPanel>().Single();
            var actions = footer.Children.OfType<StackPanel>().Single();
            var cancel = actions.Children.OfType<Button>().Single(button => button.IsCancel);
            if (!cancel.IsDefault) throw new InvalidOperationException("Confirmation should default to Cancel.");
            actions.Children.OfType<Button>().Single(button => Equals(button.Content, "Open only"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        if (confirm.Response != Confirmation.Alternate)
            throw new InvalidOperationException("The alternative confirmation action did not return its result.");

        void Check(FormDialog dialog, string filename, Action<FormDialog> complete)
        {
            Exception? failure = null;
            dialog.ContentRendered += (_, _) =>
            {
                try
                {
                    Capture(DialogSurface(dialog), Path.Combine(output, filename), dpi);
                    complete(dialog);
                }
                catch (Exception ex) { failure = ex; dialog.Close(); }
            };
            dialog.ShowDialog();
            if (failure is not null) throw new InvalidOperationException("Dialog theme smoke failed.", failure);
        }
    }

    private FrameworkElement DialogSurface(Window dialog)
    {
        if (dialog.WindowStyle != WindowStyle.None || dialog.Template.FindName("DialogCaption", dialog) is not Border caption ||
            dialog.Template.FindName("DialogFrame", dialog) is not Border frame ||
            !ReferenceEquals(caption.Background, frame.Background) ||
            caption.BorderThickness is not { Left: 0, Top: 0, Right: 0, Bottom: 1 })
            throw new InvalidOperationException("The title and body should share a continuous dialog background with a single hairline.");
        CheckCaptionButton((Button)dialog.Template.FindName("DialogClose", dialog), caption.ActualHeight);
        return frame;
    }

    private async Task CheckSavedSessions(string output, double dpi)
    {
        const string testPort = "COM2147483647";
        var serial = CaptureDraft(ssh: false, "Router console") with { Port = testPort };
        if (serial.Settings != new SerialSettings(9600, 7, Parity.Even, StopBits.Two, FlowControl.XonXoff, Dtr: false) ||
            serial.Encoding != "GB18030" || serial.Newline != "LF" || serial.Reconnect)
            throw new InvalidOperationException("New session did not carry the selected serial and terminal options.");
        await CheckSerialEditor(serial, output, dpi);
        var ssh = CaptureDraft(ssh: true, "Lab gateway");
        string temporary = Path.Combine(output, "profile-test-" + Guid.NewGuid().ToString("N") + ".json");
        storePath = temporary;
        try
        {
            await OpenProfile(serial, save: true);
            var serialTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
            var serialSession = active!.Session;
            if (active.Profile.Settings != serial.Settings || serialSession.Encoding.CodePage != 54936)
                throw new InvalidOperationException("The new serial session did not receive the selected options.");
            await Until(() => serialSession.State == SessionState.Offline && serialSession.Detail.Length > 0);
            await OpenProfile(ssh, save: true);
            var sshTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
            if (sshTab.Uid != "SSH" || serialTab.Uid != "COM" || active!.Input.Mode != PromptMode.Password || Tabs.Items.Count != 2)
                throw new InvalidOperationException("The connection cards or SSH prompt were missing.");
            await RenderWait();
            Capture(Path.Combine(output, "sessions.png"), dpi);
            await CloseTab(serialTab);
            if (!ReferenceEquals(Tabs.SelectedItem, sshTab)) throw new InvalidOperationException("Closing an inactive card changed the active session.");
            await CloseTab(sshTab);

            var original = (await ProfileStore.LoadSavedAsync(temporary)).Single(profile => profile.Ssh is null);
            var collision = serial with { Port = "COM2147483646", Serial = serial.Settings with { Baud = 57600 } };
            await OpenProfile(collision);
            var collisionTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
            var collisionWorkspace = active!;
            await CheckOriginalOnDisk();
            bool asked = false;
            await SaveProfile(collisionWorkspace, confirmReplace: existing =>
            {
                asked = existing.Id == original.Id;
                return false;
            });
            await CheckOriginalOnDisk();
            if (!asked || collisionWorkspace.SavedProfileId != Guid.Empty)
                throw new InvalidOperationException("Ordinary save did not ask before replacing a same-name profile.");
            await CloseTab(collisionTab);

            File.Delete(RecentSessionPath());
            saved = [];
            await LoadSaved();
            if (saved.Length != 2 || !saved.Any(profile => profile.Port == testPort && profile.Settings == serial.Settings &&
                    profile.Encoding == serial.Encoding && profile.Newline == serial.Newline && profile.Reconnect == serial.Reconnect) ||
                !saved.Any(profile => profile.Ssh == new SshEndpoint("example.invalid", 10022, "operator")))
                throw new InvalidOperationException("Saved session reload did not preserve both connection types.");
            if (RecentList.Items.Count != 2 || RecentHeading.Text != "Saved sessions")
                throw new InvalidOperationException("The Start page did not show an initial sample of saved profiles.");
            await RenderWait();
            Capture(Path.Combine(output, "start-saved-profiles.png"), dpi);
            ToolsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await RenderWait();
            if (saved.Length == 0 || CommandList.Items.OfType<SessionCommand>()
                    .Count(command => command.Group == "Saved sessions") != saved.Length)
                throw new InvalidOperationException("Start commands should list each saved session as its own row.");
            Capture(Path.Combine(output, "start-commands.png"), dpi);
            CloseCommands();
            await RenderWait();
            StartSavedButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => openMenu is { IsOpen: true });
            var menu = openMenu!;
            if (menu.PlacementTarget != StartSavedButton)
                throw new InvalidOperationException("The Start page did not open its Saved sessions menu.");
            await RenderWait();
            Capture(menu, Path.Combine(output, "saved-sessions.png"), dpi);
            var entry = menu.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => item.Header is string label && label.StartsWith("SSH", StringComparison.Ordinal));
            menu.IsOpen = false;
            var savedSsh = saved.Single(profile => profile.Ssh is not null);
            entry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            await Until(() => active?.Profile == savedSsh && active.Input.Mode == PromptMode.Password);
            await OpenSavedProfile(savedSsh);
            if (RecentList.Items[0] is not SavedSessionRow { Profile: var recentSsh } || recentSsh.Id != savedSsh.Id ||
                RecentHeading.Text != "Recent saved sessions")
                throw new InvalidOperationException("Opening an existing saved SSH tab did not update recent sessions.");
            if (active?.Input.Mode != PromptMode.Password || Tabs.Items.Count != 1)
                throw new InvalidOperationException("Opening a saved SSH session did not reuse its tab or show the password prompt.");
            await CloseTab((System.Windows.Controls.TabItem)Tabs.SelectedItem);
            await OpenSavedProfile(saved.Single(profile => profile.Ssh is null));
            var workspace = active!;
            var reopenedSerial = workspace.Session;
            await Until(() => reopenedSerial.State == SessionState.Offline && reopenedSerial.Detail.Length > 0);
            await reopenedSerial.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(encoding: workspace.Profile.Encoding)), reconnect: false);
            await Until(() => reopenedSerial.State == SessionState.Online);
            workspace.Profile = workspace.Profile with { Serial = workspace.Profile.Settings with { Baud = 19200 } };
            int openTabs = Tabs.Items.Count;
            await OpenSavedProfile(saved.Single(profile => profile.Ssh is null));
            if (!ReferenceEquals(active, workspace) || Tabs.Items.Count != openTabs ||
                workspace.Profile.Settings.Baud != 19200)
                throw new InvalidOperationException("A saved serial session opened a duplicate tab after its live configuration changed.");
            recentSessions = [];
            await LoadSaved();
            if (RecentList.Items.OfType<SavedSessionRow>().Select(row => row.Profile.Id)
                .SequenceEqual([workspace.SavedProfileId, savedSsh.Id]) == false)
                throw new InvalidOperationException("Recent sessions did not preserve their order after loading from disk.");

            ShowStart();
            var startItem = Tabs.SelectedItem;
            await RenderWait();
            var row = (ContentPresenter)RecentList.ItemContainerGenerator.ContainerFromIndex(0);
            if (VisualTreeHelper.GetChild(row, 0) is not Border { Child: Button recentButton })
                throw new InvalidOperationException("The recent session did not render an accessible action.");
            recentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => ReferenceEquals(active, workspace));
            if (VisibleSessionTabs().Count() != openTabs)
                throw new InvalidOperationException("The recent session shortcut opened a duplicate tab.");
            Tabs.Items.Remove(startItem);

            string good = await File.ReadAllTextAsync(temporary);
            string invalid = JsonSerializer.Serialize(saved.Append(new SessionProfile("Broken", Highlights: [new("[", "#FFFFFF")])));
            await File.WriteAllTextAsync(temporary, invalid);
            try { await LoadSaved(); throw new InvalidOperationException("The invalid profile loaded."); }
            catch (ProfileReadException) { }
            await CheckBlockedSave();
            if (await File.ReadAllTextAsync(temporary) != invalid)
                throw new InvalidOperationException("A failed load changed the saved file.");
            await File.WriteAllTextAsync(temporary, good);
            await CheckBlockedSave();
            await LoadSaved();
            await SaveProfile(workspace);
            if (saved.Single(profile => profile.Ssh is null).Settings.Baud != 19200)
                throw new InvalidOperationException("Saving did not recover after reloading the repaired file.");

            var originalTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
            Guid originalId = workspace.SavedProfileId;
            await OpenProfile(serial with { Serial = serial.Settings with { Baud = 38400 } },
                save: true, replacement: saved.Single(profile => profile.Id == originalId));
            var replacementTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
            var replacement = active!;
            if (replacement == workspace || replacement.SavedProfileId != originalId ||
                workspace.SavedProfileId != Guid.Empty || workspace.Session.State != SessionState.Online)
                throw new InvalidOperationException("Replacing a saved profile did not transfer its tab association.");
            Tabs.SelectedItem = originalTab;
            var replacementEntry = SavedSessionsMenu(workspace).Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => item.Header is string label && label.StartsWith("COM", StringComparison.Ordinal));
            replacementEntry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            await Until(() => ReferenceEquals(Tabs.SelectedItem, replacementTab));
            if (active?.Profile.Settings.Baud != 38400 || Tabs.Items.Count != openTabs + 1)
                throw new InvalidOperationException("Opening the replacement from Saved selected the wrong tab.");
            await CloseTab(originalTab);
            await CloseTab(replacementTab);

            async Task CheckBlockedSave()
            {
                try { await SaveProfile(workspace); }
                catch (IOException ex) when (ex.Message.Contains("Reload saved sessions", StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException("Saving succeeded before an explicit successful reload.");
            }

            async Task CheckOriginalOnDisk()
            {
                var persisted = (await ProfileStore.LoadSavedAsync(temporary)).Single(profile => profile.Ssh is null);
                if (persisted.Id != original.Id || persisted.Port != original.Port || persisted.Settings != original.Settings)
                    throw new InvalidOperationException("Opening a same-name session or declining to replace it changed the saved profile.");
            }
        }
        finally
        {
            await profileGate.WaitAsync();
            profileGate.Release();
            string recentPath = RecentSessionPath();
            storePath = null;
            savedLoadFailed = false;
            saved = [];
            recentSessions = [];
            UpdateStartProfiles();
            if (File.Exists(temporary)) File.Delete(temporary);
            if (File.Exists(temporary + ".lock")) File.Delete(temporary + ".lock");
            File.Delete(recentPath);
            File.Delete(recentPath + ".lock");
        }

        SessionProfile CaptureDraft(bool ssh, string name)
        {
            var dialog = new SessionDialog(this, ["COM3"]);
            Exception? failure = null;
            dialog.ContentRendered += async (_, _) =>
            {
                try
                {
                    var nameField = dialog.ProfileName;
                    if (!dialog.AvailablePorts.IsKeyboardFocused || dialog.AdvancedSerial.IsExpanded ||
                        dialog.SerialSummary.Text != "8N1 · UTF-8 · CRLF")
                        throw new InvalidOperationException("The serial form did not prioritize the COM port and show its default summary.");
                    nameField.Focus();
                    CheckCorners(nameField.Template.FindName("field", nameField) as Border, "ControlCorners");
                    CheckCorners(dialog.SerialType.Template.FindName("chip", dialog.SerialType) as Border, "ControlCorners");
                    var caret = nameField.GetRectFromCharacterIndex(0);
                    if (caret.IsEmpty || Math.Abs(caret.Top + caret.Height / 2 - nameField.ActualHeight / 2) > 1.5 ||
                        Math.Abs(caret.Left - nameField.Padding.Left) > 4 ||
                        nameField.CaretIndex != 0 || nameField.Tag is not null)
                        throw new InvalidOperationException("The empty session-name caret is not centered at the start of the input.");
                    if (!ssh)
                    {
                        Capture(DialogSurface(dialog), Path.Combine(output, "new-session-caret.png"), dpi);
                        Capture(DialogSurface(dialog), Path.Combine(output, "new-serial-compact.png"), dpi);
                    }
                    dialog.ProfileName.Text = name;
                    dialog.SaveSession.IsChecked = true;
                    if (ssh)
                    {
                        dialog.SshType.IsChecked = true;
                        dialog.Host.Text = "example.invalid";
                        dialog.UserName.Text = "operator";
                        dialog.SshPort.Text = "10022";
                        if (dialog.LineOptions.IsVisible) throw new InvalidOperationException("Serial options leaked into the SSH form.");
                    }
                    else
                    {
                        dialog.Baud.Text = "9600";
                        var line = dialog.LineOptions;
                        line.DataBits.SelectedItem = 7;
                        line.ParityChoice.SelectedItem = Parity.Even;
                        line.Flow.SelectedValue = FlowControl.RtsCts;
                        if (line.Rts.IsEnabled || !line.Dtr.IsEnabled)
                            throw new InvalidOperationException("RTS/CTS did not disable manual RTS.");
                        line.Flow.SelectedValue = FlowControl.XonXoff;
                        line.Dtr.IsChecked = false;
                        line.Reconnect.IsChecked = false;
                        line.EncodingChoice.SelectedItem = "GB18030";
                        line.Newline.SelectedItem = "LF";
                        line.Stop.SelectedValue = StopBits.OneAndHalf;
                        dialog.OpenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (!dialog.IsVisible || !dialog.AdvancedSerial.IsExpanded || !dialog.Error.Text.Contains("require 5 data bits"))
                            throw new InvalidOperationException("New session did not reject an invalid serial frame.");
                        line.Stop.SelectedValue = StopBits.Two;
                        if (dialog.SerialSummary.Text != "7E2 · GB18030 · LF")
                            throw new InvalidOperationException("The serial summary did not follow the current options.");
                        dialog.Error.Text = "";
                    }
                    dialog.UpdateLayout();
                    CheckActionPair(dialog.CancelButton, dialog.OpenButton);
                    Capture(DialogSurface(dialog), Path.Combine(output, ssh ? "new-ssh.png" : "new-serial.png"), dpi);
                    if (!ssh)
                    {
                        double normalHeight = dialog.MaxHeight;
                        dialog.MaxHeight = 390;
                        await RenderWait();
                        double actionBottom = dialog.OpenButton.TranslatePoint(new Point(0, dialog.OpenButton.ActualHeight), dialog).Y;
                        if (dialog.SetupFields.ScrollableHeight <= 0 || actionBottom > dialog.ActualHeight)
                            throw new InvalidOperationException("The bounded serial dialog did not scroll its fields or keep its actions visible.");
                        Capture(DialogSurface(dialog), Path.Combine(output, "new-serial-low-height.png"), dpi);
                        dialog.MaxHeight = normalHeight;
                        await RenderWait();
                        var ports = dialog.AvailablePorts;
                        var popup = (Popup)ports.Template.FindName("PART_Popup", ports);
                        ports.IsDropDownOpen = true;
                        await Until(() => popup.Child is FrameworkElement { IsVisible: true, ActualWidth: > 0 });
                        CheckCorners(popup.Child as Border, "PopupCorners");
                        Capture((FrameworkElement)popup.Child, Path.Combine(output, "com-port-menu.png"), dpi);
                        ports.IsDropDownOpen = false;
                    }
                    dialog.OpenButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    if (dialog.IsVisible) throw new InvalidOperationException("New session validation failed: " + dialog.Error.Text);
                }
                catch (Exception ex) { failure = ex; dialog.Close(); }
            };
            if (dialog.ShowDialog() == true && dialog.Save && dialog.Profile is { } profile) return profile;
            throw new InvalidOperationException("New session dialog failed.", failure);
        }
    }

    private async Task CheckSerialEditor(SessionProfile profile, string output, double dpi)
    {
        var inspect = Dispatcher.InvokeAsync(async () =>
        {
            FormDialog? editor = null;
            await Until(() => (editor = OwnedWindows.OfType<FormDialog>().FirstOrDefault(window => window.IsVisible && window.Title == "Session settings")) is not null);
            try
            {
                await RenderWait();
                var panel = (DockPanel)editor!.Content;
                var fields = (StackPanel)panel.Children.OfType<ScrollViewer>().Single().Content;
                var options = fields.Children.OfType<SerialOptions>().Single();
                if (options.ApplyTo(profile, profile.Settings.Baud) != profile)
                    throw new InvalidOperationException("Serial settings did not load the complete profile.");
                Capture(DialogSurface(editor), Path.Combine(output, "serial-settings.png"), dpi);
                options.Newline.SelectedItem = "CR";
                panel.Children.OfType<StackPanel>().Single().Children.OfType<StackPanel>().Single().Children
                    .OfType<Button>().Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally { if (editor?.IsVisible == true) editor.Close(); }
        }, DispatcherPriority.ApplicationIdle).Task.Unwrap();
        var edited = FormDialog.EditProfile(this, profile, ["COM3"]);
        await inspect;
        if (edited != (profile with { Newline = "CR" }))
            throw new InvalidOperationException("The serial settings form did not preserve the profile when editing the newline.");
    }

    private void Capture(string path, double dpi) => Capture(Root, path, dpi);

    private static void Capture(FrameworkElement surface, string path, double dpi) =>
        Capture(surface, new Size(surface.ActualWidth, surface.ActualHeight), path, dpi);

    private void CheckCorners(Border? surface, string resource)
    {
        if (surface is null || surface.CornerRadius != (CornerRadius)FindResource(resource))
            throw new InvalidOperationException($"Unexpected border geometry for '{surface?.Name}' using '{resource}'.");
    }

    private static void Capture(Visual surface, Size size, string path, double dpi)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi / 96),
            (int)Math.Ceiling(size.Height * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static async Task RenderWait()
    {
        await Task.Delay(140);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static async Task Until(Func<bool> condition)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 8) throw new TimeoutException("WPF diagnostic condition timed out.");
            await Task.Delay(1);
        }
    }
}
