using System.Globalization;
using System.IO;
using System.Text;
using Lumen.Models;

namespace Lumen.Transfer;

/// <summary>
/// XMODEM / XMODEM-1K / YMODEM single-file transfer engine.
/// </summary>
public static class FileTransferEngine
{
    private const byte SOH = 0x01;
    private const byte STX = 0x02;
    private const byte EOT = 0x04;
    private const byte ACK = 0x06;
    private const byte NAK = 0x15;
    private const byte CAN = 0x18;
    private const byte CRC_REQUEST = 0x43;
    private const byte SUB = 0x1A;

    /// <summary>Minimum time to wait for an answer, on top of the wire time.</summary>
    private const int BlockTimeoutMs = 10000;
    private const int HandshakeTimeoutMs = 60000;
    private const int MaxRetries = 10;
    /// <summary>Consecutive damaged blocks tolerated before the transfer aborts.</summary>
    private const int MaxConsecutiveErrors = 20;
    private const int CancelFollowupTimeoutMs = 1000;
    /// <summary>Quiet period that ends the drain before a NAK.</summary>
    private const int SilenceTimeoutMs = 50;
    private const int MaxResponseTimeoutMs = 120000;
    private const int BlockSizeSmall = 128;
    private const int BlockSizeLarge = 1024;
    private const string DefaultFileName = "received.bin";
    private const string PartSuffix = ".part";
    private const int MaxHeaderNameBytes = 100;

    private readonly record struct Packet(byte Sequence, byte[] Data, bool CrcValid);

    public static async Task RunAsync(
        TransferOptions options,
        ITransferChannel channel,
        IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(options.FilePath))
            throw new TransferException("文件路径不能为空。");

        try
        {
            if (options.Direction == TransferDirection.Send)
                await SendAsync(options, channel, progress, token).ConfigureAwait(false);
            else
                await ReceiveAsync(options, channel, progress, token).ConfigureAwait(false);
        }
        catch
        {
            await TryCancelAsync(channel).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task SendAsync(
        TransferOptions options,
        ITransferChannel channel,
        IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        var info = new FileInfo(options.FilePath);
        if (!info.Exists) throw new TransferException($"文件不存在：{options.FilePath}");

        bool ymodem = options.Protocol == TransferProtocol.Ymodem;
        bool useCrc = true;
        if (ymodem)
        {
            await WaitForCrcHandshakeAsync(channel, HandshakeTimeoutMs, token).ConfigureAwait(false);
            // Whatever the receiver repeated while waiting (usually more 'C') is
            // stale: leaving it queued makes the first block look resent.
            await DrainInputAsync(channel, token).ConfigureAwait(false);
        }
        else
        {
            // The receiver decides between CRC and checksum via 'C' / NAK,
            // including when the user explicitly selects the checksum variant.
            useCrc = await WaitForReceiverAsync(channel, token).ConfigureAwait(false);
            await DrainInputAsync(channel, token).ConfigureAwait(false);
        }

        await using var stream = new FileStream(
            options.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            8192, FileOptions.SequentialScan);

        int blockSize = options.Protocol is TransferProtocol.Xmodem or TransferProtocol.XmodemChecksum
            ? BlockSizeSmall
            : BlockSizeLarge;
        int sequence = 1;
        int blocks = 0;
        int retries = 0;
        long sent = 0;
        long total = info.Length;

        if (ymodem)
        {
            var header = BuildYmodemHeader(options.FilePath, total);
            retries += await SendPacketWithRetryAsync(
                channel, BuildPacket(false, 0, header, true), "文件头", options, token,
                allowCrcRestart: true).ConfigureAwait(false);
            await WaitForCrcHandshakeAsync(
                channel, ResponseTimeoutFor(0, options), token).ConfigureAwait(false);
            await DrainInputAsync(channel, token).ConfigureAwait(false);
        }

        var buffer = new byte[blockSize];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(buffer.AsMemory(0, blockSize), token).ConfigureAwait(false);
            if (read == 0) break;

            if (read < blockSize) Array.Fill(buffer, SUB, read, blockSize - read);
            var packet = BuildPacket(blockSize == BlockSizeLarge, (byte)sequence, buffer, useCrc);
            retries += await SendPacketWithRetryAsync(
                channel, packet, $"第 {blocks + 1} 块", options, token).ConfigureAwait(false);

            sent += read;
            blocks++;
            sequence = (sequence + 1) & 0xFF;
            progress?.Report(new TransferProgress(
                sent, total, blocks, retries, $"已发送 {sent}/{total} 字节"));
        }

        retries += await SendEotAsync(channel, options, token).ConfigureAwait(false);

        if (ymodem)
        {
            // The batch only ends after the receiver asks for the next header.
            await WaitForCrcHandshakeAsync(
                channel, ResponseTimeoutFor(BlockSizeLarge, options), token).ConfigureAwait(false);
            await DrainInputAsync(channel, token).ConfigureAwait(false);
            var empty = new byte[BlockSizeSmall];
            retries += await SendPacketWithRetryAsync(
                channel, BuildPacket(false, 0, empty, true), "结束块", options, token).ConfigureAwait(false);
        }

        progress?.Report(new TransferProgress(total, total, blocks, retries, "发送完成"));
    }

