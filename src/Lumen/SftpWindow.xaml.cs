using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Lumen.Core;
using Lumen.Ssh;
using Microsoft.Win32;

namespace Lumen;

internal partial class SftpWindow : Window
{
    internal sealed record FileRow(string Label, string Path, RemoteFileKind Kind, long Size, Geometry Icon, RemoteFile? Remote = null)
    {
        public string Detail => Kind switch
        {
            RemoteFileKind.Directory => "Folder",
            RemoteFileKind.Link => "Link",
            RemoteFileKind.File => SizeText(Size),
            _ => "Other"
        };
    }

    private sealed class TransferProgress<T>(Func<T, ulong> bytes) : IProgress<T>
    {
        private long transferred;
        public long Transferred => Interlocked.Read(ref transferred);
        public void Report(T value) => Interlocked.Exchange(ref transferred, (long)Math.Min(bytes(value), (ulong)long.MaxValue));
    }

    private readonly SshConnection connection;
    private readonly Func<bool> locked;
    private readonly CancellationTokenRegistration disconnected;
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private CancellationTokenSource? operation;
    private SftpFiles? remoteFiles;
    private string? localPath;
    private string? remotePath;
    private bool closed;
    private bool closeRequested;

    public SftpWindow(Window owner, SshEndpoint endpoint, SshConnection connection, Func<bool> locked)
    {
        this.connection = connection;
        this.locked = locked;
        InitializeComponent();
        Title = $"Files · {endpoint.Display}";
        Owner = owner;
        MaxWidth = Math.Min(1200, SystemParameters.WorkArea.Width);
        MaxHeight = Math.Min(900, SystemParameters.WorkArea.Height);
        disconnected = connection.ClosedToken.Register(() =>
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(() => { if (!closed) Close(); });
        });
        Loaded += LoadBrowser;
        UpdateActions();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (operation is not null)
        {
            closeRequested = true;
            e.Cancel = true;
            operation.Cancel();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        disconnected.Dispose();
        progressTimer.Stop();
        base.OnClosed(e);
    }

