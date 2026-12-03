using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Lumen.Core;
using Lumen.Ssh;

namespace Lumen;

public partial class MainWindow
{
    private enum PromptMode { None, Command, Password, Trust, Hex }
    private sealed class LineInput
    {
        public PromptMode Mode;
        public string Text = "";
        public int Cursor;
        public char[]? Secret;
        public int SecretLength;
        public TaskCompletionSource<bool>? Trust;
        public SshHostKey? HostKey;

        public void Reset(PromptMode mode = PromptMode.None)
        {
            if (Secret is not null) Array.Clear(Secret);
            Secret = null;
            SecretLength = 0;
            Text = "";
            Cursor = 0;
            Mode = mode;
            Trust?.TrySetResult(false);
            Trust = null;
            HostKey = null;
        }

        public void Insert(string input)
        {
            if (Mode == PromptMode.Password)
            {
                Secret ??= new char[512];
                foreach (char c in input)
                    if (!char.IsControl(c) && SecretLength < Secret.Length) Secret[SecretLength++] = c;
                return;
            }
            string printable = new(input.Where(c => !char.IsControl(c)).Take(Math.Max(0, 512 - Text.Length)).ToArray());
            Text = Text.Insert(Cursor, printable);
            Cursor += printable.Length;
        }

        public byte[] TakePassword()
        {
            if (SecretLength == 0) throw new InvalidOperationException("Enter the SSH password.");
            byte[] password = Encoding.UTF8.GetBytes(Secret!, 0, SecretLength);
            Reset();
            return password;
        }

        public void Backspace()
        {
            if (Mode == PromptMode.Password)
            {
                if (SecretLength == 0) return;
                Secret![--SecretLength] = '\0';
                if (SecretLength > 0 && char.IsHighSurrogate(Secret[SecretLength - 1])) Secret[--SecretLength] = '\0';
            }
            else if (Cursor > 0)
            {
                int previous = PreviousCharacter();
                Text = Text.Remove(previous, Cursor - previous);
                Cursor = previous;
            }
        }

        public void Move(Key key)
        {
            if (Mode == PromptMode.Password) return;
            if (key == Key.Delete && Cursor < Text.Length) Text = Text.Remove(Cursor, NextCharacter() - Cursor);
            else if (key == Key.Home) Cursor = 0;
            else if (key == Key.End) Cursor = Text.Length;
            else if (key == Key.Left) Cursor = PreviousCharacter();
            else if (key == Key.Right) Cursor = NextCharacter();
        }

        private int NextCharacter() => Cursor >= Text.Length ? Text.Length
            : Cursor + (char.IsHighSurrogate(Text[Cursor]) && Cursor + 1 < Text.Length && char.IsLowSurrogate(Text[Cursor + 1]) ? 2 : 1);
        private int PreviousCharacter() => Cursor == 0 ? 0
            : Cursor - (Cursor > 1 && char.IsLowSurrogate(Text[Cursor - 1]) && char.IsHighSurrogate(Text[Cursor - 2]) ? 2 : 1);
    }

    private HostKeys? hostKeys;

    private HostKeys KnownHosts => hostKeys ??= new(Path.Combine(Path.GetDirectoryName(ProfilePath())!, "ssh-hosts.json"));

    private static bool HasPrompt(Workspace tab) =>
        tab.Input.Mode != PromptMode.None || (tab.Session.State == SessionState.Offline && !tab.Demo && !tab.IsStart);

    private static bool IsSshConnecting(Workspace tab) =>
        tab.Profile.Ssh is not null && tab.Session.State == SessionState.Connecting;

    private void DrawPrompt(Workspace tab)
    {
        if (!ReferenceEquals(active, tab)) return;
        var input = tab.Input;
        string? label = input.Mode switch
        {
            PromptMode.Password => "Password: ",
            PromptMode.Hex => "Hex bytes: ",
            PromptMode.Trust when input.HostKey is { } key =>
                $"New SSH host key ({key.Algorithm}).\n{key.Fingerprint[..Math.Min(33, key.Fingerprint.Length)]}\n{key.Fingerprint[Math.Min(33, key.Fingerprint.Length)..]}\nTrust this key? Type yes or no: ",
            _ when HasPrompt(tab) => "lumen> ",
            _ => null
        };
        bool hidden = input.Mode == PromptMode.Password;
        Console.SetPrompt(label, hidden ? "" : input.Text, hidden ? 0 : input.Cursor, input.Mode == PromptMode.Hex);
    }

    private void BeginSshShell()
    {
        if (active is not { Session.State: SessionState.Offline, Demo: false } tab || tab.Input.Mode != PromptMode.None)
            tab = ShowStart();
        tab.Input.Reset(PromptMode.Command);
        tab.Input.Insert("ssh ");
        Console.Focus();
        Refresh(force: true);
    }

    private void BeginHex()
    {
        var tab = active;
        if (tab is null || tab.Session.State != SessionState.Online) throw new IOException("Connect a session first.");
        if (tab.Session.Locked) throw new InvalidOperationException("Session is locked.");
        tab.Input.Reset(PromptMode.Hex);
        Console.Focus();
        Refresh(force: true);
    }

