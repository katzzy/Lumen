using System.Windows;
using Lumen.Core;
using Lumen.Ssh;

namespace Lumen;

public partial class MainWindow
{
    private static bool CanOpenRemoteFiles(Workspace tab) =>
        tab.Profile.Ssh is not null && tab.Session.State == SessionState.Online && !tab.Session.Locked;

    private void UpdateRemoteFilesButton(Workspace tab)
    {
        var next = CanOpenRemoteFiles(tab) ? Visibility.Visible : Visibility.Collapsed;
        if (RemoteFilesButton.Visibility == next) return;
        RemoteFilesButton.Visibility = next;
        RequestTabLayout();
    }

    private async void RemoteFilesClick(object sender, RoutedEventArgs e)
    {
        if (active is { } tab) await Run(() => OpenRemoteFiles(tab), tab);
    }

    private async Task OpenRemoteFiles(Workspace tab)
    {
        if (!CanOpenRemoteFiles(tab) || tab.Profile.Ssh is not { } endpoint)
            throw new InvalidOperationException("Open an unlocked SSH session first.");
        if (tab.Files is { } existing)
        {
            existing.Activate();
            return;
        }

        SshConnection? ssh = null;
        await tab.Session.ControlAsync((connection, _) =>
        {
            ssh = connection as SshConnection;
            return Task.CompletedTask;
        });
        if (closing || !CanOpenRemoteFiles(tab)) return;
        if (tab.Files is { } opened)
        {
            opened.Activate();
            return;
        }
        if (ssh is null || ssh.ClosedToken.IsCancellationRequested)
            throw new InvalidOperationException("The SSH connection closed.");

        var browser = new SftpWindow(this, endpoint, ssh, () => tab.Session.Locked);
        tab.Files = browser;
        browser.Closed += (_, _) => tab.Files = null;
        browser.Show();
    }
}
