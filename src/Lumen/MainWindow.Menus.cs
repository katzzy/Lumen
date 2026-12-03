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
