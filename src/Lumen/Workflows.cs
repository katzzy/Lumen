using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Lumen.Core;
using Lumen.Serial;
using Microsoft.Win32;

namespace Lumen;

public partial class MainWindow
{
    private void ToolsClick(object sender, RoutedEventArgs e)
    {
        if (active is { } tab) OpenMenu(ToolsButton, SessionToolsMenu(tab));
    }

    private ContextMenu SessionToolsMenu(Workspace tab)
    {
        if (tab.IsStart)
            return Menu(
                ("Open SSH in terminal", () => { BeginSshShell(); return Task.CompletedTask; }),
                ("Session settings…", () => EditSessionSettings(tab)),
                ("Refresh COM ports", RefreshPorts));

        bool offline = tab.Session.State == SessionState.Offline;
        bool online = tab.Session.State == SessionState.Online;
        bool canSend = online && !tab.Session.Locked;
        bool serial = tab.Profile.Ssh is null && !tab.Demo;
        var choices = new List<(string, Func<Task>)>
        {
            (offline ? "Connect" : "Disconnect", () => ConnectFromMenu(tab))
        };
        if (offline) choices.Add(("Session settings…", () => EditSessionSettings(tab)));
        choices.AddRange([
            ("Find in terminal", () => { OpenFind(); return Task.CompletedTask; }),
            (tab.Hex ? "Show terminal text" : "Show hex view", () => { ToggleHex(tab); return Task.CompletedTask; }),
            (tab.Session.Locked ? "Unlock session" : "Lock session", () => { ToggleLock(tab); return Task.CompletedTask; }),
            ("-", () => Task.CompletedTask),
            ("Open SSH in terminal", () => { BeginSshShell(); return Task.CompletedTask; }),
            ("Open memory demo", OpenDemo)
        ]);
        if (canSend) choices.Add(("Send hex bytes in terminal", () => { BeginHex(); return Task.CompletedTask; }));
        if (serial)
        {
            choices.Add(("-", () => Task.CompletedTask));
            choices.Add(("Refresh COM ports", RefreshPorts));
            if (online) choices.AddRange([
                ("Change live baud rate…", () => ChangeBaud(tab)),
                ("DTR / RTS / DSR…", () => Lines(tab)),
                ("Send 250 ms Break", () => SerialAction(tab, (port, token) => port.BreakAsync(TimeSpan.FromMilliseconds(250), token)))
            ]);
        }
        else if (offline && tab.Profile.Ssh is not null)
        {
            choices.Add(("-", () => Task.CompletedTask));
            choices.Add(("Forget saved SSH host key…", () => ForgetSshHost(tab)));
        }
        choices.Add(("-", () => Task.CompletedTask));
        foreach (var quick in canSend ? tab.Profile.Commands ?? [] : [])
        {
            string name = quick.Name.Replace("_", "__");
            choices.Add((name, async () =>
            {
                var stamp = tab.Stamp;
                await tab.Session.SendAsync(tab.Session.Encoding.GetBytes(quick.Text + TerminalInput.Ending(tab.Profile.Newline)));
                tab.Report(stamp, "Sent " + quick.Name + ".");
                Console.Focus();
            }));
        }
        choices.AddRange([
            ("Edit quick commands…", () => EditCommands(tab)),
            ("Edit highlight rules…", () => EditHighlights(tab))
        ]);
        if (canSend && tab.Script is null && tab.Transfer is null)
            choices.Add(("Run script / Expect…", () => RunScript(tab)));
        if (tab.Script is not null)
            choices.Add(("Cancel script", () => { tab.Script?.Cancel(); return Task.CompletedTask; }));
        if (online) choices.AddRange([
            ("-", () => Task.CompletedTask),
            ("Start text log…", () => StartLog(tab, false)),
            ("Start raw log…", () => StartLog(tab, true)),
            ("Stop logging", () => StopLog(tab))
        ]);
        if (serial && canSend && tab.Transfer is null && tab.Script is null)
            choices.AddRange([
                ("-", () => Task.CompletedTask),
                ("Send file…", () => TransferFile(tab, true)),
                ("Receive file…", () => TransferFile(tab, false))
            ]);
        var menu = Menu(choices.ToArray());
        var savedEntry = new MenuItem { Header = "Saved sessions…", Style = (Style)FindResource("SessionMenuItem") };
        savedEntry.Click += (_, _) => OpenMenu(ToolsButton, SavedSessionsMenu(tab));
        menu.Items.Insert(0, savedEntry);
        return menu;
    }

