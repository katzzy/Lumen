using System.IO;
using Lumen.Transfer;

namespace Lumen.Tests;

/// <summary>In-memory transfer channel whose writes land in its peer's read queue.</summary>
internal sealed class LoopChannel : ITransferChannel
{
    private readonly object _gate = new();
    private readonly Queue<byte> _queue = new();
    private readonly SemaphoreSlim _available = new(0);
    private LoopChannel? _peer;

    public void Connect(LoopChannel peer) => _peer = peer;

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var peer = _peer ?? throw new IOException("loop channel not connected");
        peer.Push(data.Span);
        return Task.CompletedTask;
    }

    public async Task<int> ReadByteAsync(int timeoutMs, CancellationToken token)
    {
        if (!await _available.WaitAsync(Math.Max(1, timeoutMs), token))
        {
            return -1;
        }

        lock (_gate)
        {
            return _queue.Count > 0 ? _queue.Dequeue() : -1;
        }
    }

    private void Push(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            foreach (byte value in data)
            {
                _queue.Enqueue(value);
            }
        }

        _available.Release(data.Length);
    }
}
