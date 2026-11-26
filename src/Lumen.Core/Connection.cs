using System.Threading.Channels;

namespace Lumen.Core;

public interface IConnection : IAsyncDisposable
{
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token);
    ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token);
}

public readonly record struct TerminalSize(int Columns, int Rows);

public interface IPtyConnection
{
    ValueTask ResizeAsync(TerminalSize size, CancellationToken token);
}

public sealed class DemoConnection : IConnection
{
    private readonly Channel<byte[]> input = Channel.CreateBounded<byte[]>(32);
    private ReadOnlyMemory<byte> pending;

    public DemoConnection(bool welcome = true, string encoding = "UTF-8")
    {
        if (welcome)
            input.Writer.TryWrite(TerminalEncoding.Get(encoding).GetBytes(
                "\x1b[1;36mLumen demo\x1b[0m\r\nMemory loopback · 内存回环\r\n\r\nType or send bytes to see them return.\r\n"));
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (pending.IsEmpty)
            pending = await input.Reader.ReadAsync(token);
        int count = Math.Min(buffer.Length, pending.Length);
        pending[..count].CopyTo(buffer);
        pending = pending[count..];
        return count;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) =>
        bytes.IsEmpty ? ValueTask.CompletedTask : input.Writer.WriteAsync(bytes.ToArray(), token);

    public ValueTask DisposeAsync()
    {
        input.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