    private static Task SerialAction(Workspace tab, Func<WindowsSerial, CancellationToken, Task> action) =>
        tab.Session.ControlAsync((connection, token) => action(connection as WindowsSerial
            ?? throw new InvalidOperationException("This action requires a COM connection."), token));

    private async Task ChangeBaud(Workspace tab)
    {
        if (tab.Session.State != SessionState.Online || tab.Demo) throw new InvalidOperationException("Open a COM connection first.");
        var stamp = tab.Stamp;
        var form = new Form(this, "Live baud rate", 360);
        var entry = form.Text("_Baud rate", tab.Profile.Settings.Baud.ToString());
        int baud = 0;
        form.Validate = () => { baud = int.Parse(entry.Text); (tab.Profile.Settings with { Baud = baud }).Validate(); };
        if (form.ShowDialog() != true || stamp != tab.Stamp) return;
        await SerialAction(tab, (port, _) =>
        {
            port.ChangeBaud(baud);
            Volatile.Write(ref tab.Profile, tab.Profile with { Serial = tab.Profile.Settings with { Baud = baud } });
            return Task.CompletedTask;
        });
        tab.Report(stamp, "Baud rate updated.");
    }

    private async Task Lines(Workspace tab)
    {
        var stamp = tab.Stamp;
        bool dsr = false;
        await SerialAction(tab, (port, _) => { dsr = port.GetDsr(); return Task.CompletedTask; });
        var form = new Form(this, dsr ? "Modem lines · DSR asserted" : "Modem lines · DSR clear", 360);
        var dtr = form.Flag("Assert DTR", tab.Profile.Settings.Dtr);
        var rts = form.Flag("Assert RTS", tab.Profile.Settings.Rts);
        dtr.IsEnabled = tab.Profile.Settings.Flow != FlowControl.DtrDsr;
        rts.IsEnabled = tab.Profile.Settings.Flow != FlowControl.RtsCts;
        if (form.ShowDialog() != true || stamp != tab.Stamp) return;
        bool nextDtr = dtr.IsChecked == true, nextRts = rts.IsChecked == true;
        await SerialAction(tab, (port, _) =>
        {
            port.SetLines(nextDtr, nextRts);
            Volatile.Write(ref tab.Profile, tab.Profile with { Serial = tab.Profile.Settings with { Dtr = nextDtr, Rts = nextRts } });
            return Task.CompletedTask;
        });
        tab.Report(stamp, "Modem lines updated.");
    }

    private Task EditCommands(Workspace tab)
    {
        var form = new Form(this, "Quick commands");
        var editor = form.Text("One command per line (name | command)", string.Join(Environment.NewLine,
            (tab.Profile.Commands ?? []).Select(x => $"{x.Name} | {x.Text}")), multiline: true);
        QuickCommand[] commands = [];
        form.Validate = () => commands = Entries(editor.Text).Select(pair => new QuickCommand(pair.First, pair.Second)).ToArray();
        if (form.ShowDialog() == true)
        {
            tab.Profile = tab.Profile with { Commands = commands };
            tab.Report(tab.Stamp, "Quick commands updated.");
        }
        return Task.CompletedTask;
    }