    /// <summary>
    /// Mutable state of one receive, so the loop, the block handler and the finalizer
    /// can be separate methods instead of one 200-line body (code review T-07).
    /// </summary>
    private sealed class ReceiveState
    {
        public bool Ymodem;
        public bool Checksum;
        public bool TargetIsDirectory;
        public string FinalPath = "";
        public string PartPath = "";
        public bool First = true;
        public bool HeaderDone;
        public int ExpectedBlock = 1;
        public int Blocks;
        public int Retries;
        public int ConsecutiveErrors;
        public long Received;
        public long Total;
        public FileStream? Stream;
    }

    private static async Task ReceiveAsync(
        TransferOptions options,
        ITransferChannel channel,
        IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        var state = CreateReceiveState(options);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();

                int header = state.First
                    ? await ReceiveHandshakeAsync(channel, state.Checksum, token).ConfigureAwait(false)
                    : await ReadByteAsync(channel, ResponseTimeoutFor(0, options), token).ConfigureAwait(false);
                state.First = false;

                if (header < 0)
                {
                    // One silent block is a lost packet, not a dead transfer.
                    await RetryAsync(channel, state, token).ConfigureAwait(false);
                    continue;
                }

                if (header == CAN)
                {
                    if (await IsCancelSequenceAsync(channel, token).ConfigureAwait(false))
                    {
                        throw new TransferException("发送方已取消传输。");
                    }
                    await RetryAsync(channel, state, token).ConfigureAwait(false);
                    continue;
                }

                if (header == EOT)
                {
                    await WriteByteAsync(channel, ACK, token).ConfigureAwait(false);
                    if (state.Ymodem)
                    {
                        await FinishYmodemReceiveAsync(channel, options, token).ConfigureAwait(false);
                    }
                    break;
                }

                if (header != SOH && header != STX)
                {
                    await RetryAsync(channel, state, token).ConfigureAwait(false);
                    continue;
                }

                bool batchDone = await ReceiveBlockAsync(
                    options, channel, progress, state, header == STX, token).ConfigureAwait(false);
                if (batchDone) break;
            }

