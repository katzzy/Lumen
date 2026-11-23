using Lumen.Models;
using Lumen.Terminal;

namespace Lumen.Serial;

public sealed class SerialConnection : ITerminalTransport
{
    private readonly SerialConfig _config;
    private volatile bool _autoReconnect;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _openLock = new(1, 1);
    private Win32SerialPort? _port;
    private volatile bool _disposed;
    private volatile bool _isOpen;
    private volatile bool _reconnecting;
    private TaskCompletionSource<bool> _retryWake = NewWakeSource();
    private int _retryVersion;
    private long _bytesReceived;
    private long _bytesSent;

    private static TaskCompletionSource<bool> NewWakeSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SerialConnection(SerialConfig config, bool autoReconnect = false)
    {
        _config = config.Clone();
        _autoReconnect = autoReconnect;
    }

    public bool IsOpen => _isOpen;
    public bool IsReconnecting => _reconnecting;
    public string DisplayName => _config.Summary;
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public SerialConfig Config => _config;
    public bool Dtr => _port?.Dtr ?? _config.Dtr;
    public bool Rts => _port?.Rts ?? _config.Rts;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;
    public event Action<string>? Disconnected;
    public event Action? Reconnected;

    public async Task OpenAsync()
    {
        ThrowIfDisposed();

        // Two concurrent opens used to race on the same COM handle.
        await _openLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (IsOpen) return;

            var port = CreatePort();
            try
            {
                await Task.Run(() => port.Open(_config)).ConfigureAwait(false);
            }
            catch
            {
                ReleasePort(port);
                if (_autoReconnect) StartReconnectLoop();
                throw;
            }

            bool accepted;
            Win32SerialPort? replaced;
            lock (_gate)
            {
                accepted = !_disposed;
                replaced = _port;
                if (accepted)
                {
                    // A manual open supersedes any reconnect generation in flight.
                    _retryVersion++;
                    _reconnecting = false;
                    _port = port;
                    _isOpen = port.IsOpen;
                }
            }

            if (!accepted)
            {
                ReleasePort(port);
                return;
            }

            // A port left behind by a fault is released here instead of leaking a
            // handle that keeps the COM port busy (CreateFile then fails with 5).
            if (replaced is not null && !ReferenceEquals(replaced, port)) ReleasePort(replaced);
        }
        finally
        {
            _openLock.Release();
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SerialConnection));
        var port = CurrentPort();
        // Reporting the disconnect instead of dropping the bytes keeps callers
        // (file transfer, paste) from believing the data reached the device.
        if (port is null) throw new SerialException("串口未连接，无法发送数据。");

        try
        {
            port.Write(data);
            Interlocked.Add(ref _bytesSent, data.Length);
        }
        catch (Exception ex)
        {
            HandlePortFailure(port, ex.Message);
            throw;
        }
    }

    public async Task SendBreakAsync(int durationMs)
    {
        var port = CurrentPort();
        if (port is null) return;

        try
        {
            await port.SendBreakAsync(durationMs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HandlePortFailure(port, ex.Message);
        }
    }

    public void SetDtr(bool enabled)
    {
        _config.Dtr = enabled;
        CurrentPort()?.SetDtr(enabled);
    }

    public void SetRts(bool enabled)
    {
        _config.Rts = enabled;
        CurrentPort()?.SetRts(enabled);
    }

    /// <summary>Changes the baud rate on the live port without reconnecting.</summary>
    public bool SetBaudRate(int baudRate)
    {
        var port = CurrentPort();
        if (port is null || !port.SetBaudRate(baudRate)) return false;
        _config.BaudRate = baudRate;
        return true;
    }

    public bool TryGetPins(out SerialPins pins)
    {
        var port = CurrentPort();
        if (port is null)
        {
            pins = default;
            return false;
        }
        return port.TryGetPins(out pins);
    }

    /// <summary>Enables or disables automatic reconnect for a live connection.</summary>
    public void SetAutoReconnect(bool enabled)
    {
        _autoReconnect = enabled;
        if (enabled)
        {
            if (!_disposed && !_isOpen) StartReconnectLoop();
            return;
        }

        lock (_gate)
        {
            _retryVersion++;
            _reconnecting = false;
        }
    }

    /// <summary>
    /// Called when Windows reports a device change. Short-circuits the reconnect
    /// backoff so a re-plugged USB adapter is picked up immediately.
    /// </summary>
    public void NotifyDevicesChanged()
    {
        if (_disposed || !_autoReconnect) return;
        if (_reconnecting) _retryWake.TrySetResult(true);
    }

    private Win32SerialPort? CurrentPort()
    {
        lock (_gate)
        {
            return _disposed || !_isOpen ? null : _port;
        }
    }

    private Win32SerialPort CreatePort()
    {
        var port = new Win32SerialPort();
        port.DataReceived += OnPortData;
        // Capture the port so a fault can be attributed to the instance that
        // produced it: the connection may already hold a newer port by then.
        port.Faulted += message => OnPortFaulted(port, message);
        return port;
    }

    private void ReleasePort(Win32SerialPort? port)
    {
        if (port is null) return;
        port.DataReceived -= OnPortData;
        try
        {
            port.Dispose();
        }
        catch
        {
            // best effort
        }
    }

    private void OnPortData(ReadOnlyMemory<byte> data)
    {
        Interlocked.Add(ref _bytesReceived, data.Length);
        DataReceived?.Invoke(data);
    }

    private void OnPortFaulted(Win32SerialPort source, string message)
    {
        if (_disposed) return;

        lock (_gate)
        {
            if (_disposed) return;
            // A fault from an already replaced port must not tear down the live one.
            if (!ReferenceEquals(_port, source)) return;
            _isOpen = false;
        }

        Disconnected?.Invoke(message);

        if (_autoReconnect)
        {
            // The read thread must not dispose the port itself (Dispose joins it),
            // so hand the broken handle to the reconnect worker.
            StartReconnectLoop();
        }
        else
        {
            _ = Task.Run(() => TakeAndReleasePort(source));
        }
    }

    private void HandlePortFailure(Win32SerialPort source, string message)
    {
        if (_disposed) return;

        lock (_gate)
        {
            if (!ReferenceEquals(_port, source)) return;
            _isOpen = false;
        }

        Disconnected?.Invoke(message);
        if (_autoReconnect) StartReconnectLoop();
        else _ = Task.Run(() => TakeAndReleasePort(source));
    }

    private void TakeAndReleasePort(Win32SerialPort? expected = null)
    {
        Win32SerialPort? port;
        lock (_gate)
        {
            port = _port;
            if (expected is not null && !ReferenceEquals(port, expected)) return;
            _port = null;
        }
        ReleasePort(port);
    }

    private void StartReconnectLoop()
    {
        int version;
        lock (_gate)
        {
            if (_disposed || _reconnecting) return;
            _reconnecting = true;
            version = ++_retryVersion;
        }
        _ = Task.Run(() => ReconnectLoopAsync(version));
    }

    private async Task ReconnectLoopAsync(int version)
    {
        try
        {
            // Close the broken handle first so Windows releases the COM port before
            // we try CreateFile again.
            TakeAndReleasePort();

            int attempt = 0;
            while (!_disposed && version == Volatile.Read(ref _retryVersion))
            {
                attempt++;
                await DelayBeforeRetryAsync(attempt).ConfigureAwait(false);
                if (_disposed || version != Volatile.Read(ref _retryVersion)) return;

                var port = CreatePort();
                try
                {
                    await Task.Run(() => port.Open(_config)).ConfigureAwait(false);
                }
                catch
                {
                    ReleasePort(port);
                    continue;
                }

                bool accepted;
                Win32SerialPort? replaced = null;
                lock (_gate)
                {
                    accepted = !_disposed && version == _retryVersion;
                    if (accepted)
                    {
                        replaced = _port;
                        _port = port;
                        _isOpen = port.IsOpen;
                        _reconnecting = false;
                    }
                }

                if (!accepted)
                {
                    ReleasePort(port);
                    return;
                }

                if (replaced is not null && !ReferenceEquals(replaced, port)) ReleasePort(replaced);
                Reconnected?.Invoke();
                return;
            }
        }
        catch (Exception ex)
        {
            App.LogError("serial reconnect", ex);
        }
        finally
        {
            // A newer retry generation may already be running.
            lock (_gate)
            {
                if (version == _retryVersion) _reconnecting = false;
            }
        }
    }

    private static int RetryDelayMs(int attempt) => attempt switch
    {
        <= 1 => 750,
        2 => 1500,
        3 => 3000,
        _ => 5000
    };

    private async Task DelayBeforeRetryAsync(int attempt)
    {
        // Wait for the backoff or for a device-change wake-up, whichever comes
        // first, instead of polling every 50 ms.
        TaskCompletionSource<bool> wake;
        lock (_gate)
        {
            if (_retryWake.Task.IsCompleted) _retryWake = NewWakeSource();
            wake = _retryWake;
        }

        using var delayCts = new CancellationTokenSource();
        var delay = Task.Delay(RetryDelayMs(attempt), delayCts.Token);
        var completed = await Task.WhenAny(delay, wake.Task).ConfigureAwait(false);
        delayCts.Cancel();
        if (completed == wake.Task)
        {
            // Consume the wake-up so the next backoff waits normally.
            lock (_gate)
            {
                if (ReferenceEquals(_retryWake, wake)) _retryWake = NewWakeSource();
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SerialConnection));
    }

    public void Dispose()
    {
        Win32SerialPort? port;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _retryVersion++;
            _isOpen = false;
            _reconnecting = false;
            port = _port;
            _port = null;
        }

        // Stop an in-flight backoff immediately.
        _retryWake.TrySetResult(true);

        // Releasing the port joins its read thread (up to 800 ms); a UI caller
        // must not block on that.
        if (port is not null && SynchronizationContext.Current is not null)
        {
            _ = Task.Run(() => ReleasePort(port));
            return;
        }
        ReleasePort(port);
    }
}
