using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Lumen.Core;
using Lumen.Serial;

namespace Lumen;

public partial class MainWindow
{
    private string[] devices = [];
    private int portGeneration;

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
        CloseCommands(restoreFocus: false);
        if (active is { } old)
        {
            if (old.Input.Mode == PromptMode.Password) old.Input.Reset(PromptMode.Password);
            old.Offset = Console.Following ? null : Console.Offset;
        }
        active = next;
        RequestTabLayout();
        BindTerminal(next);
        SearchPanel.Visibility = Visibility.Collapsed;
        UpdateSearchInput(next);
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

    private async void DemoClick(object sender, RoutedEventArgs e) => await Run(OpenDemo);

    private async Task OpenDemo()
    {
        var tab = AddTab(new("Memory demo", Reconnect: false), demo: true);
        await Connect(tab);
    }

    private async void NewClick(object sender, RoutedEventArgs e) => await Run(NewSession);

    private async void CloseTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TabItem { Tag: Workspace tab } item })
            await Run(() => CloseTab(item), tab);
    }

    private async Task CloseTab(TabItem item)
    {
        if (item.Tag is not Workspace { IsStart: false } tab) return;
        tab.CancelOperations();
        await tab.Session.StopAsync();
        if (!Tabs.Items.Contains(item)) return;

        if (ReferenceEquals(Tabs.SelectedItem, item))
        {
            var sessions = VisibleSessionTabs().ToArray();
            int current = Array.IndexOf(sessions, item);
            if (current + 1 < sessions.Length) Tabs.SelectedItem = sessions[current + 1];
            else if (current > 0) Tabs.SelectedItem = sessions[current - 1];
            else ShowStart();
        }

        Tabs.Items.Remove(item);
        RequestTabLayout();
    }

    private async Task EditSessionSettings(Workspace tab)
    {
        if (tab.Session.State != SessionState.Offline)
            throw new InvalidOperationException("Disconnect to edit the profile. The session menu has live baud and line controls.");
        var profile = FormDialog.EditProfile(this, tab.Profile, devices);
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
        UpdateSearchInput(tab);
        Console.Focus();
        Refresh(force: true);
    }
}