    private Task EditHighlights(Workspace tab)
    {
        var form = new Form(this, "Highlight rules");
        var editor = form.Text("One rule per line (#RRGGBB | regular expression)", string.Join(Environment.NewLine,
            (tab.Profile.Highlights ?? []).Select(x => $"{x.Color} | {x.Pattern}")), multiline: true);
        HighlightRule[] rules = [];
        form.Validate = () =>
        {
            rules = Entries(editor.Text).Select(pair => new HighlightRule(pair.Second, pair.First)).ToArray();
            HighlightRule.ValidateAll(rules);
        };
        if (form.ShowDialog() == true)
        {
            tab.Profile = tab.Profile with { Highlights = rules };
            if (ReferenceEquals(active, tab)) Console.Bind(tab.Session, tab.Hex, rules, Console.Following ? null : Console.Offset);
            tab.Report(tab.Stamp, "Highlights updated.");
        }
        return Task.CompletedTask;
    }

    private static IEnumerable<(string First, string Second)> Entries(string text)
    {
        foreach (string raw in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            int separator = raw.IndexOf('|');
            if (separator <= 0 || raw[..separator].Trim().Length == 0)
                throw new FormatException("Use a | separator on each line.");
            string second = raw[(separator + 1)..].TrimEnd('\r');
            if (second.StartsWith(' ')) second = second[1..];
            yield return (raw[..separator].Trim(), second);
        }
    }

    private async Task RunScript(Workspace tab)
    {
        if (tab.Script is not null) throw new InvalidOperationException("A script is already running.");
        var stamp = tab.Stamp;
        var form = new Form(this, "Automation script");
        var editor = form.Text("One instruction per line (send, hex, wait ms, expect)", "# send help\r\n# expect ready", multiline: true);
        if (form.ShowDialog() != true || stamp != tab.Stamp) return;
        using var cancel = new CancellationTokenSource();
        tab.Script = cancel;
        string script = editor.Text, newline = TerminalInput.Ending(tab.Profile.Newline);
        try
        {
            tab.Report(stamp, "Script running.");
            await tab.Session.ScriptAsync(script, newline, cancel.Token);
            tab.Report(stamp, "Script finished.");
        }
        finally { tab.Script = null; }
    }

    private async Task StartLog(Workspace tab, bool raw)
    {
        if (tab.Session.State != SessionState.Online) throw new InvalidOperationException("Connect a session first.");
        var stamp = tab.Stamp;
        var dialog = new SaveFileDialog { Title = raw ? "Raw receive log" : "Text receive log",
            Filter = raw ? "Binary log|*.bin|All files|*.*" : "UTF-8 log|*.log|All files|*.*",
            OverwritePrompt = false, AddExtension = true };
        if (dialog.ShowDialog(this) != true || stamp != tab.Stamp) return;
        string path = dialog.FileName;
        await tab.Session.SetLogAsync(path, raw);
        tab.Report(stamp, "Logging to " + path);
    }

    private async Task StopLog(Workspace tab)
    {
        var stamp = tab.Stamp;
        await tab.Session.SetLogAsync(null, false);
        tab.Report(stamp, "Log closed.");
    }

