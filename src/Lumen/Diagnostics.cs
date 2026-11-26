using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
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
        if (args.Length != 3 || args[1] is not ("--smoke" or "--benchmark")) return false;
        render.Start();
        _ = RunDiagnostics(args[1], Path.GetFullPath(args[2]));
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
                Capture(Path.Combine(output, "empty.png"), dpi.PixelsPerInchX);
                var setup = active!;
                Console.Focus();
                ComposeTerminalText("ssh tester@example.invalid");
                await SubmitPrompt(setup);
                if (setup.Input.Mode != PromptMode.Password || setup.Profile.Ssh?.Host != "example.invalid")
                    throw new InvalidOperationException("Inline SSH launch failed.");
                ComposeTerminalText("smoke-placeholder-secret");
                if (setup.Input.SecretLength == 0 || Console.AutomationText().Contains("smoke-placeholder-secret"))
                    throw new InvalidOperationException("The SSH password prompt is not hidden.");
                await RenderWait();
                Capture(Path.Combine(output, "ssh-password.png"), dpi.PixelsPerInchX);
                setup.Input.Reset();
                using var trustDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var trust = AskHostTrust(setup, new Lumen.Ssh.SshHostKey("ssh-ed25519",
                    "SHA256:0000000000000000000000000000000000000000000"), trustDeadline.Token);
                await Until(() => setup.Input.Mode == PromptMode.Trust);
                ComposeTerminalText("no");
                await SubmitPrompt(setup);
                if (await trust) throw new InvalidOperationException("Declined host key was accepted.");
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
                await tab.Session.SendAsync(tab.Session.Encoding.GetBytes("\x1b[32mOK\x1b[0m  Link established\r\n192.168.1.1 login: "));
                await Until(() => contains("Link established") && Console.DrawnRevision == tab.Session.Revision);
                CheckTitleAlignment();
                Capture(Path.Combine(output, "dark.png"), dpi.PixelsPerInchX);
                Width = 450;
                Height = 530;
                await RenderWait();
                CheckTitleAlignment();
                Capture(Path.Combine(output, "narrow.png"), dpi.PixelsPerInchX);
                Capture(Path.Combine(output, "narrow-150-percent-surface.png"), 144);
                Width = 820;
                Height = 550;
                ToggleHex(tab);
                await RenderWait();
                Capture(Path.Combine(output, "hex.png"), dpi.PixelsPerInchX);
                ToggleHex(tab);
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
                { Passed = true, ActualDpi = dpi.PixelsPerInchX, Checks = "window and chrome, title bar alignment in wide and narrow windows, serial and SSH new-session dialogs, save/reload/open, reuse and replacement of an open saved session, cards, direct terminal input, ANSI, CJK, Hex, floating search keeps viewport height, lock, tab menu disconnect, inline SSH and host key rejection" }));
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

    private void CheckTitleAlignment()
    {
        var tab = (FrameworkElement)Tabs.SelectedItem;
        FrameworkElement[] controls = [tab, NewButton, ProfilesButton, ToolsButton, MaximizeButton];
        foreach (var control in controls)
        {
            var center = control.TranslatePoint(new Point(control.ActualWidth / 2, control.ActualHeight / 2), TitleBar);
            if (Math.Abs(center.Y - TitleBar.ActualHeight / 2) > 1.5)
                throw new InvalidOperationException($"Title bar alignment drifted: {control.Name} at {center.Y:F1}.");
        }
    }

    private async Task CheckSavedSessions(string output, double dpi)
    {
        const string testPort = "COM2147483647";
        var serial = CaptureDraft(ssh: false, "Router console") with { Port = testPort, Reconnect = false };
        var ssh = CaptureDraft(ssh: true, "Lab gateway");
        string temporary = Path.Combine(output, "profile-test-" + Guid.NewGuid().ToString("N") + ".json");
        storePath = temporary;
        try
        {
            await OpenProfile(serial, save: true);
            var serialTab = (System.Windows.Controls.TabItem)Tabs.SelectedItem;
            var serialSession = active!.Session;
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

            saved = [];
            await LoadSaved();
            if (saved.Length != 2 || !saved.Any(profile => profile.Port == testPort && profile.Settings.Baud == 9600) ||
                !saved.Any(profile => profile.Ssh == new SshEndpoint("example.invalid", 10022, "operator")))
                throw new InvalidOperationException("Saved session reload did not preserve both connection types.");
            var menu = SavedSessionsMenu(active!);
            OpenMenu(ProfilesButton, menu);
            await RenderWait();
            Capture(menu, Path.Combine(output, "saved-sessions.png"), dpi);
            var entry = menu.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => item.Header is string label && label.StartsWith("SSH", StringComparison.Ordinal));
            menu.IsOpen = false;
            var savedSsh = saved.Single(profile => profile.Ssh is not null);
            entry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            await Until(() => active?.Profile == savedSsh && active.Input.Mode == PromptMode.Password);
            await OpenSavedProfile(savedSsh);
            if (active?.Input.Mode != PromptMode.Password || Tabs.Items.Count != 1)
                throw new InvalidOperationException("Opening a saved SSH session did not reuse its tab or show the password prompt.");
            await CloseTab((System.Windows.Controls.TabItem)Tabs.SelectedItem);
            await OpenSavedProfile(saved.Single(profile => profile.Ssh is null));
            var workspace = active!;
            var reopenedSerial = workspace.Session;
            await Until(() => reopenedSerial.State == SessionState.Offline && reopenedSerial.Detail.Length > 0);
            await reopenedSerial.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection()), reconnect: false);
            await Until(() => reopenedSerial.State == SessionState.Online);
            workspace.Profile = workspace.Profile with { Serial = workspace.Profile.Settings with { Baud = 19200 } };
            int openTabs = Tabs.Items.Count;
            await OpenSavedProfile(saved.Single(profile => profile.Ssh is null));
            if (!ReferenceEquals(active, workspace) || Tabs.Items.Count != openTabs ||
                workspace.Profile.Settings.Baud != 19200)
                throw new InvalidOperationException("A saved serial session opened a duplicate tab after its live configuration changed.");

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
                save: true, replaceNamed: true);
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
        }
        finally
        {
            storePath = null;
            savedLoadFailed = false;
            saved = [];
            if (File.Exists(temporary)) File.Delete(temporary);
            if (File.Exists(temporary + ".lock")) File.Delete(temporary + ".lock");
        }

        SessionProfile CaptureDraft(bool ssh, string name)
        {
            var dialog = new SessionDialog(this, ["COM3"]);
            Exception? failure = null;
            dialog.ContentRendered += (_, _) =>
            {
                try
                {
                    dialog.ProfileName.Text = name;
                    dialog.SaveSession.IsChecked = true;
                    if (ssh)
                    {
                        dialog.SshType.IsChecked = true;
                        dialog.Host.Text = "example.invalid";
                        dialog.UserName.Text = "operator";
                        dialog.SshPort.Text = "10022";
                    }
                    else dialog.Baud.Text = "9600";
                    dialog.UpdateLayout();
                    Capture(dialog.Sheet, Path.Combine(output, ssh ? "new-ssh.png" : "new-serial.png"), dpi);
                    dialog.OpenButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    if (dialog.IsVisible) throw new InvalidOperationException("New session validation failed: " + dialog.Error.Text);
                }
                catch (Exception ex) { failure = ex; dialog.Close(); }
            };
            if (dialog.ShowDialog() == true && dialog.Save && dialog.Profile is { } profile) return profile;
            throw new InvalidOperationException("New session dialog failed.", failure);
        }
    }

    private void Capture(string path, double dpi) => Capture(Root, path, dpi);

    private static void Capture(FrameworkElement surface, string path, double dpi)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth * dpi / 96),
            (int)Math.Ceiling(surface.ActualHeight * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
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
