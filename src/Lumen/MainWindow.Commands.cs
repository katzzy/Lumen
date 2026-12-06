using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow
{
    private sealed record SessionCommand(string Group, string Label, Func<Task> Execute, string? Shortcut = null);

    private ListCollectionView? commandView;
    private Workspace? commandTarget;
    private IInputElement? previousCommandFocus;

    private SessionCommand[] SessionCommands(Workspace tab)
    {
        var commands = new List<SessionCommand>();
        void Add(string group, params MenuCommand[] actions)
        {
            commands.AddRange(actions.Select(action => new SessionCommand(group, action.Label, action.Execute)));
        }
        void AddSavedSessions()
        {
            foreach (var profile in saved)
                commands.Add(new SessionCommand("Saved sessions", profile.Name,
                    () => OpenSavedProfile(profile), profile.Ssh is null ? "COM" : "SSH"));
        }

        if (tab.IsStart)
        {
            AddSavedSessions();
            Add("Sessions",
                Command("Manage saved sessions…", () => OpenMenu(StartSavedButton, SavedSessionsMenu(tab))),
                Command("Open SSH in terminal", BeginSshShell),
                new("Open memory demo", OpenDemo));
            Add("Connection", new MenuCommand("Session settings…", () => EditSessionSettings(tab)),
                new("Refresh COM ports", RefreshPorts));
            return commands.ToArray();
        }

        var state = tab.Session.State;
        bool offline = state == SessionState.Offline;
        bool online = state == SessionState.Online;
        bool canSend = online && !tab.Session.Locked;
        bool serial = tab.Profile.Ssh is null && !tab.Demo;
        bool busy = tab.Script is not null || tab.Transfer is not null;

        commands.Add(new("Terminal", "Find in terminal", () =>
        {
            OpenFind();
            return Task.CompletedTask;
        }, "Ctrl+F"));
        Add("Terminal",
            Command(tab.Hex ? "Show terminal text" : "Show hex view", () => ToggleHex(tab)),
            Command(tab.Session.Locked ? "Unlock session" : "Lock session", () => ToggleLock(tab)));
        if (canSend) Add("Terminal", Command("Send hex bytes in terminal", BeginHex));

        Add("Connection", new MenuCommand(offline ? "Connect" : "Disconnect", () => ConnectFromMenu(tab)));
        if (CanOpenRemoteFiles(tab)) Add("Connection", new MenuCommand("Remote files (SFTP)…", () => OpenRemoteFiles(tab)));
        if (offline) Add("Connection", new MenuCommand("Session settings…", () => EditSessionSettings(tab)));
        if (serial)
        {
            Add("Connection", new MenuCommand("Refresh COM ports", RefreshPorts));
            if (online) Add("Connection",
                new MenuCommand("Change live baud rate…", () => ChangeBaud(tab)),
                new("DTR / RTS / DSR…", () => Lines(tab)),
                new("Send 250 ms Break", () => SerialAction(tab, (port, token) => port.BreakAsync(TimeSpan.FromMilliseconds(250), token))));
        }
        else if (offline && tab.Profile.Ssh is not null)
            Add("Connection", new MenuCommand("Forget saved SSH host key…", () => ForgetSshHost(tab)));

        if (serial && canSend && !busy) Add("Transfer",
            new MenuCommand("Send file…", () => TransferFile(tab, true)),
            new("Receive file…", () => TransferFile(tab, false)));

        if (online) Add("Logging",
            new MenuCommand("Start text log…", () => StartLog(tab, false)),
            new("Start raw log…", () => StartLog(tab, true)),
            new("Stop logging", () => StopLog(tab)));

        if (canSend)
        {
            foreach (var quick in tab.Profile.Commands ?? [])
                Add("Automation", new MenuCommand(quick.Name, () => SendQuickCommand(tab, quick)));
        }
        Add("Automation", new MenuCommand("Edit quick commands…", () => EditCommands(tab)),
            new("Edit highlight rules…", () => EditHighlights(tab)));
        if (canSend && !busy) Add("Automation", new MenuCommand("Run script / Expect…", () => RunScript(tab)));
        if (tab.Script is not null) Add("Automation", Command("Cancel script", () => tab.Script?.Cancel()));

        Add("Sessions",
            Command("Manage saved sessions…", () => OpenMenu(ToolsButton, SavedSessionsMenu(tab), PlacementMode.Top)),
            Command("Open SSH in terminal", BeginSshShell),
            new("Open memory demo", OpenDemo));
        AddSavedSessions();
        return commands.ToArray();
    }

    private async Task SendQuickCommand(Workspace tab, QuickCommand quick)
    {
        var stamp = tab.Stamp;
        string message = quick.Text + TerminalInput.Ending(tab.Profile.Newline);
        await tab.Session.SendAsync(tab.Session.Encoding.GetBytes(message));
        tab.Report(stamp, "Sent " + quick.Name + ".");
        Console.Focus();
    }

    private void ToolsClick(object sender, RoutedEventArgs e)
    {
        if (CommandsOverlay.IsVisible) CloseCommands();
        else if (active is { } tab) ShowCommands(tab);
    }

    private void ShowCommands(Workspace tab)
    {
        if (openMenu is { } menu) menu.IsOpen = false;
        previousCommandFocus = Keyboard.FocusedElement;
        commandTarget = tab;
        CommandQuery.Clear();
        commandView = new ListCollectionView(SessionCommands(tab));
        commandView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SessionCommand.Group)));
        CommandList.ItemsSource = commandView;
        CommandsOverlay.Visibility = Visibility.Visible;
        FilterCommands();
        CommandQuery.Focus();
    }

    private void DismissCommands(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseCommands();
    }

    private void CloseCommands(bool restoreFocus = true)
    {
        if (CommandsOverlay is not { Visibility: Visibility.Visible }) return;
        CommandsOverlay.Visibility = Visibility.Collapsed;
        CommandList.ItemsSource = null;
        commandView = null;
        commandTarget = null;
        var restore = previousCommandFocus;
        previousCommandFocus = null;
        if (restoreFocus && (restore is null || Keyboard.Focus(restore) != restore)) Console.Focus();
    }

    private void CommandQueryChanged(object sender, TextChangedEventArgs e) => FilterCommands();

    private void FilterCommands()
    {
        if (commandView is null) return;
        string[] words = CommandQuery.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        commandView.Filter = item => item is SessionCommand command && words.All(word =>
            command.Label.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            command.Group.Contains(word, StringComparison.OrdinalIgnoreCase));
        NoCommands.Visibility = commandView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        CommandList.SelectedIndex = commandView.IsEmpty ? -1 : 0;
        if (CommandList.SelectedItem is { } selection) CommandList.ScrollIntoView(selection);
    }

    private async void CommandsKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                CloseCommands();
                break;
            case Key.Enter when (CommandQuery.IsKeyboardFocused || CommandList.IsKeyboardFocusWithin) &&
                CommandList.SelectedItem is SessionCommand command:
                e.Handled = true;
                await RunCommand(command);
                break;
            case Key.Up or Key.Down when CommandQuery.IsKeyboardFocused && CommandList.Items.Count > 0:
                e.Handled = true;
                int step = e.Key == Key.Down ? 1 : -1;
                CommandList.SelectedIndex = Math.Clamp(CommandList.SelectedIndex + step, 0, CommandList.Items.Count - 1);
                CommandList.ScrollIntoView(CommandList.SelectedItem);
                break;
        }
    }

    private async void CommandClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(CommandList, source) is ListBoxItem { Content: SessionCommand command })
        {
            e.Handled = true;
            await RunCommand(command);
        }
    }

    private async Task RunCommand(SessionCommand command)
    {
        if (commandTarget is not { } target) return;
        CloseCommands();
        if (!ReferenceEquals(active, target)) return;
        // A connection or transfer can finish while the command panel is open.
        bool available = SessionCommands(target).Any(item => item.Group == command.Group && item.Label == command.Label);
        if (available) await Run(command.Execute, target);
        else target.Report(target.Stamp, "This command is no longer available. Reopen Session commands.");
    }
}
