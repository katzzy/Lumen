using System.Security.Cryptography;
using Lumen.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Lumen.Ssh;

public enum RemoteFileKind { Directory, File, Link, Other }

public sealed record RemoteFile(string Name, string Path, RemoteFileKind Kind, long Size, DateTime Modified);

public sealed class SftpFiles : IDisposable
{
    private readonly SftpClient client;

    private SftpFiles(SftpClient client) => this.client = client;

    public string WorkingDirectory => client.WorkingDirectory;

    internal static async Task<SftpFiles> ConnectAsync(SshEndpoint endpoint, SshHostKey trustedKey,
        byte[] password, CancellationToken lifetime)
    {
        SftpClient? client = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            using var auth = new PasswordAuthenticationMethod(endpoint.User, password);
            var info = new ConnectionInfo(endpoint.Host, endpoint.Port, endpoint.User, auth) { Timeout = TimeSpan.FromSeconds(20) };
            client = new SftpClient(info)
            {
                OperationTimeout = TimeSpan.FromSeconds(20),
                KeepAliveInterval = TimeSpan.FromSeconds(25)
            };
            bool keyMismatch = false;
            client.HostKeyReceived += (_, args) =>
            {
                args.CanTrust = trustedKey == new SshHostKey(args.HostKeyName, "SHA256:" + args.FingerPrintSHA256);
                if (!args.CanTrust) Volatile.Write(ref keyMismatch, true);
            };
            try
            {
                await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (Volatile.Read(ref keyMismatch))
            {
                throw new IOException("SFTP returned a different host key from the SSH terminal.", ex);
            }
            catch (OperationCanceledException ex) when (!lifetime.IsCancellationRequested)
            {
                throw new TimeoutException("The SFTP connection timed out.", ex);
            }
            return new SftpFiles(client);
        }
        catch
        {
            client?.Dispose();
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    public async Task<(string Path, RemoteFile[] Entries)> BrowseAsync(string path, CancellationToken token)
    {
        await client.ChangeDirectoryAsync(path, token).ConfigureAwait(false);
        string directory = client.WorkingDirectory;
        var entries = new List<RemoteFile>();
        await foreach (var file in client.ListDirectoryAsync(directory, token).ConfigureAwait(false))
        {
            if (!IsChildName(file.Name)) continue;
            var kind = file.IsSymbolicLink ? RemoteFileKind.Link : file.IsDirectory ? RemoteFileKind.Directory :
                file.IsRegularFile ? RemoteFileKind.File : RemoteFileKind.Other;
            entries.Add(new(file.Name, ChildPath(directory, file.Name), kind, file.Length, file.LastWriteTime));
        }
        return (directory, entries.OrderBy(file => file.Kind != RemoteFileKind.Directory)
            .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ThenBy(file => file.Name, StringComparer.Ordinal).ToArray());
    }

    public static string ParentPath(string path)
    {
        path = path.TrimEnd('/');
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    public static string ChildPath(string parent, string name)
    {
        if (!IsChildName(name)) throw new ArgumentException("Enter a single file or folder name.");
        return parent.TrimEnd('/') + "/" + name;
    }

    private static bool IsChildName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && !name.Contains('/') && !name.Contains('\0');

    public Task CreateDirectoryAsync(string path, CancellationToken token) => client.CreateDirectoryAsync(path, token);

    public async Task RenameAsync(string from, string to, CancellationToken token)
    {
        if (from == to) return;
        if (await client.ExistsAsync(to, token).ConfigureAwait(false))
            throw new IOException("An item with that name already exists on the remote host.");
        await client.RenameFileAsync(from, to, token).ConfigureAwait(false);
    }

    public Task DeleteAsync(RemoteFile file, CancellationToken token) => file.Kind == RemoteFileKind.Directory
        ? client.DeleteDirectoryAsync(file.Path, token) : client.DeleteFileAsync(file.Path, token);

    public Task DownloadAsync(string path, Stream output, IProgress<DownloadFileProgressReport> progress, CancellationToken token) =>
        client.DownloadFileAsync(path, output, progress, token);

    public async Task UploadAsync(Stream input, string destination, IProgress<UploadFileProgressReport> progress, CancellationToken token)
    {
        if (await client.ExistsAsync(destination, token).ConfigureAwait(false))
            throw new IOException("A remote item already uses this name. Rename it or choose another destination folder.");
        string temporary = ChildPath(ParentPath(destination), $".lumen-{Guid.NewGuid():N}.part");
        bool committed = false;
        try
        {
            await client.UploadFileAsync(input, temporary, canOverride: false, progress, token).ConfigureAwait(false);
            await RenameAsync(temporary, destination, token).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await client.DeleteFileAsync(temporary, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is SshException or IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    public void Dispose() => client.Dispose();
}
