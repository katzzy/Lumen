using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace Lumen.Core;

public enum ModemProtocol { Xmodem, Xmodem1K, XmodemChecksum, Ymodem }
public record TransferProgress(long Bytes, long? Total, int Retries);

public sealed class TransferWire(ChannelReader<byte[]> input,
    Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write)
{
    private ReadOnlyMemory<byte> pending;
    private readonly Queue<ReadOnlyMemory<byte>> lookahead = new();
    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => write(bytes, token);

    internal IEnumerable<ReadOnlyMemory<byte>> DrainBuffered()
    {
        var remainder = pending;
        pending = default;
        if (!remainder.IsEmpty) yield return remainder;
        while (lookahead.TryDequeue(out var chunk)) yield return chunk;
        while (input.TryRead(out var bytes)) yield return bytes;
    }

    public async ValueTask ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (!buffer.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if (pending.IsEmpty && !lookahead.TryDequeue(out pending))
                pending = await input.ReadAsync(token).ConfigureAwait(false);
            int length = Math.Min(buffer.Length, pending.Length);
            pending[..length].CopyTo(buffer);
            pending = pending[length..];
            buffer = buffer[length..];
        }
    }

    internal async ValueTask<bool> TryConsumeAsync(ReadOnlyMemory<byte> expected, TimeSpan idle, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int matched = 0;
        if (!Matches(pending)) return false;
        foreach (var chunk in lookahead)
        {
            if (matched == expected.Length) break;
            if (!Matches(chunk)) return false;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (matched < expected.Length)
        {
            deadline.CancelAfter(idle);
            var chunk = await input.ReadAsync(deadline.Token).ConfigureAwait(false);
            lookahead.Enqueue(chunk);
            if (!Matches(chunk)) return false;
        }

        // Only consume a complete match. A partial or mismatched frame belongs to the terminal.
        while (matched > pending.Length)
        {
            matched -= pending.Length;
            pending = lookahead.Dequeue();
        }
        pending = pending[matched..];
        return true;

        bool Matches(ReadOnlyMemory<byte> chunk)
        {
            int count = Math.Min(chunk.Length, expected.Length - matched);
            if (!chunk.Span[..count].SequenceEqual(expected.Span.Slice(matched, count))) return false;
            matched += count;
            return true;
        }
    }
}

