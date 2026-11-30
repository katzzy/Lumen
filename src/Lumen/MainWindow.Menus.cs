using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow
{
    private ContextMenu? openMenu;

    private sealed record MenuCommand(string Label, Func<Task> Execute);

    private static MenuCommand Command(string label, Action execute) => new(label, () =>
    {
        execute();
        return Task.CompletedTask;
    });

    private ContextMenu BuildMenu(IEnumerable<MenuCommand?> commands, Workspace? target = null)
    {
        var menu = new ContextMenu();
        foreach (var command in commands)
        {
            if (command is null)
            {
                menu.Items.Add(new Separator());
                continue;
            }

            var item = new MenuItem { Header = command.Label };
            item.Click += async (_, _) => await Run(command.Execute, target);
            menu.Items.Add(item);
        }
        return menu;
    }

    private void OpenMenu(FrameworkElement button, ContextMenu menu, PlacementMode placement = PlacementMode.Bottom)
    {
        if (openMenu is { IsOpen: true } previous && !ReferenceEquals(previous, menu)) previous.IsOpen = false;
        openMenu = menu;
        menu.Closed -= MenuClosed;
        menu.Closed += MenuClosed;
        menu.PlacementTarget = button;
        menu.Placement = placement;
        menu.IsOpen = true;
    }

    private void MenuClosed(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        menu.Closed -= MenuClosed;
        if (ReferenceEquals(openMenu, menu)) openMenu = null;
    }

    private void ToolsClick(object sender, RoutedEventArgs e)
    {
        if (active is { } tab) OpenMenu(ToolsButton, SessionToolsMenu(tab));
    }

    private ContextMenu SessionToolsMenu(Workspace tab)
    {
        if (tab.IsStart)
            return BuildMenu([
                Command("Open SSH in terminal", BeginSshShell),
                new("Session settings…", () => EditSessionSettings(tab)),
                new("Refresh COM ports", RefreshPorts)
            ], tab);

        bool offline = tab.Session.State == SessionState.Offline;
        bool online = tab.Session.State == SessionState.Online;
        bool canSend = online && !tab.Session.Locked;
        bool serial = tab.Profile.Ssh is null && !tab.Demo;
        var choices = new List<MenuCommand?>
        {
            Command("Saved sessions…", () => OpenMenu(ToolsButton, SavedSessionsMenu(tab))),
            new(offline ? "Connect" : "Disconnect", () => ConnectFromMenu(tab))
        };
        if (offline) choices.Add(new("Session settings…", () => EditSessionSettings(tab)));
        choices.AddRange([
            Command("Find in terminal", OpenFind),
            Command(tab.Hex ? "Show terminal text" : "Show hex view", () => ToggleHex(tab)),
            Command(tab.Session.Locked ? "Unlock session" : "Lock session", () => ToggleLock(tab)),
            null,
            Command("Open SSH in terminal", BeginSshShell),
            new("Open memory demo", OpenDemo)
        ]);
        if (canSend) choices.Add(Command("Send hex bytes in terminal", BeginHex));
        if (serial)
        {
            choices.Add(null);
            choices.Add(new("Refresh COM ports", RefreshPorts));
            if (online) choices.AddRange([
                new("Change live baud rate…", () => ChangeBaud(tab)),
                new("DTR / RTS / DSR…", () => Lines(tab)),
                new("Send 250 ms Break", () => SerialAction(tab, (port, token) => port.BreakAsync(TimeSpan.FromMilliseconds(250), token)))
            ]);
        }
        else if (offline && tab.Profile.Ssh is not null)
        {
            choices.Add(null);
            choices.Add(new("Forget saved SSH host key…", () => ForgetSshHost(tab)));
        }
        choices.Add(null);
        foreach (var quick in canSend ? tab.Profile.Commands ?? [] : [])
        {
            string name = quick.Name.Replace("_", "__");
            choices.Add(new(name, async () =>
            {
                var stamp = tab.Stamp;
                await tab.Session.SendAsync(tab.Session.Encoding.GetBytes(quick.Text + TerminalInput.Ending(tab.Profile.Newline)));
                tab.Report(stamp, "Sent " + quick.Name + ".");
                Console.Focus();
            }));
        }
        choices.AddRange([
            new("Edit quick commands…", () => EditCommands(tab)),
            new("Edit highlight rules…", () => EditHighlights(tab))
        ]);
        if (canSend && tab.Script is null && tab.Transfer is null)
            choices.Add(new("Run script / Expect…", () => RunScript(tab)));
        if (tab.Script is not null)
            choices.Add(Command("Cancel script", () => tab.Script?.Cancel()));
        if (online) choices.AddRange([
            null,
            new("Start text log…", () => StartLog(tab, false)),
            new("Start raw log…", () => StartLog(tab, true)),
            new("Stop logging", () => StopLog(tab))
        ]);
        if (serial && canSend && tab.Transfer is null && tab.Script is null)
            choices.AddRange([
                null,
                new("Send file…", () => TransferFile(tab, true)),
                new("Receive file…", () => TransferFile(tab, false))
            ]);
        return BuildMenu(choices, tab);
    }

    private void ProfilesClick(object sender, RoutedEventArgs e)
    {
        if (active is { } tab && sender is FrameworkElement anchor) OpenMenu(anchor, SavedSessionsMenu(tab));
    }

    private ContextMenu SavedSessionsMenu(Workspace tab)
    {
        var choices = new List<MenuCommand?>();
        foreach (var profile in saved)
        {
            string type = profile.Ssh is null ? "COM" : "SSH";
            choices.Add(new(type + "   " + profile.Name.Replace("_", "__"), () => OpenSavedProfile(profile)));
        }
        if (choices.Count > 0) choices.Add(null);
        choices.Add(new("Reload saved sessions", async () =>
        {
            await LoadSaved();
            tab.Report(tab.Stamp, "Saved sessions reloaded.");
        }));
        if (!tab.Demo) choices.Add(new("Save current session", () => SaveProfile(tab)));
        choices.AddRange([
            new("Import profiles…", () => ImportProfiles(tab)),
            new("Export saved profiles…", () => ExportProfiles(tab)),
            new("Delete saved profile…", () => DeleteProfile(tab))
        ]);
        return BuildMenu(choices, tab);
    }

    private ContextMenu TabActionsMenu(TabItem item, Workspace tab)
    {
        Task SelectAndRun(Func<Task> action)
        {
            Tabs.SelectedItem = item;
            return action();
        }

        var commands = new List<MenuCommand?>
        {
            new(tab.Session.State == SessionState.Offline ? "Connect" : "Disconnect", () => SelectAndRun(() => ConnectFromMenu(tab))),
            new("Session settings…", () => SelectAndRun(() => EditSessionSettings(tab)))
        };
        if (!tab.Demo)
            commands.Add(new("Save session", () => SelectAndRun(() => SaveProfile(tab))));
        commands.Add(null);
        commands.Add(new("Close tab", () => CloseTab(item)));
        return BuildMenu(commands, tab);
    }
}
