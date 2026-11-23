using System.IO;
using System.IO.Pipes;
using Lumen.Terminal;

namespace Lumen.Serial;

/// <summary>
/// Terminal transport for a Windows named pipe, used by com0com and other
/// virtual serial-port bridges.
/// </summary>
public sealed class NamedPipeTransport : ITerminalTransport
{
    internal const string LocalPipePrefix = @"\\.\pipe\";
    internal const string UncPipePrefix = @"\\?\pipe\";
    internal const string SchemePrefix = "pipe:";

    private const int ConnectTimeoutMs = 5000;
    private const int DisposeWaitMs = 500;

    private readonly string _pipeName;
    private readonly object _gate = new();
    private readonly object _writeLock = new();
    private readonly SemaphoreSlim _openLock = new(1, 1);
    private NamedPipeClientStream? _stream;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private volatile bool _isOpen;
    private volatile bool _disposed;
    private bool _disconnectRaised;
    private int _readThreadId;
    private long _bytesReceived;
    private long _bytesSent;

    public NamedPipeTransport(string pipeName)
    {
        _pipeName = NormalizePipeName(pipeName);
    }

    public bool IsOpen => _isOpen;
    public bool IsReconnecting => false;
    public string DisplayName => $"管道 · {_pipeName}";
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public string PipeName => _pipeName;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;
    public event Action<string>? Disconnected;
#pragma warning disable CS0067 // named pipes do not auto reconnect
    public event Action? Reconnected;
#pragma warning restore CS0067

    public static string NormalizePipeName(string? name)
    {
        var value = (name ?? "").Trim();
        if (value.StartsWith(LocalPipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[LocalPipePrefix.Length..];
        }
        else if (value.StartsWith(UncPipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[UncPipePrefix.Length..];
        }
        else if (value.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[SchemePrefix.Length..];
        }
        return value.Trim('\\');
    }

    public async Task OpenAsync()
    {
        ThrowIfDisposed();
        // Concurrent opens used to overwrite each other's stream and read loop.
        await _openLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_isOpen) return;
            if (string.IsNullOrWhiteSpace(_pipeName))
                throw new IOException("命名管道名称不能为空。");

            ReleaseConnection();

            var stream = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await Task.Run(() => stream.Connect(ConnectTimeoutMs)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                stream.Dispose();
                throw new IOException($"连接命名管道 {_pipeName} 超时，请确认服务端已启动。");
            }
            catch
            {
                stream.Dispose();
                throw;
            }

            var cts = new CancellationTokenSource();
            lock (_gate)
            {
                if (_disposed)
                {
                    cts.Dispose();
                    stream.Dispose();
                    throw new ObjectDisposedException(nameof(NamedPipeTransport));
                }

                _stream = stream;
                _readCts = cts;
                _disconnectRaised = false;
                _isOpen = true;
            }

            _readTask = Task.Run(() => ReadLoopAsync(stream, cts));
        }
        finally
        {
            _openLock.Release();
        }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream stream, CancellationTokenSource cts)
    {
        _readThreadId = Environment.CurrentManagedThreadId;
        var token = cts.Token;
        var buffer = new byte[8192];
        try
        {
            while (!token.IsCancellationRequested)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (read == 0)
                {
                    RaiseDisconnected("命名管道已关闭");
                    return;
                }

                Interlocked.Add(ref _bytesReceived, read);
                try
                {
                    DataReceived?.Invoke(new ReadOnlyMemory<byte>(buffer, 0, read));
                }
                catch
                {
                    // listener failures must not kill the read loop
                }
            }
        }
        catch (OperationCanceledException)
        {
            // dispose or reconnect
        }
        catch (Exception ex)
        {
            if (!_disposed) RaiseDisconnected(ex.Message);
        }
        finally
        {
            // Forget this connection's objects so a later Open starts clean instead
            // of overwriting state that still points at a dead stream.
            lock (_gate)
            {
                _isOpen = false;
                if (ReferenceEquals(_stream, stream)) _stream = null;
                if (ReferenceEquals(_readCts, cts)) _readCts = null;
            }

            try
            {
                stream.Dispose();
            }
            catch
            {
                // ignore
            }
            cts.Dispose();
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NamedPipeTransport));
        if (data.Length == 0) return;

        var stream = _stream;
        if (!_isOpen || stream is null)
        {
            throw new IOException("命名管道未连接，无法发送数据。");
        }

        lock (_writeLock)
        {
            try
            {
                stream.Write(data);
                Interlocked.Add(ref _bytesSent, data.Length);
            }
            catch (Exception ex)
            {
                RaiseDisconnected(ex.Message);
                throw new IOException(ex.Message, ex);
            }
        }
    }

    public Task SendBreakAsync(int durationMs) => Task.CompletedTask;

    public void SetDtr(bool enabled)
    {
    }

    public void SetRts(bool enabled)
    {
    }

    private void RaiseDisconnected(string message)
    {
        // The read loop and Write can both notice the same failure; report it once.
        lock (_gate)
        {
            if (_disposed || _disconnectRaised) return;
            _disconnectRaised = true;
            _isOpen = false;
        }

        try
        {
            Disconnected?.Invoke(message);
        }
        catch (Exception ex)
        {
            App.LogError("pipe disconnect handler", ex);
        }
    }

    private void ReleaseConnection()
    {
        NamedPipeClientStream? stream;
        lock (_gate)
        {
            stream = _stream;
            _stream = null;
        }

        try
        {
            stream?.Dispose();
        }
        catch
        {
            // ignore
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NamedPipeTransport));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isOpen = false;

        NamedPipeClientStream? stream;
        CancellationTokenSource? cts;
        Task? readTask;
        lock (_gate)
        {
            stream = _stream;
            _stream = null;
            cts = _readCts;
            _readCts = null;
            readTask = _readTask;
            _readTask = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // ignore
        }

        try
        {
            stream?.Dispose();
        }
        catch
        {
            // ignore
        }

        // Waiting from the read thread itself would deadlock on its own exit.
        if (readTask is not null && Environment.CurrentManagedThreadId != _readThreadId)
        {
            try
            {
                readTask.Wait(DisposeWaitMs);
            }
            catch
            {
                // ignore
            }
        }

        cts?.Dispose();
    }
}

public static class NamedPipeEnumerator
{
    public static List<string> GetPipeNames()
    {
        try
        {
            return Directory.GetFiles(NamedPipeTransport.LocalPipePrefix)
                .Select(path => path.Length > NamedPipeTransport.LocalPipePrefix.Length
                    ? path[NamedPipeTransport.LocalPipePrefix.Length..]
                    : "")
                .Where(name => name.Length > 0 && !name.Contains('\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            App.LogError("pipe enumeration", ex);
            return new List<string>();
        }
    }
}