    private async void LoadBrowser(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadBrowser;
        await RunOperation("Opening file browser…", async token =>
        {
            await BrowseLocal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), token);
            await BrowseRemote(null, token);
        });
    }

    private async Task RunOperation(string message, Func<CancellationToken, Task> action, long? size = null)
    {
        if (operation is not null || closed) return;
        if (locked())
        {
            SetStatus("Unlock the SSH session to use its files.", error: true);
            return;
        }
        using var source = CancellationTokenSource.CreateLinkedTokenSource(connection.ClosedToken);
        operation = source;
        Browser.IsEnabled = false;
        CancelOperation.Visibility = Visibility.Visible;
        FileProgress.Visibility = Visibility.Visible;
        FileProgress.Maximum = Math.Max(size ?? 1, 1);
        FileProgress.Value = 0;
        FileProgress.IsIndeterminate = size is null;
        SetStatus(message);
        try
        {
            source.Token.ThrowIfCancellationRequested();
            await action(source.Token);
            if (FileStatus.Text == message) SetStatus("Ready");
        }
        catch (Exception) when (source.IsCancellationRequested) { SetStatus("Canceled"); }
        catch (Exception ex) { SetStatus(ex.Message, error: true); }
        finally
        {
            operation = null;
            Browser.IsEnabled = true;
            CancelOperation.Visibility = Visibility.Collapsed;
            FileProgress.Visibility = Visibility.Collapsed;
            UpdateActions();
            if (closeRequested && !closed) Close();
        }
    }

    private void SetStatus(string message, bool error = false)
    {
        FileStatus.Text = message;
        FileStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
    }

    private async Task BrowseLocal(string path, CancellationToken token)
    {
        string directory = Path.GetFullPath(path, localPath ?? Environment.CurrentDirectory);
        var entries = await Task.Run(() =>
        {
            var items = new List<(string Name, string Path, RemoteFileKind Kind, long Size)>();
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                items.Add((item.Name, item.FullName, item is DirectoryInfo ? RemoteFileKind.Directory : RemoteFileKind.File,
                    item is FileInfo file ? file.Length : 0));
            }
            return items.OrderBy(item => item.Kind != RemoteFileKind.Directory)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }, token);
        token.ThrowIfCancellationRequested();
        LocalList.ItemsSource = entries.Select(item => new FileRow(item.Name, item.Path, item.Kind, item.Size, FileIcon(item.Kind))).ToArray();
        LocalAddress.Text = localPath = directory;
    }

    private async Task BrowseRemote(string? path, CancellationToken token)
    {
        remoteFiles ??= await connection.GetSftpAsync(token);
        string directory = remotePath ?? remoteFiles.WorkingDirectory;
        string target = path is null ? directory : path.StartsWith('/') ? path : directory.TrimEnd('/') + "/" + path;
        var result = await remoteFiles.BrowseAsync(target, token);
        token.ThrowIfCancellationRequested();
        RemoteList.ItemsSource = result.Entries.Select(file => new FileRow(file.Name, file.Path, file.Kind, file.Size, FileIcon(file.Kind), file)).ToArray();
        RemoteAddress.Text = remotePath = result.Path;
    }

    private Geometry FileIcon(RemoteFileKind kind) => (Geometry)FindResource(kind == RemoteFileKind.Directory ? "FolderIcon" : "FileIcon");

    private static string SizeText(long size) => size switch
    {
        >= 1L << 30 => $"{size / (double)(1L << 30):0.#} GiB",
        >= 1L << 20 => $"{size / (double)(1L << 20):0.#} MiB",
        >= 1L << 10 => $"{size / 1024.0:0.#} KiB",
        _ => $"{size} B"
    };

    private void FilesSelected(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (UploadButton is null) return;
        UploadButton.IsEnabled = remotePath is not null && LocalList.SelectedItem is FileRow { Kind: RemoteFileKind.File };
        DownloadButton.IsEnabled = localPath is not null && RemoteList.SelectedItem is FileRow { Kind: RemoteFileKind.File };
        NewFolderButton.IsEnabled = remotePath is not null;
        RenameButton.IsEnabled = DeleteButton.IsEnabled = RemoteList.SelectedItem is FileRow;
    }

    private async void AddressKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (ReferenceEquals(sender, LocalAddress))
            await RunOperation("Reading local folder…", token => BrowseLocal(LocalAddress.Text, token));
        else
            await RunOperation("Reading remote folder…", token => BrowseRemote(RemoteAddress.Text, token));
    }

    private async void ChooseLocalClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { InitialDirectory = localPath ?? "" };
        if (picker.ShowDialog(this) == true)
            await RunOperation("Reading local folder…", token => BrowseLocal(picker.FolderName, token));
    }

    private async void LocalUpClick(object sender, RoutedEventArgs e)
    {
        if (localPath is { } path && Directory.GetParent(path) is { } parent)
            await RunOperation("Reading local folder…", token => BrowseLocal(parent.FullName, token));
    }

    private async void RemoteUpClick(object sender, RoutedEventArgs e)
    {
        if (remotePath is { } path)
            await RunOperation("Reading remote folder…", token => BrowseRemote(SftpFiles.ParentPath(path), token));
    }

    private async void RemoteRefreshClick(object sender, RoutedEventArgs e) =>
        await RunOperation("Reading remote folder…", token => BrowseRemote(null, token));

    private async void FileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox list && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(list, source) is ListBoxItem { Content: FileRow row })
            await OpenFolder(list, row);
    }

    private async void FileKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not ListBox { SelectedItem: FileRow row } list) return;
        e.Handled = true;
        await OpenFolder(list, row);
    }

    private Task OpenFolder(ListBox list, FileRow row) => row.Kind != RemoteFileKind.Directory ? Task.CompletedTask :
        ReferenceEquals(list, LocalList)
            ? RunOperation("Reading local folder…", token => BrowseLocal(row.Path, token))
            : RunOperation("Reading remote folder…", token => BrowseRemote(row.Path, token));

    private void CancelClick(object sender, RoutedEventArgs e) => operation?.Cancel();

    private async void UploadClick(object sender, RoutedEventArgs e)
    {
        if (LocalList.SelectedItem is not FileRow { Kind: RemoteFileKind.File } file || remotePath is not { } directory ||
            remoteFiles is not { } remote) return;
        await RunOperation($"Uploading {file.Label}…", async token =>
        {
            await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            var progress = new TransferProgress<Renci.SshNet.UploadFileProgressReport>(value => value.TotalBytesUploaded);
            await TrackTransfer(() => remote.UploadAsync(input, SftpFiles.ChildPath(directory, file.Label), progress, token),
                () => progress.Transferred, "Uploaded");
            await BrowseRemote(directory, token);
            SetStatus($"Uploaded {file.Label}");
        }, file.Size);
    }

    private async void DownloadClick(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItem is not FileRow { Kind: RemoteFileKind.File } file || localPath is not { } directory ||
            remoteFiles is not { } remote) return;
        await RunOperation($"Downloading {file.Label}…", async token =>
        {
            if (file.Label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || file.Label.EndsWith('.') || file.Label.EndsWith(' '))
                throw new IOException("This filename is not valid on Windows. Rename it on the remote host first.");
            string target = Path.Combine(directory, file.Label);
            string temp = Path.Combine(directory, $".lumen-{Guid.NewGuid():N}.part");
            bool created = false;
            try
            {
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    created = true;
                    var progress = new TransferProgress<Renci.SshNet.DownloadFileProgressReport>(value => value.TotalBytesDownloaded);
                    await TrackTransfer(() => remote.DownloadAsync(file.Path, output, progress, token), () => progress.Transferred, "Downloaded");
                }
                token.ThrowIfCancellationRequested();
                bool exists = File.Exists(target);
                if (exists && FormDialog.Confirm(this, "Replace local file", $"Replace the existing local file?\n\n{target}", "Replace") != Confirmation.Accept)
                {
                    SetStatus("Download canceled");
                    return;
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, target, overwrite: exists);
                created = false;
            }
            finally { if (created) File.Delete(temp); }
            await BrowseLocal(directory, token);
            SetStatus($"Downloaded {file.Label}");
        }, file.Size);
    }

    private async Task TrackTransfer(Func<Task> transfer, Func<long> bytes, string label)
    {
        void Update(object? sender, EventArgs e)
        {
            long transferred = bytes();
            FileProgress.Value = Math.Min(transferred, FileProgress.Maximum);
            SetStatus($"{label} {SizeText(transferred)}");
        }
        progressTimer.Tick += Update;
        progressTimer.Start();
        try { await transfer(); }
        finally { progressTimer.Stop(); progressTimer.Tick -= Update; }
    }

    private string? PromptName(string title, string initial = "")
    {
        var dialog = new FormDialog(this, title, 400);
        var entry = dialog.Text("_Name", initial);
        dialog.Validate = () => _ = SftpFiles.ChildPath("/", entry.Text);
        dialog.Loaded += (_, _) => { entry.Focus(); entry.SelectAll(); };
        return dialog.ShowDialog() == true ? entry.Text : null;
    }

    private async void NewFolderClick(object sender, RoutedEventArgs e)
    {
        if (remoteFiles is not { } remote || remotePath is not { } directory || PromptName("New remote folder") is not { } name) return;
        await RunOperation("Creating remote folder…", async token =>
        {
            await remote.CreateDirectoryAsync(SftpFiles.ChildPath(directory, name), token);
            await BrowseRemote(directory, token);
            SetStatus($"Created {name}");
        });
    }

    private async void RenameClick(object sender, RoutedEventArgs e)
    {
        if (remoteFiles is not { } remote || remotePath is not { } directory ||
            RemoteList.SelectedItem is not FileRow file || PromptName("Rename remote item", file.Label) is not { } name) return;
        await RunOperation("Renaming remote item…", async token =>
        {
            await remote.RenameAsync(file.Path, SftpFiles.ChildPath(directory, name), token);
            await BrowseRemote(directory, token);
            SetStatus($"Renamed to {name}");
        });
    }

    private async void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (remoteFiles is not { } remote || RemoteList.SelectedItem is not FileRow { Remote: { } file }) return;
        string message = file.Kind == RemoteFileKind.Directory ? "Delete this empty remote folder?" : "Delete this remote item?";
        if (FormDialog.Confirm(this, "Delete remote item", $"{message}\n\n{file.Path}", "Delete") != Confirmation.Accept) return;
        await RunOperation("Deleting remote item…", async token =>
        {
            await remote.DeleteAsync(file, token);
            await BrowseRemote(null, token);
            SetStatus($"Deleted {file.Name}");
        });
    }
}
