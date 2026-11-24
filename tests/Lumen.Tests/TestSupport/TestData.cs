using Lumen.Terminal;

namespace Lumen.Tests;

/// <summary>
/// Shared fixtures that used to be top-level helpers in the console harness.
/// </summary>
internal static class TestData
{
    public static TerminalLine Line(string text, int width, bool wrapped = false)
    {
        var line = new TerminalLine(width);
        for (int i = 0; i < text.Length && i < width; i++)
        {
            line.Cells[i] = new Cell { Rune = text[i] };
        }
        line.Wrapped = wrapped;
        return line;
    }

    /// <summary>Builds an XMODEM/YMODEM frame (SOH/STX + seq + ~seq + data + CRC-16).</summary>
    public static byte[] TransferFrame(byte sequence, byte[] payload, bool oneK)
    {
        int size = oneK ? 1024 : 128;
        var frame = new byte[3 + size + 2];
        frame[0] = oneK ? (byte)0x02 : (byte)0x01;
        frame[1] = sequence;
        frame[2] = (byte)(255 - sequence);
        Array.Copy(payload, 0, frame, 3, Math.Min(payload.Length, size));

        ushort crc = 0;
        for (int i = 3; i < 3 + size; i++)
        {
            crc ^= (ushort)(frame[i] << 8);
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }

        frame[^2] = (byte)(crc >> 8);
        frame[^1] = (byte)crc;
        return frame;
    }

    public static int NextByte(LoopChannel channel, CancellationToken token) =>
        channel.ReadByteAsync(5000, token).GetAwaiter().GetResult();
}
