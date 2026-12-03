using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow
{
    private async Task RunSftpDiagnostics(string output)
    {
        try
        {
            string[] fixture = await File.ReadAllLinesAsync(Path.Combine(output, "fixture.txt"));
            var endpoint = new SshEndpoint("127.0.0.1", int.Parse(fixture[0]), "lumen-test");
            storePath = Path.Combine(output, "sessions.json");
            if (CanOpenRemoteFiles(active!) || RemoteFilesButton.IsVisible)
                throw new InvalidOperationException("The SFTP entry was visible before an SSH connection.");
            var tab = AddTab(new("SFTP loopback", Reconnect: false, Ssh: endpoint));
            byte[] password = Encoding.UTF8.GetBytes(fixture[1]);
            await ConnectSsh(tab, password);
            await Until(() => tab.Input.Mode == PromptMode.Trust);
            if (tab.Input.HostKey?.Fingerprint != fixture[2])
                throw new InvalidOperationException("The fixture returned an unexpected SSH host key.");
            tab.Input.Insert("yes");
            await SubmitPrompt(tab);
            await Until(() => tab.Session.State == SessionState.Online && RemoteFilesButton.IsVisible);
            if (password.Any(value => value != 0))
                throw new InvalidOperationException("The terminal retained its password after connecting.");

            RemoteFilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => tab.Files is { IsVisible: true } window && window.RemoteList.Items.Count > 0);
            var browser = tab.Files!;
            Select(browser.RemoteList, "example.txt");
            string local = Path.Combine(output, "local");
            Directory.CreateDirectory(local);
            byte[] payload = [0, 2, 255, 128, 10];
            await File.WriteAllBytesAsync(Path.Combine(local, "upload-中文.bin"), payload);
            browser.LocalAddress.Text = local;
            var source = PresentationSource.FromVisual(browser.LocalAddress)!;
            browser.LocalAddress.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter)
            { RoutedEvent = Keyboard.KeyDownEvent });
            await Until(() => browser.UploadButton.IsEnabled || browser.LocalList.Items.Count == 1);

            await RenderWait();
            Capture(DialogSurface(browser), Path.Combine(output, "sftp-files.png"), VisualTreeHelper.GetDpi(browser).PixelsPerInchX);
            Select(browser.LocalList, "upload-中文.bin");
            browser.UploadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => browser.FileStatus.Text == "Uploaded upload-中文.bin");
            Select(browser.RemoteList, "upload-中文.bin");
            browser.UploadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => browser.FileStatus.Text.Contains("already uses this name", StringComparison.Ordinal));
            File.Delete(Path.Combine(local, "upload-中文.bin"));
            browser.DownloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => browser.FileStatus.Text == "Downloaded upload-中文.bin");
            if (!(await File.ReadAllBytesAsync(Path.Combine(local, "upload-中文.bin"))).SequenceEqual(payload))
                throw new InvalidOperationException("The SFTP round trip changed the binary payload.");

            await Respond(browser.NewFolderButton, "New remote folder", accept: true, name: "new directory");
            await Until(() => browser.FileStatus.Text == "Created new directory");
            Select(browser.RemoteList, "new directory");
            await Respond(browser.RenameButton, "Rename remote item", accept: true, name: "renamed");
            await Until(() => browser.FileStatus.Text == "Renamed to renamed");
            Select(browser.RemoteList, "renamed");
            await Respond(browser.DeleteButton, "Delete remote item", accept: false);
            Select(browser.RemoteList, "renamed");
            await Respond(browser.DeleteButton, "Delete remote item", accept: true);
            await Until(() => browser.FileStatus.Text == "Deleted renamed");
            if (browser.RemoteList.Items.OfType<SftpWindow.FileRow>().Any(item => item.Label == "renamed"))
                throw new InvalidOperationException("Deleting the remote directory did not refresh the remote file list.");

            Select(browser.RemoteList, "upload-中文.bin");
            File.WriteAllBytes(Path.Combine(local, "upload-中文.bin"), [42]);
            await Respond(browser.DownloadButton, "Replace local file", accept: false);
            await Until(() => browser.FileStatus.Text == "Download canceled");
            if (!File.ReadAllBytes(Path.Combine(local, "upload-中文.bin")).SequenceEqual(new byte[] { 42 }) ||
                Directory.EnumerateFiles(local, ".lumen-*.part").Any())
                throw new InvalidOperationException("Declining a download overwrite modified the local file or left a partial download.");

            await OpenRemoteFiles(tab);
            if (!ReferenceEquals(tab.Files, browser)) throw new InvalidOperationException("Opening SFTP created a duplicate file window.");
            await tab.Session.StopAsync();
            await Until(() => tab.Files is null && !RemoteFilesButton.IsVisible);

            await File.WriteAllTextAsync(Path.Combine(output, "sftp-result.json"), JsonSerializer.Serialize(new
            { Passed = true, Checks = "SSH-only entry, host key pinning, one login prompt, local and remote lists, Unicode binary upload/download, overwrite refusal, folder creation, remote rename and deletion confirmation, disconnect-bound window" }));
            Application.Current.Shutdown(0);

            async Task Respond(Button button, string title, bool accept, string? name = null)
            {
                var respond = Dispatcher.InvokeAsync(async () =>
                {
                    FormDialog? form = null;
                    await Until(() => (form = browser.OwnedWindows.OfType<FormDialog>()
                        .SingleOrDefault(window => window.IsVisible && window.Title == title)) is not null);
                    if (name is not null)
                        form!.Fields.Children.OfType<StackPanel>().SelectMany(group => group.Children.OfType<TextBox>()).Single().Text = name;
                    var action = accept ? form!.AcceptButton : form!.CancelButton;
                    if (name is not null || accept)
                        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    else
                        form.Close();
                }).Task.Unwrap();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await respond;
            }
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(output, "sftp-error.txt"), ex.ToString());
            Application.Current.Shutdown(1);
        }

        static void Select(ListBox list, string name) =>
            list.SelectedItem = list.Items.OfType<SftpWindow.FileRow>().Single(item => item.Label == name);
    }
}
