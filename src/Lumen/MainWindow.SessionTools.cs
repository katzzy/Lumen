using System.IO;
using System.Windows;
using System.Windows.Controls;
using Lumen.Core;
using Lumen.Serial;
using Microsoft.Win32;

namespace Lumen;

public partial class MainWindow
{
    private static Task SerialAction(Workspace tab, Func<WindowsSerial, CancellationToken, Task> action) =>
        tab.Session.ControlAsync((connection, token) => action(connection as WindowsSerial
            ?? throw new InvalidOperationException("This action requires a COM connection."), token));

    private async Task ChangeBaud(Workspace tab)
    {
        if (tab.Session.State != SessionState.Online || tab.Demo) throw new InvalidOperationException("Open a COM connection first.");
        var stamp = tab.Stamp;
        var form = new FormDialog(this, "Live baud rate", 360);
        var entry = form.Text("_Baud rate", tab.Profile.Settings.Baud.ToString());
        int baud = 0;
        form.Validate = () =>
        {
            baud = SerialOptions.ParseBaud(entry.Text);
            (tab.Profile.Settings with { Baud = baud }).Validate();
        };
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
        var form = new FormDialog(this, dsr ? "Modem lines · DSR asserted" : "Modem lines · DSR clear", 360);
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
        var form = new FormDialog(this, "Quick commands");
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
        var form = new FormDialog(this, "Highlight rules");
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
        var form = new FormDialog(this, "Automation script");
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
        var form = new FormDialog(this, sending ? "Send one file" : "Receive one file", 410);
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
        return FormDialog.Confirm(this, "Replace file", $"Replace the existing file?\n\n{path}", "Replace") == Confirmation.Accept;
    }, cancellationToken: token, priority: System.Windows.Threading.DispatcherPriority.Normal).Task;

    private void CancelTransferClick(object sender, RoutedEventArgs e) => active?.Transfer?.Cancel();
}
