using System.IO;
using System.Text;
using Lumen.Services;
using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>Hex capture ring and log writer behaviour.</summary>
public sealed class HexAndLogTests
{
    [Fact]
    public void HexBuffer_Trims_To_Capacity()
    {
        var hexBuffer = new HexBuffer(1024);
        var payload = new byte[1200];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        hexBuffer.Append(payload);
        Assert.True(hexBuffer.TotalBytes == 1200, $"hex buffer total: {hexBuffer.TotalBytes}");
        Assert.True(hexBuffer.Count <= 1024, $"hex buffer cap: count={hexBuffer.Count}");
        Assert.True(hexBuffer.Count % HexBuffer.BytesPerLine == 0,
            $"hex buffer line alignment: count={hexBuffer.Count}");
        var firstLine = new byte[HexBuffer.BytesPerLine];
        int copied = hexBuffer.CopyLine(0, firstLine);
        Assert.True(copied == 16 && firstLine[0] == payload[(int)hexBuffer.BaseOffset],
            $"hex buffer trimmed offset: copied={copied} first={firstLine[0]} base={hexBuffer.BaseOffset}");
        Assert.True(hexBuffer.LineOffset(1) - hexBuffer.LineOffset(0) == HexBuffer.BytesPerLine,
            "hex buffer line offsets");
    }

    [Fact]
    public void HexBuffer_Ring_Keeps_Newest_Bytes_In_Order()
    {
        var ring = new HexBuffer(1024);
        var stream = new byte[5000];
        for (int i = 0; i < stream.Length; i++)
        {
            stream[i] = (byte)(i % 251);
        }

        for (int offset = 0; offset < stream.Length; offset += 7)
        {
            int count = Math.Min(7, stream.Length - offset);
            ring.Append(stream.AsSpan(offset, count));
        }

        byte[] stored = ring.ToArray();
        Assert.True(ring.TotalBytes == stream.Length &&
            ring.BaseOffset + ring.Count == ring.TotalBytes &&
            ring.Count <= 1024 &&
            stored.SequenceEqual(stream[^stored.Length..]),
            $"hex ring keeps newest bytes: total={ring.TotalBytes} base={ring.BaseOffset} count={ring.Count}");

        var oversized = new byte[5000];
        for (int i = 0; i < oversized.Length; i++)
        {
            oversized[i] = (byte)(i % 241);
        }

        var chunkRing = new HexBuffer(1024);
        chunkRing.Append(oversized);
        byte[] chunkStored = chunkRing.ToArray();
        Assert.True(chunkStored.Length == 1024 &&
            chunkStored.SequenceEqual(oversized[^1024..]) &&
            chunkRing.BaseOffset == oversized.Length - 1024,
            $"hex ring keeps the tail of a huge chunk: count={chunkStored.Length} base={chunkRing.BaseOffset}");

        var lineBytes = new byte[HexBuffer.BytesPerLine];
        int copiedLine = ring.CopyLine(1, lineBytes);
        Assert.True(copiedLine == HexBuffer.BytesPerLine &&
            lineBytes[0] == stream[(int)(ring.BaseOffset + HexBuffer.BytesPerLine)],
            $"hex ring line copy matches the stream: copied={copiedLine} first={lineBytes[0]} base={ring.BaseOffset}");
        Assert.True(ring.CopyLine(ring.LineCount + 2, lineBytes) == 0,
            "hex ring ignores lines past the end");
    }

    [Fact]
    public void LogService_Writes_Text_And_Strips_Ansi()
    {
        string logPath = TestTemp.NewFile("lumen-test", ".log");
        try
        {
            using var log = new LogService();
            log.Start(logPath, timestamp: false, Encoding.UTF8);
            log.Write("received line\r\n");
            log.Write("\x1b[31mansi red\x1b[0m\r\n");
            log.WriteTx("show version\r");
            log.Stop();
            string logText = File.ReadAllText(logPath);
            Assert.True(logText.Contains("received line"), $"tx log keeps RX: {logText}");
            Assert.True(logText.Contains("[TX] show version"), $"tx log marks TX: {logText}");
            Assert.True(logText.Contains("ansi red"), $"ansi text survives: {logText}");
            Assert.True(!logText.Contains('\x1b'), $"ansi stripped: {logText}");
        }
        finally
        {
            if (File.Exists(logPath))
            {
                File.Delete(logPath);
            }
        }
    }

    [Fact]
    public void LogService_Restarts_Without_Losing_The_Next_Session()
    {
        string restartLogPath = TestTemp.NewFile("lumen-log", ".log");
        try
        {
            using var restarted = new LogService();
            restarted.Start(restartLogPath, timestamp: false, Encoding.UTF8);
            restarted.Write("first session\n");
            restarted.Stop();
            restarted.Start(restartLogPath, timestamp: false, Encoding.UTF8);
            restarted.Write("second session\n");
            Assert.True(restarted.IsActive, "log service restarts");
            restarted.Stop();
            string restartText = File.ReadAllText(restartLogPath);
            Assert.True(restartText.Contains("second session"), $"log restart keeps writing: {restartText}");
        }
        finally
        {
            if (File.Exists(restartLogPath))
            {
                File.Delete(restartLogPath);
            }
        }
    }

    [Fact]
    public void Raw_Log_Preserves_Escapes_And_Control_Characters()
    {
        string rawLogPath = TestTemp.NewFile("lumen-raw", ".log");
        try
        {
            using var rawLog = new LogService();
            rawLog.Start(rawLogPath, timestamp: false, Encoding.UTF8, raw: true);
            Assert.True(rawLog.RawEnabled, "raw log active");
            rawLog.Write("\x1b[31mraw red\x1b[0m\r\n");
            rawLog.Stop();
            string rawText = File.ReadAllText(rawLogPath);
            Assert.True(rawText.Contains('\x1b'), $"raw log keeps escapes: {rawText}");
            Assert.True(rawText.Contains("raw red"), $"raw log keeps text: {rawText}");
            Assert.True(rawText.Contains("\r\n"),
                "raw log keeps crlf: " + rawText.Replace("\r", "<CR>").Replace("\n", "<LF>"));
        }
        finally
        {
            if (File.Exists(rawLogPath))
            {
                File.Delete(rawLogPath);
            }
        }
    }
}