    private async Task TransferFile(Workspace tab, bool sending)
    {
        if (tab.Demo || tab.Profile.Ssh is not null || tab.Session.State != SessionState.Online)
            throw new InvalidOperationException("File transfer requires a COM connection and a remote peer.");
        if (tab.Transfer is not null) throw new InvalidOperationException("A file transfer is already running.");
        if (tab.Script is not null) throw new InvalidOperationException("Wait for the script to finish or cancel it.");
        if (tab.Session.Locked) throw new InvalidOperationException("Unlock the session first.");
        var stamp = tab.Stamp;
        var form = new Form(this, sending ? "Send one file" : "Receive one file", 410);
        string[] names = ["XMODEM (CRC)", "XMODEM-1K (CRC)", "XMODEM-Checksum", "YMODEM (single file)"];
        ComboBox choice = form.Choice("_Protocol", names, names[0]);
        var strip = !sending ? form.Flag("Remove trailing 0x1A from the last XMODEM block", false) : null;
        if (strip is not null)
            choice.SelectionChanged += (_, _) => strip.IsEnabled = choice.SelectedIndex != (int)ModemProtocol.Ymodem;
        if (form.ShowDialog() != true) return;
        var protocol = (ModemProtocol)choice.SelectedIndex;
        bool stripPadding = strip?.IsChecked == true;
        FileDialog picker = sending ? new OpenFileDialog { Title = "Select file to send" } :
            new SaveFileDialog { Title = "Choose receive destination", OverwritePrompt = false, AddExtension = false };
        if (picker.ShowDialog(this) != true || stamp != tab.Stamp) return;
        string path = picker.FileName;
        using var cancel = new CancellationTokenSource();
        tab.Transfer = cancel;
        tab.Progress = new(0, null, 0);
        tab.Report(stamp, sending ? "Sending " + Path.GetFileName(path) : "Receiving into " + Path.GetFileName(path));
        var progress = new Progress<TransferProgress>(p =>
        {
            if (!ReferenceEquals(tab.Transfer, cancel) || tab.Stamp != stamp || tab.Progress == p) return;
            tab.Progress = p;
            if (ReferenceEquals(active, tab)) RequestRefresh();
        });
        try
        {
            await tab.Session.TransferAsync((wire, token) =>
            {
                var modem = new Modem(wire, protocol, progress);
                return sending ? modem.SendAsync(path, token) : modem.ReceiveAsync(path, stripPadding, ConfirmOverwrite, token);
            }, cancel.Token);
            tab.Report(stamp, (sending ? "Sent " : "Received ") + Path.GetFileName(path) + ".");
        }
        finally { tab.Transfer = null; }
    }

    private Task<bool> ConfirmOverwrite(string path, CancellationToken token) => Dispatcher.InvokeAsync(() =>
    {
        token.ThrowIfCancellationRequested();
        return Form.Confirm(this, "Replace file", $"Replace the existing file?\n\n{path}", "Replace") == Confirmation.Accept;
    }, cancellationToken: token, priority: System.Windows.Threading.DispatcherPriority.Normal).Task;

    private void CancelTransferClick(object sender, RoutedEventArgs e) => active?.Transfer?.Cancel();

    private bool newSessionOpen;

    private async Task NewSession()
    {
        if (newSessionOpen) return;
        newSessionOpen = true;
        try
        {
            if (devices.Length == 0) await RefreshPorts();
            if (closing) return;
            var dialog = new SessionDialog(this, devices);
            if (dialog.ShowDialog() != true || dialog.Profile is not { } profile) return;
            bool save = dialog.Save;
            SessionProfile? replacement = null;
            if (save && saved.FirstOrDefault(existing => SameName(existing.Name, profile.Name)) is { } named)
            {
                var reply = Form.Confirm(this, "Replace saved session",
                    $"A saved session named “{profile.Name}” already exists.", "Replace", "Open only");
                if (reply == Confirmation.Cancel) return;
                save = reply == Confirmation.Accept;
                if (save) replacement = named;
            }
            await OpenProfile(profile, save, replacement);
        }
        finally { newSessionOpen = false; }
    }

    private async Task OpenProfile(SessionProfile profile, bool save = false, SessionProfile? replacement = null)
    {
        TabItem? starter = Tabs.SelectedItem is TabItem
        {
            Tag: Workspace { IsStart: true,
                Session: { State: SessionState.Offline, Received: 0 }, Input: { Mode: PromptMode.None, Text: "" } }
        } item ? item : null;
        Workspace tab = AddTab(profile);
        if (starter is not null) Tabs.Items.Remove(starter);
        Console.Focus();
        try
        {
            if (save) await SaveProfile(tab, replacement);
            if (!closing && Tabs.Items.OfType<TabItem>().Any(existing => ReferenceEquals(existing.Tag, tab)))
                await Connect(tab);
        }
        catch (Exception ex) { tab.Report(tab.Stamp, ex.Message); }
        Refresh(force: true);
    }