public sealed class Modem(TransferWire wire, ModemProtocol protocol,
    IProgress<TransferProgress>? progress = null, TimeSpan? timeout = null)
{
    private const byte Soh = 1, Stx = 2, Eot = 4, Ack = 6, Nak = 0x15, Can = 0x18, CrcRequest = 0x43, Padding = 0x1a;
    private const int Attempts = 10;
    private readonly TimeSpan packetTimeout = timeout ?? TimeSpan.FromSeconds(4);
    private readonly byte[] single = new byte[1];
    private int retries;
    private long progressBytes;
    private long? progressTotal;
    private bool Batch => protocol == ModemProtocol.Ymodem;
    private bool Crc => protocol != ModemProtocol.XmodemChecksum;
    private byte Request => Crc ? CrcRequest : Nak;

    public Task SendAsync(string path, CancellationToken token) => GuardAsync(async () =>
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.Asynchronous);
        long size = input.Length;
        byte[] header = new byte[128];
        if (Batch)
        {
            byte[] metadata = Encoding.UTF8.GetBytes(Path.GetFileName(path) + "\0" + size.ToString(CultureInfo.InvariantCulture) + "\0");
            if (metadata.Length > 1024) throw new InvalidDataException("YMODEM file name is too long.");
            if (metadata.Length > 128) header = new byte[1024];
            metadata.CopyTo(header, 0);
        }
        Report(0, size);
        await WaitForAsync(Request, token).ConfigureAwait(false);
        if (Batch)
        {
            await ExchangeAsync(Packet(0, header), token).ConfigureAwait(false);
            await WaitForAsync(CrcRequest, token).ConfigureAwait(false);
        }
        byte index = 1;
        long sent = 0;
        while (sent < size)
        {
            int capacity = protocol == ModemProtocol.Xmodem1K ||
                (protocol == ModemProtocol.Ymodem && size - sent > 128) ? 1024 : 128;
            var block = new byte[capacity];
            Array.Fill(block, Padding);
            int count = (int)Math.Min(capacity, size - sent);
            await input.ReadExactlyAsync(block.AsMemory(0, count), token).ConfigureAwait(false);
            await ExchangeAsync(Packet(index++, block), token).ConfigureAwait(false);
            sent += count;
            Report(sent, size);
        }
        await ExchangeAsync([Eot], token).ConfigureAwait(false);
        if (Batch)
        {
            await WaitForAsync(CrcRequest, token).ConfigureAwait(false);
            await ExchangeAsync(Packet(0, new byte[128]), token).ConfigureAwait(false);
        }
    }, token);

    public async Task ReceiveAsync(string destination, bool stripPadding,
        Func<string, CancellationToken, Task<bool>> confirmOverwrite, CancellationToken token)
    {
        destination = Path.GetFullPath(destination);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".lumen-{Guid.NewGuid():N}.part");
        bool ownsTemporary = false;
        try
        {
            await GuardAsync(async () =>
            {
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 16384, FileOptions.Asynchronous);
                ownsTemporary = true;
                await ReceiveFileAsync(output, stripPadding, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            try { File.Move(temporary, destination, overwrite: false); }
            catch (IOException) when (File.Exists(destination))
            {
                if (!await confirmOverwrite(destination, token).ConfigureAwait(false))
                    throw new OperationCanceledException("The destination was kept.");
                token.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite: true);
            }
        }
        finally
        {
            if (ownsTemporary && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private async Task ReceiveFileAsync(FileStream output, bool stripPadding, CancellationToken token)
    {
        long? announced = null;
        byte expected = 1;
        byte[]? last = null;
        long written = 0;
        byte signal = Request;
        bool started = false;
        if (Batch)
        {
            var header = await ReceiveHeaderAsync(token).ConfigureAwait(false);
            announced = ParseLength(header);
            await SendByteAsync(Ack, token).ConfigureAwait(false);
            signal = CrcRequest;
        }
        Report(0, announced);
        await SendByteAsync(signal, token).ConfigureAwait(false);
        for (int errors = 0; errors < Attempts;)
        {
            var packet = await ReadPacketAsync(token).ConfigureAwait(false);
            if (packet.Eot)
            {
                if (announced.HasValue && written != announced.Value)
                    throw new InvalidDataException($"YMODEM expected {announced} bytes but received {written}.");
                if (last is not null)
                {
                    int count = last.Length;
                    if (stripPadding)
                        while (count > 0 && last[count - 1] == Padding) count--;
                    await output.WriteAsync(last.AsMemory(0, count), token).ConfigureAwait(false);
                    written += count;
                }
                await output.FlushAsync(token).ConfigureAwait(false);
                byte[] ending = [Eot];
                if (Batch)
                {
                    for (int eotAttempt = 0; ; eotAttempt++)
                    {
                        await SendByteAsync(Nak, token).ConfigureAwait(false);
                        if ((await ReadPacketAsync(token).ConfigureAwait(false)).Eot) break;
                        Retry("second YMODEM EOT", eotAttempt + 1);
                    }
                    await SendByteAsync(Ack, token).ConfigureAwait(false);
                    var final = await ReceiveHeaderAsync(token, allowEot: true).ConfigureAwait(false);
                    if (final[0] != 0) throw new InvalidDataException("Only one YMODEM file is supported.");
                    ending = Packet(0, final);
                }
                await SendByteAsync(Ack, token).ConfigureAwait(false);
                Report(written, announced);
                await AcknowledgeEndingAsync(ending, token).ConfigureAwait(false);
                return;
            }
            if (packet.Data is { } data)
            {
                if (packet.Index == expected)
                {
                    if (announced is long total)
                    {
                        long remaining = total - written;
                        int count = (int)Math.Min(remaining, data.Length);
                        if (remaining <= 0 || data.AsSpan(count).IndexOfAnyExcept((byte)0, Padding) >= 0)
                            throw new InvalidDataException("YMODEM payload exceeds the declared length.");
                        await output.WriteAsync(data.AsMemory(0, count), token).ConfigureAwait(false);
                        written += count;
                    }
                    else
                    {
                        if (last is not null)
                        {
                            await output.WriteAsync(last, token).ConfigureAwait(false);
                            written += last.Length;
                        }
                        last = data;
                    }
                    expected++;
                    started = true;
                    errors = 0;
                    signal = Nak;
                    await SendByteAsync(Ack, token).ConfigureAwait(false);
                    Report(written + (last?.Length ?? 0), announced);
                    continue;
                }
                if ((started || Batch) && packet.Index == unchecked((byte)(expected - 1)))
                {
                    Retry("duplicate data block", ++errors);
                    await SendByteAsync(Ack, token).ConfigureAwait(false);
                    if (!started && Batch) await SendByteAsync(CrcRequest, token).ConfigureAwait(false);
                    continue;
                }
            }
            Retry("data block", ++errors);
            await SendByteAsync(signal, token).ConfigureAwait(false);
        }
        throw new IOException("Transfer retries exhausted.");
    }

    private async Task AcknowledgeEndingAsync(byte[] ending, CancellationToken token)
    {
        var idle = packetTimeout + TimeSpan.FromMilliseconds(Math.Max(50, packetTimeout.TotalMilliseconds / 4));
        try
        {
            for (int repeat = 0; repeat < Attempts - 1; repeat++)
            {
                if (!await wire.TryConsumeAsync(ending, idle, token).ConfigureAwait(false)) break;
                retries++;
                Report(progressBytes, progressTotal);
                await SendByteAsync(Ack, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (ChannelClosedException) when (!token.IsCancellationRequested) { }
    }

    private static long ParseLength(byte[] header)
    {
        int terminator = Array.IndexOf(header, (byte)0);
        if (terminator <= 0 || terminator + 1 >= header.Length)
            throw new InvalidDataException("YMODEM header is missing a file name or length.");
        string details = Encoding.ASCII.GetString(header, terminator + 1, header.Length - terminator - 1);
        int end = details.AsSpan().IndexOfAny(' ', '\0');
        if (end < 1 || !long.TryParse(details.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out long length))
            throw new InvalidDataException("YMODEM file length is invalid.");
        return length;
    }

    private async Task<byte[]> ReceiveHeaderAsync(CancellationToken token, bool allowEot = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            await SendByteAsync(CrcRequest, token).ConfigureAwait(false);
            var block = await ReadPacketAsync(token).ConfigureAwait(false);
            if (block.Index == 0 && block.Data is not null) return block.Data;
            if (allowEot && block.Eot) await SendByteAsync(Ack, token).ConfigureAwait(false);
            Retry("YMODEM header", attempt + 1);
        }
    }

    private async Task<(bool Eot, byte Index, byte[]? Data)> ReadPacketAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(packetTimeout);
        try
        {
            byte prefix = await ReadByteAsync(deadline.Token).ConfigureAwait(false);
            if (prefix == Eot) return (true, 0, null);
            int length = prefix switch { Soh => 128, Stx => 1024, _ => 0 };
            if (length == 0) return default;
            var packet = new byte[length + (Crc ? 4 : 3)];
            // A full 1K frame at 300 baud can take more than 30 seconds.
            deadline.CancelAfter(packetTimeout);
            for (int index = 0; index < packet.Length; index++)
            {
                await wire.ReadAsync(packet.AsMemory(index, 1), deadline.Token).ConfigureAwait(false);
                deadline.CancelAfter(packetTimeout);
            }
            var data = packet.AsSpan(2, length);
            int check = Crc ? (packet[^2] << 8) | packet[^1] : packet[^1];
            if ((packet[0] ^ packet[1]) != 255 || check != Check(data, Crc) ||
                (prefix == Stx && protocol is ModemProtocol.Xmodem or ModemProtocol.XmodemChecksum)) return default;
            return (false, packet[0], data.ToArray());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return default; }
    }

    private byte[] Packet(byte index, byte[] data)
    {
        var result = new byte[data.Length + (Crc ? 5 : 4)];
        result[0] = data.Length == 128 ? Soh : Stx;
        result[1] = index;
        result[2] = (byte)~index;
        data.CopyTo(result, 3);
        int check = Check(data, Crc);
        if (Crc) result[^2] = (byte)(check >> 8);
        result[^1] = (byte)check;
        return result;
    }

    public static int Check(ReadOnlySpan<byte> data, bool crc)
    {
        int value = 0;
        foreach (byte b in data)
        {
            if (!crc) { value = (value + b) & 255; continue; }
            value ^= b << 8;
            for (int i = 0; i < 8; i++)
                value = ((value << 1) ^ ((value & 0x8000) != 0 ? 0x1021 : 0)) & 0xffff;
        }
        return value;
    }

    private async Task WaitForAsync(byte expected, CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            if (await ReadControlAsync(expected, token).ConfigureAwait(false) == expected) return;
            Retry("receiver handshake", i + 1);
        }
    }

    private async Task ExchangeAsync(byte[] bytes, CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            await wire.WriteAsync(bytes, token).ConfigureAwait(false);
            if (await ReadControlAsync(Ack, token, acceptNak: true).ConfigureAwait(false) == Ack) return;
            Retry("acknowledgment", i + 1);
        }
    }

    private async Task<byte> ReadControlAsync(byte expected, CancellationToken token, bool acceptNak = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(packetTimeout);
        try
        {
            while (true)
            {
                byte response = await ReadByteAsync(deadline.Token).ConfigureAwait(false);
                if (response == expected || (acceptNak && response == Nak)) return response;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return 0; }
    }

    private async ValueTask<byte> ReadByteAsync(CancellationToken token)
    {
        await wire.ReadAsync(single, token).ConfigureAwait(false);
        if (single[0] == Can)
        {
            await wire.ReadAsync(single, token).ConfigureAwait(false);
            if (single[0] == Can) throw new IOException("The remote side canceled the transfer.");
        }
        return single[0];
    }

    private async Task GuardAsync(Func<Task> body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { await body().ConfigureAwait(false); }
        catch
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try { await wire.WriteAsync(new byte[] { Can, Can, Can, Can, Can, Can, Can, Can }, deadline.Token).ConfigureAwait(false); }
            catch (Exception) { /* Preserve the original failure. */ }
            throw;
        }
    }

    private ValueTask SendByteAsync(byte value, CancellationToken token) => wire.WriteAsync(new byte[] { value }, token);

    private void Report(long bytes, long? total)
    {
        progressBytes = bytes;
        progressTotal = total;
        progress?.Report(new(bytes, total, retries));
    }

    private void Retry(string stage, int attempt)
    {
        retries++;
        Report(progressBytes, progressTotal);
        if (attempt >= Attempts) throw new IOException($"Timed out waiting for {stage} after {Attempts} attempts.");
    }
}