            await FinalizeReceiveAsync(progress, state, token).ConfigureAwait(false);
        }
        catch
        {
            if (state.Stream is not null)
            {
                try
                {
                    await state.Stream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // ignore
                }
                state.Stream = null;
            }
            TryDelete(state.PartPath);
            throw;
        }
    }

    private static ReceiveState CreateReceiveState(TransferOptions options)
    {
        // A directory target is resolved later: the YMODEM header carries the
        // sender's file name. Data goes to a .part file so a cancelled or failed
        // transfer never truncates an existing file.
        bool targetIsDirectory = Directory.Exists(options.FilePath);
        string finalPath = targetIsDirectory
            ? Path.Combine(options.FilePath, DefaultFileName)
            : options.FilePath;
        return new ReceiveState
        {
            Ymodem = options.Protocol == TransferProtocol.Ymodem,
            Checksum = options.Protocol == TransferProtocol.XmodemChecksum,
            TargetIsDirectory = targetIsDirectory,
            FinalPath = finalPath,
            PartPath = finalPath + PartSuffix,
            HeaderDone = options.Protocol != TransferProtocol.Ymodem
        };
    }

    /// <summary>NAKs the sender after draining stale bytes; too many in a row aborts.</summary>
    private static async Task RetryAsync(
        ITransferChannel channel,
        ReceiveState state,
        CancellationToken token)
    {
        if (++state.ConsecutiveErrors > MaxConsecutiveErrors)
        {
            throw new TransferException("连续收到损坏的数据块，传输已中止。");
        }
        state.Retries++;
        // Let the line fall quiet first, otherwise the NAK answers a stale byte of
        // the damaged block instead of the sender's retransmission.
        await DrainInputAsync(channel, token).ConfigureAwait(false);
        await WriteByteAsync(channel, NAK, token).ConfigureAwait(false);
    }

    /// <summary>Reads and acknowledges one data block; true when a YMODEM batch ended.</summary>
    private static async Task<bool> ReceiveBlockAsync(
        TransferOptions options,
        ITransferChannel channel,
        IProgress<TransferProgress>? progress,
        ReceiveState state,
        bool large,
        CancellationToken token)
    {
        int dataSize = large ? BlockSizeLarge : BlockSizeSmall;
        var packet = await ReadPacketAsync(channel, dataSize, state.Checksum, token).ConfigureAwait(false);
        if (packet is null || !packet.Value.CrcValid)
        {
            await RetryAsync(channel, state, token).ConfigureAwait(false);
            return false;
        }

        var value = packet.Value;
        state.ConsecutiveErrors = 0;

        if (state.Ymodem && !state.HeaderDone && value.Sequence == 0)
        {
            return await ReceiveYmodemHeaderAsync(options, channel, progress, state, value, token)
                .ConfigureAwait(false);
        }

        if (value.Sequence == (byte)state.ExpectedBlock)
        {
            state.Stream ??= OpenPart(state.PartPath);
            int writeCount = value.Data.Length;
            if (state.Total > 0)
            {
                writeCount = (int)Math.Min(writeCount, Math.Max(0, state.Total - state.Received));
            }

            if (writeCount > 0)
            {
                await state.Stream.WriteAsync(value.Data.AsMemory(0, writeCount), token).ConfigureAwait(false);
                state.Received += writeCount;
            }

            state.ExpectedBlock = (state.ExpectedBlock + 1) & 0xFF;
            state.Blocks++;
            await WriteByteAsync(channel, ACK, token).ConfigureAwait(false);
            progress?.Report(new TransferProgress(
                state.Received,
                state.Total,
                state.Blocks,
                state.Retries,
                state.Total > 0
                    ? $"已接收 {state.Received}/{state.Total} 字节"
                    : $"已接收 {state.Received} 字节"));
        }
        else if (value.Sequence == ((state.ExpectedBlock - 1) & 0xFF))
        {
            // The sender missed our ACK; repeat it without writing the block again.
            await WriteByteAsync(channel, ACK, token).ConfigureAwait(false);
        }
        else
        {
            await RetryAsync(channel, state, token).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>Handles a YMODEM header block; true when an empty header closed the batch.</summary>
    private static async Task<bool> ReceiveYmodemHeaderAsync(
        TransferOptions options,
        ITransferChannel channel,
        IProgress<TransferProgress>? progress,
        ReceiveState state,
        Packet value,
        CancellationToken token)
    {
        if (value.Data.Length == 0 || value.Data[0] == 0)
        {
            await WriteByteAsync(channel, ACK, token).ConfigureAwait(false);
            state.HeaderDone = true;
            return true;
        }

        ParseYmodemHeader(value.Data, out var fileName, out var total);
        state.Total = total;
        if (state.TargetIsDirectory)
        {
            // Header names come from the peer: keep the file name only.
            state.FinalPath = Path.Combine(options.FilePath, SanitizeReceivedName(fileName));
            state.PartPath = state.FinalPath + PartSuffix;
        }

        state.HeaderDone = true;
        await WriteByteAsync(channel, ACK, token).ConfigureAwait(false);
        await WriteByteAsync(channel, CRC_REQUEST, token).ConfigureAwait(false);
        progress?.Report(new TransferProgress(
            0, state.Total, state.Blocks, state.Retries, $"接收 {Path.GetFileName(state.FinalPath)}…"));
        return false;
    }

    /// <summary>Flushes the part file, trims XMODEM padding and moves it into place.</summary>
    private static async Task FinalizeReceiveAsync(
        IProgress<TransferProgress>? progress,
        ReceiveState state,
        CancellationToken token)
    {
        if (state.Stream is not null)
        {
            await state.Stream.FlushAsync(token).ConfigureAwait(false);
            await state.Stream.DisposeAsync().ConfigureAwait(false);
            state.Stream = null;
        }
        else
        {
            // Header-only YMODEM batch: the receiver still expects a file.
            Directory.CreateDirectory(Path.GetDirectoryName(state.PartPath) ?? ".");
            await File.WriteAllBytesAsync(state.PartPath, Array.Empty<byte>(), token).ConfigureAwait(false);
        }

        // XMODEM carries no size, so the last block is padded with SUB bytes.
        long padding = 0;
        if (!state.Ymodem)
        {
            padding = await TrimTrailingSubAsync(state.PartPath, token).ConfigureAwait(false);
        }

        File.Move(state.PartPath, state.FinalPath, overwrite: true);
        progress?.Report(padding > 0
            ? new TransferProgress(
                state.Received - padding,
                state.Received - padding,
                state.Blocks,
                state.Retries,
                $"接收完成（已去掉 {padding} 字节填充）")
            : new TransferProgress(
                state.Received,
                state.Total > 0 ? state.Total : state.Received,
                state.Blocks,
                state.Retries,
                "接收完成"));
    }


    private static FileStream OpenPart(string partPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(partPath) ?? ".");
        return new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read);
    }

    /// <summary>
    /// XMODEM pads the last block with SUB (0x1A). Without a size field the only
    /// way to recover the real file is to drop the trailing padding.
    /// </summary>
    private static async Task<long> TrimTrailingSubAsync(string path, CancellationToken token)
    {
        long length = new FileInfo(path).Length;
        if (length == 0) return 0;

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var buffer = new byte[4096];
        long end = length;
        long trimmed = 0;

        while (end > 0)
        {
            int chunk = (int)Math.Min(buffer.Length, end);
            stream.Position = end - chunk;
            int read = await stream.ReadAsync(buffer.AsMemory(0, chunk), token).ConfigureAwait(false);
            if (read <= 0) break;

            int index = read - 1;
            while (index >= 0 && buffer[index] == SUB) index--;
            if (index >= 0)
            {
                end = end - chunk + index + 1;
                trimmed = length - end;
                break;
            }

            end -= chunk;
            trimmed = length - end;
        }

        if (trimmed > 0) stream.SetLength(end);
        return trimmed;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            App.LogError("transfer cleanup", ex);
        }
    }

    /// <summary>Header names are untrusted input: never let one escape the target directory.</summary>
    internal static string SanitizeReceivedName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return DefaultFileName;

        var value = name.Trim();
        int nul = value.IndexOf('\0');
        if (nul >= 0) value = value[..nul];

        string fileName;
        try
        {
            fileName = Path.GetFileName(value);
        }
        catch (ArgumentException)
        {
            return DefaultFileName;
        }

        if (string.IsNullOrWhiteSpace(fileName)) return DefaultFileName;
        if (fileName is "." or "..") return DefaultFileName;
        if (Path.IsPathRooted(fileName)) return DefaultFileName;
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return DefaultFileName;
        return fileName;
    }

    private static async Task<int> ReceiveHandshakeAsync(
        ITransferChannel channel, bool checksum, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + HandshakeTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            token.ThrowIfCancellationRequested();
            await channel.WriteAsync(new[] { checksum ? NAK : CRC_REQUEST }, token).ConfigureAwait(false);
            int value = await ReadByteAsync(channel, 3000, token).ConfigureAwait(false);
            if (value < 0) continue;
            if (value is SOH or STX or EOT or CAN) return value;
        }
        throw new TransferException("等待发送方超时，请确认设备已开始发送文件。");
    }

    private static async Task FinishYmodemReceiveAsync(
        ITransferChannel channel, TransferOptions options, CancellationToken token)
    {
        await channel.WriteAsync(new[] { CRC_REQUEST }, token).ConfigureAwait(false);

        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            int header = await ReadByteAsync(
                channel, ResponseTimeoutFor(BlockSizeSmall, options), token).ConfigureAwait(false);
            // A sender that ends the batch without an empty header block is legal.
            if (header < 0 || header == CAN) return;
            if (header is not (SOH or STX)) continue;

            int dataSize = header == STX ? BlockSizeLarge : BlockSizeSmall;
            var packet = await ReadPacketAsync(channel, dataSize, checksum: false, token).ConfigureAwait(false);
            if (packet is null || !packet.Value.CrcValid || packet.Value.Sequence != 0)
            {
                await WriteByteAsync(channel, NAK, token).ConfigureAwait(false);
                continue;
            }

            await WriteByteAsync(channel, ACK, token).ConfigureAwait(false);
            return;
        }
    }

    private static async Task<bool> WaitForReceiverAsync(ITransferChannel channel, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + HandshakeTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            token.ThrowIfCancellationRequested();
            int value = await ReadByteAsync(channel, 1000, token).ConfigureAwait(false);
            if (value == CRC_REQUEST) return true;
            if (value == NAK) return false;
            if (value == CAN && await IsCancelSequenceAsync(channel, token).ConfigureAwait(false))
            {
                throw new TransferException("接收方已取消传输。");
            }
        }
        throw new TransferException("等待接收方就绪超时，请让设备进入接收模式后重试。");
    }

    private static async Task WaitForCrcHandshakeAsync(
        ITransferChannel channel, int timeoutMs, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            token.ThrowIfCancellationRequested();
            int value = await ReadByteAsync(channel, 1000, token).ConfigureAwait(false);
            if (value == CRC_REQUEST) return;
            if (value == CAN && await IsCancelSequenceAsync(channel, token).ConfigureAwait(false))
            {
                throw new TransferException("接收方已取消传输。");
            }
        }
        throw new TransferException("等待接收方 CRC 握手超时。");
    }

    private static async Task<int> SendPacketWithRetryAsync(
        ITransferChannel channel,
        byte[] packet,
        string label,
        TransferOptions options,
        CancellationToken token,
        bool allowCrcRestart = false)
    {
        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await channel.WriteAsync(packet, token).ConfigureAwait(false);
            int response = await WaitForResponseAsync(
                channel, ResponseTimeoutFor(packet.Length, options), token, allowCrcRestart).ConfigureAwait(false);
            if (response == ACK) return attempt;
            if (response == CAN) throw new TransferException("接收方已取消传输。");
            if (response == -1 || response == NAK || response == CRC_REQUEST) continue;
            throw new TransferException($"{label} 收到未知响应 0x{response:X2}。");
        }
        throw new TransferException($"{label} 重试 {MaxRetries} 次后仍失败。");
    }

    private static async Task<int> SendEotAsync(
        ITransferChannel channel, TransferOptions options, CancellationToken token)
    {
        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await channel.WriteAsync(new[] { EOT }, token).ConfigureAwait(false);
            int response = await WaitForResponseAsync(
                channel, ResponseTimeoutFor(0, options), token).ConfigureAwait(false);
            if (response == ACK) return attempt;
            if (response == CAN) throw new TransferException("接收方已取消传输。");
            if (response == -1 || response == NAK) continue;
            throw new TransferException($"结束传输收到未知响应 0x{response:X2}。");
        }
        throw new TransferException("发送 EOT 后未收到确认。");
    }

    /// <summary>
    /// A block answer arrives after the bytes are on the wire, so the timeout has
    /// to cover the transfer time at the configured baud rate as well.
    /// </summary>
    private static int ResponseTimeoutFor(int packetBytes, TransferOptions options)
    {
        int baud = Math.Max(SerialConfig.MinBaudRate, options.BaudRate);
        long wireMs = (long)packetBytes * 10 * 1000 / baud;
        return (int)Math.Min(BlockTimeoutMs + wireMs, MaxResponseTimeoutMs);
    }

    private static async Task<int> WaitForResponseAsync(
        ITransferChannel channel,
        int timeoutMs,
        CancellationToken token,
        bool acceptCrcRestart = false)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            int remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
            int value = await ReadByteAsync(channel, remaining, token).ConfigureAwait(false);
            if (value < 0) return -1;
            if (value is ACK or NAK or CAN) return value;
            // A repeated 'C' only restarts the very first (header) block; later in
            // the transfer it is a stale handshake byte and must be ignored.
            if (value == CRC_REQUEST && acceptCrcRestart) return value;
        }
        return -1;
    }

    private static async Task<Packet?> ReadPacketAsync(
        ITransferChannel channel, int dataSize, bool checksum, CancellationToken token)
    {
        int sequence = await ReadByteAsync(channel, BlockTimeoutMs, token).ConfigureAwait(false);
        int inverse = await ReadByteAsync(channel, BlockTimeoutMs, token).ConfigureAwait(false);
        if (sequence < 0 || inverse < 0) return null;

        var data = new byte[dataSize];
        for (int i = 0; i < dataSize; i++)
        {
            int value = await ReadByteAsync(channel, BlockTimeoutMs, token).ConfigureAwait(false);
            if (value < 0) return null;
            data[i] = (byte)value;
        }

        int validationHigh = await ReadByteAsync(channel, BlockTimeoutMs, token).ConfigureAwait(false);
        if (validationHigh < 0) return null;

        bool valid;
        if (checksum)
        {
            valid = ((byte)sequence ^ (byte)inverse) == 0xFF &&
                    Checksum(data) == (byte)validationHigh;
        }
        else
        {
            int validationLow = await ReadByteAsync(channel, BlockTimeoutMs, token).ConfigureAwait(false);
            if (validationLow < 0) return null;
            ushort expected = (ushort)((validationHigh << 8) | validationLow);
            valid = ((byte)sequence ^ (byte)inverse) == 0xFF && Crc16(data) == expected;
        }
        return new Packet((byte)sequence, data, valid);
    }

    private static async Task<int> ReadByteAsync(
        ITransferChannel channel, int timeoutMs, CancellationToken token) =>
        await channel.ReadByteAsync(timeoutMs, token).ConfigureAwait(false);

    private static Task WriteByteAsync(ITransferChannel channel, byte value, CancellationToken token) =>
        channel.WriteAsync(new[] { value }, token);

    /// <summary>
    /// Discards input until the line has been quiet for <see cref="SilenceTimeoutMs"/>.
    /// Used before a NAK so stale bytes cannot be mistaken for the next answer.
    /// </summary>
    internal static async Task DrainInputAsync(ITransferChannel channel, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int value = await ReadByteAsync(channel, SilenceTimeoutMs, token).ConfigureAwait(false);
            if (value < 0) return;
        }
    }

    /// <summary>XMODEM/YMODEM end the transfer with two consecutive CAN bytes.</summary>
    private static async Task<bool> IsCancelSequenceAsync(ITransferChannel channel, CancellationToken token)
    {
        int second = await ReadByteAsync(channel, CancelFollowupTimeoutMs, token).ConfigureAwait(false);
        return second == CAN;
    }

    private static byte[] BuildPacket(bool oneK, byte sequence, ReadOnlySpan<byte> data, bool crc)
    {
        int size = oneK ? BlockSizeLarge : BlockSizeSmall;
        var packet = new byte[3 + size + (crc ? 2 : 1)];
        packet[0] = oneK ? STX : SOH;
        packet[1] = sequence;
        packet[2] = (byte)(255 - sequence);
        data[..Math.Min(data.Length, size)].CopyTo(packet.AsSpan(3));

        if (crc)
        {
            ushort value = Crc16(packet.AsSpan(3, size));
            packet[^2] = (byte)(value >> 8);
            packet[^1] = (byte)value;
        }
        else
        {
            packet[^1] = Checksum(packet.AsSpan(3, size));
        }
        return packet;
    }

    private static byte[] BuildYmodemHeader(string path, long size)
    {
        var header = new byte[BlockSizeSmall];
        var name = Encoding.UTF8.GetBytes(Path.GetFileName(path));
        int nameLength = Math.Min(name.Length, MaxHeaderNameBytes);
        if (nameLength < name.Length)
        {
            // Never cut a multi-byte UTF-8 sequence in half: back off to the lead byte.
            while (nameLength > 0 && (name[nameLength] & 0xC0) == 0x80) nameLength--;
            if (nameLength == 0) nameLength = MaxHeaderNameBytes;
        }

        Array.Copy(name, header, nameLength);
        int offset = nameLength;
        header[offset++] = 0;

        var sizeBytes = Encoding.ASCII.GetBytes(size.ToString(CultureInfo.InvariantCulture));
        int sizeLength = Math.Min(sizeBytes.Length, header.Length - offset - 2);
        Array.Copy(sizeBytes, 0, header, offset, sizeLength);
        offset += sizeLength;
        header[offset] = 0;
        return header;
    }

    internal static void ParseYmodemHeader(byte[] data, out string fileName, out long size)
    {
        fileName = DefaultFileName;
        size = 0;
        int nameEnd = Array.IndexOf(data, (byte)0);
        if (nameEnd < 0) nameEnd = data.Length;
        if (nameEnd > 0) fileName = Encoding.UTF8.GetString(data, 0, nameEnd);

        int pos = Math.Min(data.Length, nameEnd + 1);
        int sizeEnd = Array.IndexOf(data, (byte)0, pos);
        if (sizeEnd < 0) sizeEnd = data.Length;
        if (sizeEnd > pos)
        {
            // lrzsz `sz` and TeraTerm write "size mtime mode ..." in this field;
            // only the part before the first space is the file size.
            var text = Encoding.ASCII.GetString(data, pos, sizeEnd - pos);
            int space = text.IndexOf(' ');
            if (space >= 0) text = text[..space];
            text = text.Trim();
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed > 0)
            {
                size = parsed;
            }
        }
    }

    private static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte value in data)
        {
            crc ^= (ushort)(value << 8);
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
            }
        }
        return crc;
    }

    private static byte Checksum(ReadOnlySpan<byte> data)
    {
        int sum = 0;
        foreach (byte value in data) sum += value;
        return (byte)sum;
    }

    private static async Task TryCancelAsync(ITransferChannel channel)
    {
        try
        {
            await channel.WriteAsync(new[] { CAN, CAN, CAN }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // the link may already be gone
        }
    }
}