    private async Task OpenSavedProfile(SessionProfile profile)
    {
        var item = Tabs.Items.OfType<TabItem>().FirstOrDefault(open =>
            open.Tag is Workspace tab && profile.Id != Guid.Empty && tab.SavedProfileId == profile.Id);
        if (item?.Tag is not Workspace existing)
        {
            await OpenProfile(profile);
            return;
        }
        Tabs.SelectedItem = item;
        Console.Focus();
        if (existing.Session.State == SessionState.Offline && existing.Input.Mode == PromptMode.None)
            await Connect(existing);
    }

    private void ProfilesClick(object sender, RoutedEventArgs e)
    {
        if (active is { } tab && sender is FrameworkElement anchor) OpenMenu(anchor, SavedSessionsMenu(tab));
    }

    private ContextMenu SavedSessionsMenu(Workspace tab)
    {
        var choices = new List<(string, Func<Task>)>();
        foreach (var profile in saved)
        {
            string type = profile.Ssh is null ? "COM" : "SSH";
            choices.Add((type + "   " + profile.Name.Replace("_", "__"), () => OpenSavedProfile(profile)));
        }
        if (choices.Count > 0) choices.Add(("-", () => Task.CompletedTask));
        choices.Add(("Reload saved sessions", async () =>
        {
            await LoadSaved();
            tab.Report(tab.Stamp, "Saved sessions reloaded.");
        }));
        if (!tab.Demo) choices.Add(("Save current session", () => SaveProfile(tab)));
        choices.AddRange([
            ("Import profiles…", () => ImportProfiles(tab)),
            ("Export saved profiles…", () => ExportProfiles(tab)),
            ("Delete saved profile…", () => DeleteProfile(tab))
        ]);
        return Menu(choices.ToArray());
    }

    private readonly System.Threading.SemaphoreSlim profileGate = new(1, 1);
    private bool savedLoadFailed;
    private string ProfilePath() => storePath ??= File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag"))
        ? Path.Combine(AppContext.BaseDirectory, "data", "sessions.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumen2", "sessions.json");

    private async Task LoadSaved()
    {
        await profileGate.WaitAsync();
        try
        {
            string path = ProfilePath();
            saved = await Task.Run(() => ProfileStore.LoadSavedAsync(path));
            savedLoadFailed = false;
        }
        catch (ProfileReadException)
        {
            savedLoadFailed = true;
            throw;
        }
        finally { profileGate.Release(); }
    }

    private sealed class ProfileNameConflict(SessionProfile existing) : Exception
    {
        public SessionProfile Existing { get; } = existing;
    }

    private async Task SaveProfile(Workspace tab, SessionProfile? replacement = null,
        Func<SessionProfile, bool>? confirmReplace = null)
    {
        if (tab.Demo) throw new InvalidOperationException("Memory demo sessions are temporary.");
        var profile = tab.Profile;
        var id = tab.SavedProfileId;
        string? confirmed = replacement is null ? null : JsonSerializer.Serialize(replacement);
        SessionProfile[] next;
        while (true)
        {
            try
            {
                next = await UpdateSaved(tab, items =>
                {
                    var original = items.FirstOrDefault(item => item.Id == id);
                    var named = items.FirstOrDefault(item => SameName(item.Name, profile.Name));
                    if (named is not null && original is not null && named.Id != original.Id)
                        throw new IOException("Another saved session already has this name.");
                    if (named is not null && original is null &&
                        (confirmed is null || JsonSerializer.Serialize(named) != confirmed))
                        throw new ProfileNameConflict(named);
                    var updated = profile with { Id = (original ?? named)?.Id ?? Guid.NewGuid() };
                    return items.Where(item => item.Id != updated.Id).Append(updated).ToArray();
                }, "Session saved.");
                break;
            }
            catch (ProfileNameConflict conflict)
            {
                var existing = conflict.Existing;
                bool accepted = confirmReplace?.Invoke(existing) ?? (Form.Confirm(this, "Replace saved session",
                    $"Replace the saved session “{existing.Name}”?", "Replace") == Confirmation.Accept);
                if (!accepted) return;
                confirmed = JsonSerializer.Serialize(existing);
            }
        }
        Guid savedId = next.Single(item => SameName(item.Name, profile.Name)).Id;
        foreach (var item in Tabs.Items.OfType<TabItem>())
            if (item.Tag is Workspace other && other != tab && other.SavedProfileId == savedId)
                other.SavedProfileId = Guid.Empty;
        tab.SavedProfileId = savedId;
    }