    private async Task SubmitPrompt(Workspace tab)
    {
        var input = tab.Input;
        switch (input.Mode)
        {
            case PromptMode.Password:
                await ConnectSsh(tab, input.TakePassword());
                return;
            case PromptMode.Trust:
                string answer = input.Text.Trim();
                if (!answer.Equals("yes", StringComparison.OrdinalIgnoreCase) && !answer.Equals("no", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Type yes or no to answer the host key prompt.");
                var confirmation = input.Trust;
                input.Trust = null;
                input.Reset();
                DrawPrompt(tab);
                confirmation?.TrySetResult(answer.Equals("yes", StringComparison.OrdinalIgnoreCase));
                return;
            case PromptMode.Hex:
                byte[] bytes = TerminalInput.ParseHex(input.Text);
                input.Reset();
                if (bytes.Length != 0) await tab.Session.SendAsync(bytes);
                return;
        }

        string entered = input.Text.Trim();
        if (entered.Length == 0)
        {
            if (tab.Profile.Ssh is not null) PreparePassword(tab);
            return;
        }
        var endpoint = SshEndpoint.Parse(entered);
        if (tab.History.Count == 0 || tab.History[^1] != entered) tab.History.Add(entered);
        if (tab.History.Count > 100) tab.History.RemoveAt(0);
        tab.HistoryPosition = tab.History.Count;
        input.Reset();
        if (tab.Profile.Ssh != endpoint)
        {
            var profile = new SessionProfile("SSH · " + endpoint.Display, Encoding: "UTF-8", Newline: "CR",
                Reconnect: false, Ssh: endpoint);
            if (tab.IsStart && tab.Session.Received == 0)
                await ApplyProfile(tab, profile with { Encoding = tab.Profile.Encoding, History = tab.Profile.History });
            else
            {
                AddTab(profile);
                tab = active!;
            }
        }
        PreparePassword(tab);
    }

    private bool InsertPromptText(Workspace tab, string text)
    {
        if (!HasPrompt(tab)) return false;
        tab.Input.Insert(text);
        DrawPrompt(tab);
        return true;
    }

    private void PreparePassword(Workspace tab)
    {
        if (tab.Session.Locked) throw new InvalidOperationException("Session is locked.");
        tab.Input.Reset(PromptMode.Password);
        tab.Report(tab.Stamp, null);
        if (ReferenceEquals(active, tab)) Console.Focus();
        Refresh(force: true);
    }

    private async Task ConnectSsh(Workspace tab, byte[] password)
    {
        try
        {
            var endpoint = tab.Profile.Ssh ?? throw new InvalidOperationException("Enter an SSH destination first.");
            var keyStore = KnownHosts;
            tab.ManualGeneration++;
            tab.Report(tab.Stamp, null);
            await tab.Session.StartAsync(token => SshConnection.OpenAsync(endpoint, password, tab.Session.Viewport,
                (key, cancellation) => keyStore.VerifyAsync(endpoint, key, (hostKey, stop) => AskHostTrust(tab, hostKey, stop), cancellation),
                token, enableSftp: true), reconnect: false, onStopped: () => CryptographicOperations.ZeroMemory(password));
        }
        catch
        {
            CryptographicOperations.ZeroMemory(password);
            throw;
        }
    }

    private async Task<bool> AskHostTrust(Workspace tab, SshHostKey key, CancellationToken token)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (closing) { answer.TrySetResult(false); return; }
                tab.Input.Reset(PromptMode.Trust);
                tab.Input.Trust = answer;
                tab.Input.HostKey = key;
                if (ReferenceEquals(active, tab)) Console.Focus();
                Refresh();
            }, DispatcherPriority.Normal, token);
            return await answer.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            if (!answer.Task.IsCompleted && !Dispatcher.HasShutdownStarted)
                await Dispatcher.InvokeAsync(() =>
                {
                    if (tab.Input.Trust != answer) return;
                    tab.Input.Reset();
                    Refresh();
                });
        }
    }

    private async Task PromptKey(Workspace tab, Key key, ModifierKeys modifiers)
    {
        var input = tab.Input;
        if (key == Key.Escape || (modifiers == ModifierKeys.Control && key == Key.C))
        {
            input.Reset();
            DrawPrompt(tab);
            if (IsSshConnecting(tab))
                await tab.Session.StopAsync();
        }
        else if (IsSshConnecting(tab) && input.Mode == PromptMode.None) return;
        else if (key == Key.Enter) await SubmitPrompt(tab);
        else if (key == Key.Back) input.Backspace();
        else if (key is Key.Up or Key.Down)
        {
            if (input.Mode is PromptMode.None or PromptMode.Command && tab.History.Count > 0)
            {
                tab.HistoryPosition = Math.Clamp(tab.HistoryPosition + (key == Key.Up ? -1 : 1), 0, tab.History.Count);
                input.Text = tab.HistoryPosition == tab.History.Count ? "" : tab.History[tab.HistoryPosition];
                input.Cursor = input.Text.Length;
            }
        }
        else input.Move(key);
        DrawPrompt(tab);
    }

    private async Task ForgetSshHost(Workspace tab)
    {
        if (tab.Profile.Ssh is not { } endpoint) throw new InvalidOperationException("Select an SSH session first.");
        if (tab.Session.State != SessionState.Offline) throw new InvalidOperationException("Disconnect the SSH session before forgetting its key.");
        if (FormDialog.Confirm(this, "Forget SSH host key", $"Forget the saved SSH host key for {endpoint.Display}?", "Forget")
            != Confirmation.Accept)
            return;
        await KnownHosts.ForgetAsync(endpoint);
        tab.Report(tab.Stamp, "SSH host key removed.");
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
}
