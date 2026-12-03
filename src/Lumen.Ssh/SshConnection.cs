using System.Security.Cryptography;
using System.Threading.Channels;
using Lumen.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Lumen.Ssh;

public sealed class SshConnection : IConnection, IPtyConnection
{
    private readonly SshClient client;
    private readonly ShellStream shell;
    private readonly Channel<bool> readable = Channel.CreateBounded<bool>(1);
    private readonly CancellationTokenSource lifetime;
    private readonly Task<SftpFiles>? files;
    public CancellationToken ClosedToken { get; }

    private SshConnection(SshClient client, ShellStream shell, CancellationToken token,
        SshEndpoint endpoint, SshHostKey? hostKey, byte[]? sftpPassword)
    {
        this.client = client;
        this.shell = shell;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        ClosedToken = lifetime.Token;
        if (sftpPassword is not null && hostKey is { } key)
            files = Task.Run(() => SftpFiles.ConnectAsync(endpoint, key, sftpPassword, ClosedToken));
        shell.DataReceived += DataReceived;
        shell.Closed += Closed;
        client.ErrorOccurred += Failed;
        if (!shell.CanWrite) readable.Writer.TryComplete();
    }

    public static async ValueTask<IConnection> OpenAsync(SshEndpoint endpoint, byte[] password,
        TerminalSize size, Func<SshHostKey, CancellationToken, Task> verify, CancellationToken token, bool enableSftp = false)
    {
        using var openDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        openDeadline.CancelAfter(TimeSpan.FromSeconds(60));
        var opening = openDeadline.Token;
        SshClient? client = null;
        PasswordAuthenticationMethod? auth = null;
        byte[]? sftpPassword = null;
        try
        {
            endpoint.Validate();
            token.ThrowIfCancellationRequested();
            auth = new PasswordAuthenticationMethod(endpoint.User, password);
            var info = new ConnectionInfo(endpoint.Host, endpoint.Port, endpoint.User, auth) { Timeout = TimeSpan.FromSeconds(60) };
            client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(25) };
            Exception? trustFailure = null;
            SshHostKey? acceptedKey = null;
            void VerifyKey(object? sender, HostKeyEventArgs e)
            {
                e.CanTrust = false;
                try
                {
                    var key = new SshHostKey(e.HostKeyName, "SHA256:" + e.FingerPrintSHA256);
                    if (acceptedKey is null)
                    {
                        verify(key, opening).GetAwaiter().GetResult();
                        acceptedKey = key;
                    }
                    if (key != acceptedKey) throw new IOException("SSH host key changed during key exchange.");
                    e.CanTrust = true;
                }
                catch (Exception ex) { Volatile.Write(ref trustFailure, ex); }
            }
            client.HostKeyReceived += VerifyKey;
            try
            {
                try
                {
                    await client.ConnectAsync(opening).ConfigureAwait(false);
                    if (enableSftp && acceptedKey is not null) sftpPassword = password.ToArray();
                }
                catch (Exception) when (Volatile.Read(ref trustFailure) is not null)
                {
                    opening.ThrowIfCancellationRequested();
                    throw new IOException(trustFailure!.Message, trustFailure);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(password);
                    auth.Dispose();
                }

                opening.ThrowIfCancellationRequested();
                // Channel creation is synchronous. Cancelling the session also releases a pending PTY request.
                using var cancelOpen = opening.Register(static state =>
                {
                    try { ((SshClient)state!).Disconnect(); }
                    catch (Exception) { /* The initiating operation reports cancellation. */ }
                }, client);
                var shell = client.CreateShellStream("xterm-256color", (uint)size.Columns, (uint)size.Rows, 0, 0, 4096);
                if (opening.IsCancellationRequested)
                {
                    shell.Dispose();
                    opening.ThrowIfCancellationRequested();
                }
                var connection = new SshConnection(client, shell, token, endpoint, acceptedKey, sftpPassword);
                sftpPassword = null;
                return connection;
            }
            finally
            {
                // Keep verification for rekeying, but do not retain the original open token or password.
                client.HostKeyReceived -= VerifyKey;
                if (acceptedKey is { } pinned)
                {
                    client.HostKeyReceived += (_, args) =>
                        args.CanTrust = pinned == new SshHostKey(args.HostKeyName, "SHA256:" + args.FingerPrintSHA256);
                }
            }
        }
        catch (Exception ex)
        {
            client?.Dispose();
            auth?.Dispose();
            CryptographicOperations.ZeroMemory(password);
            if (opening.IsCancellationRequested && !token.IsCancellationRequested)
                throw new TimeoutException("SSH connection or host key confirmation timed out.", ex);
            throw;
        }
        finally
        {
            if (sftpPassword is not null) CryptographicOperations.ZeroMemory(sftpPassword);
        }
    }

    public Task<SftpFiles> GetSftpAsync(CancellationToken token)
    {
        ClosedToken.ThrowIfCancellationRequested();
        return (files ?? throw new InvalidOperationException("SFTP is unavailable for this connection.")).WaitAsync(token);
    }

    private void DataReceived(object? sender, ShellDataEventArgs args) => readable.Writer.TryWrite(true);
    private void Closed(object? sender, EventArgs args) => readable.Writer.TryComplete();
    private void Failed(object? sender, ExceptionEventArgs args) => readable.Writer.TryComplete(args.Exception);

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (shell.DataAvailable) return shell.Read(buffer.Span);
            if (!await readable.Reader.WaitToReadAsync(token).ConfigureAwait(false)) return 0;
            readable.Reader.TryRead(out _);
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        await shell.WriteAsync(bytes, token).ConfigureAwait(false);
        await shell.FlushAsync(token).ConfigureAwait(false);
    }

    public ValueTask ResizeAsync(TerminalSize size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        shell.ChangeWindowSize((uint)size.Columns, (uint)size.Rows, 0, 0);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        shell.DataReceived -= DataReceived;
        shell.Closed -= Closed;
        client.ErrorOccurred -= Failed;
        readable.Writer.TryComplete();
        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { client.Dispose(); }
            finally { shell.Dispose(); }
        }
        finally
        {
            try
            {
                if (files is not null)
                {
                    SftpFiles? remote = null;
                    try { remote = await files.ConfigureAwait(false); }
                    catch { /* The files window reports SFTP connection failures. */ }
                    remote?.Dispose();
                }
            }
            finally { lifetime.Dispose(); }
        }
    }
}