    private async Task ImportProfiles(Workspace tab)
    {
        var picker = new OpenFileDialog { Filter = "JSON profiles|*.json" };
        if (picker.ShowDialog(this) != true) return;
        var imported = await Task.Run(() => ProfileStore.LoadAsync(picker.FileName));
        await UpdateSaved(tab, items =>
        {
            var merged = items.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var profile in imported)
            {
                Guid id = merged.TryGetValue(profile.Name, out var previous) ? previous.Id : Guid.NewGuid();
                merged[profile.Name] = profile with { Id = id };
            }
            return merged.Values.ToArray();
        }, $"Imported {imported.Length} profiles.");
    }

    private async Task ExportProfiles(Workspace tab)
    {
        var picker = new SaveFileDialog { Filter = "JSON profiles|*.json", FileName = "lumen-sessions.json" };
        if (picker.ShowDialog(this) != true) return;
        string path = ProfilePath();
        if (SameName(Path.GetFullPath(path), Path.GetFullPath(picker.FileName)))
            throw new IOException("Select a different file for the export.");
        if (savedLoadFailed) throw SavedRecoveryRequired();
        SessionProfile[] snapshot;
        try { snapshot = await Task.Run(() => ProfileStore.LoadSavedAsync(path)); }
        catch (ProfileReadException) { savedLoadFailed = true; throw; }
        try { await Task.Run(() => ProfileStore.SaveAsync(picker.FileName, snapshot)); }
        catch (Exception ex) { throw new IOException("Export failed. " + ex.Message, ex); }
        tab.Report(tab.Stamp, $"Exported {snapshot.Length} profiles.");
    }

    private async Task DeleteProfile(Workspace tab)
    {
        if (saved.Length == 0) throw new InvalidOperationException("There are no saved profiles.");
        var form = new Form(this, "Delete saved profile", 410);
        var choice = form.Choice("_Profile", saved.Select(x => x.Name), saved[0].Name);
        if (form.ShowDialog() != true) return;
        var name = (string)choice.SelectedItem;
        var profile = saved.FirstOrDefault(item => SameName(item.Name, name));
        if (profile is not null)
            await UpdateSaved(tab, items => items.Where(x => x.Id != profile.Id).ToArray(), "Saved profile deleted.");
    }

    private async Task<SessionProfile[]> UpdateSaved(Workspace tab, Func<SessionProfile[], SessionProfile[]> edit, string result)
    {
        await profileGate.WaitAsync();
        try
        {
            if (savedLoadFailed) throw SavedRecoveryRequired();
            string path = ProfilePath();
            saved = await Task.Run(() => ProfileStore.UpdateAsync(path, edit));
            tab.Report(tab.Stamp, result);
            return saved;
        }
        catch (ProfileReadException ex)
        {
            savedLoadFailed = true;
            throw new IOException("Session save blocked. " + ex.Message + " Repair the file and reload saved sessions.", ex);
        }
        catch (ProfileNameConflict) { throw; }
        catch (Exception ex) { throw new IOException("Session save failed. " + ex.Message, ex); }
        finally { profileGate.Release(); }
    }

    private static IOException SavedRecoveryRequired() =>
        new("Repair the saved profiles file and select Reload saved sessions before saving.");

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
