using System.IO;
using Lumen.Terminal;

namespace Lumen.Transfer;

/// <summary>
/// Bridges a terminal transport to the transfer engine. While a transfer is
/// active, received bytes are routed here instead of into the VT parser.
/// </summary>
public sealed class TransportTransferChannel : ITransferChannel, IDisposable
{
    private const int MaxQueuedBytes = 1024 * 1024;

    private readonly ITerminalTransport _transport;
    private readonly object _gate = new();
    private readonly Queue<byte> _queue = new();
    private volatile bool _aborted;

    /// <summary>
    /// Completed when bytes arrive (or the channel is aborted). One waiter at a
    /// time is enough: the engine reads this channel from a single loop, so the
    /// old per-byte semaphore counted signals nobody consumed.
    /// </summary>
    private TaskCompletionSource<bool> _dataReady = NewSignal();

    public TransportTransferChannel(ITerminalTransport transport)
    {
        _transport = transport;
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Push(ReadOnlySpan<byte> data)
    {
        if (_aborted || data.IsEmpty) return;

        TaskCompletionSource<bool>? wake = null;
        lock (_gate)
        {
            // A receiver that stops consuming must not grow the queue without bound.
            if (_queue.Count >= MaxQueuedBytes) return;
            foreach (byte value in data) _queue.Enqueue(value);
            if (_queue.Count > 0)
            {
                wake = _dataReady;
                _dataReady = NewSignal();
            }
        }

        wake?.TrySetResult(true);
    }

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_aborted) throw new IOException("文件传输已中止。");
        if (data.IsEmpty) return Task.CompletedTask;
        try
        {
            _transport.Write(data.Span);
        }
        catch (Exception ex) when (ex is not IOException)
        {
            // The transfer engine understands IO failures; a disconnected serial
            // port must end the transfer instead of retrying for minutes.
            throw new IOException(ex.Message, ex);
        }
        return Task.CompletedTask;
    }

    public async Task<int> ReadByteAsync(int timeoutMs, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
        while (true)
        {
            TaskCompletionSource<bool> pending;
            lock (_gate)
            {
                if (_aborted) return -1;
                if (_queue.Count > 0) return _queue.Dequeue();
                pending = _dataReady;
            }

            int remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0) return -1;

            var delay = Task.Delay(remaining, token);
            var completed = await Task.WhenAny(pending.Task, delay).ConfigureAwait(false);
            if (completed == delay)
            {
                // Propagates cancellation; a plain timeout ends the read.
                token.ThrowIfCancellationRequested();
                return -1;
            }
        }
    }

    public byte[] TakeRemaining()
    {
        lock (_gate)
        {
            if (_queue.Count == 0) return Array.Empty<byte>();
            var remaining = _queue.ToArray();
            _queue.Clear();
            return remaining;
        }
    }

    public void Abort()
    {
        TaskCompletionSource<bool>? wake;
        lock (_gate)
        {
            if (_aborted) return;
            _aborted = true;
            _queue.Clear();
            wake = _dataReady;
            _dataReady = NewSignal();
        }
        wake?.TrySetResult(true);
    }

    public void Dispose()
    {
        Abort();
    }
}
