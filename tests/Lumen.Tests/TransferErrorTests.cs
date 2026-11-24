using System.IO;
using Lumen.Transfer;
using Xunit;

// These test methods drive synchronous engines (the transfer protocol loop, the
// session poll loop, named-pipe I/O), so blocking waits are intentional here.
// xUnit1031 is disabled per file instead of for the whole project.
#pragma warning disable xUnit1031


namespace Lumen.Tests;

/// <summary>
/// Receiver-side error handling: a block with a broken CRC must be NAKed and the
/// retransmission accepted (the review listed transfer error paths as untested).
/// </summary>
public sealed class TransferErrorTests
{
    [Fact]
    public void Receiver_Naks_A_Corrupted_Block_And_Accepts_The_Retransmission()
    {
        using var dir = new TempDirectory("lumen-xmodem-crc");
        string target = dir.File("crc.bin");

        var payload = new byte[128];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 250 + 1);

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receive = FileTransferEngine.RunAsync(
            new TransferOptions(TransferProtocol.Xmodem, TransferDirection.Receive, target),
            receiver, null, cts.Token);

        Assert.Equal(0x43, TestData.NextByte(sender, cts.Token)); // 'C' handshake

        // Same sequence and data, broken checksum: the receiver must NAK.
        var corrupted = TestData.TransferFrame(1, payload, false);
        corrupted[^1] ^= 0xFF;
        sender.WriteAsync(corrupted, cts.Token).GetAwaiter().GetResult();
        Assert.Equal(0x15, TestData.NextByte(sender, cts.Token));

        sender.WriteAsync(TestData.TransferFrame(1, payload, false), cts.Token).GetAwaiter().GetResult();
        Assert.Equal(0x06, TestData.NextByte(sender, cts.Token)); // ACK

        sender.WriteAsync(new byte[] { 0x04 }, cts.Token).GetAwaiter().GetResult(); // EOT
        Assert.Equal(0x06, TestData.NextByte(sender, cts.Token));

        receive.GetAwaiter().GetResult();
        Assert.Equal(payload, File.ReadAllBytes(target));
        Assert.False(File.Exists(target + ".part"), "part file left behind");
    }

    [Fact]
    public void Receiver_Ignores_A_Single_Cancel_Byte()
    {
        using var dir = new TempDirectory("lumen-xmodem-can");
        string target = dir.File("can.bin");
        var payload = new byte[16];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i + 1);

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receive = FileTransferEngine.RunAsync(
            new TransferOptions(TransferProtocol.Ymodem, TransferDirection.Receive, target),
            receiver, null, cts.Token);

        Assert.Equal(0x43, TestData.NextByte(sender, cts.Token)); // 'C'

        // A lone CAN is line noise, not a cancel: the header still gets through.
        sender.WriteAsync(new byte[] { 0x18 }, cts.Token).GetAwaiter().GetResult();
        Assert.Equal(0x15, TestData.NextByte(sender, cts.Token)); // NAK, transfer alive

        var header = new byte[128];
        var name = System.Text.Encoding.ASCII.GetBytes("can.bin");
        Array.Copy(name, header, name.Length);
        var sizeField = System.Text.Encoding.ASCII.GetBytes($"{payload.Length} 0 0");
        Array.Copy(sizeField, 0, header, name.Length + 1, sizeField.Length);
        sender.WriteAsync(TestData.TransferFrame(0, header, false), cts.Token).GetAwaiter().GetResult();
        Assert.Equal(0x06, TestData.NextByte(sender, cts.Token)); // ACK header
        Assert.Equal(0x43, TestData.NextByte(sender, cts.Token)); // 'C' for data

        sender.WriteAsync(TestData.TransferFrame(1, payload, false), cts.Token).GetAwaiter().GetResult();
        Assert.Equal(0x06, TestData.NextByte(sender, cts.Token));
        sender.WriteAsync(new byte[] { 0x04 }, cts.Token).GetAwaiter().GetResult(); // EOT
        Assert.Equal(0x06, TestData.NextByte(sender, cts.Token));
        Assert.Equal(0x43, TestData.NextByte(sender, cts.Token)); // 'C' for empty header
        sender.WriteAsync(TestData.TransferFrame(0, Array.Empty<byte>(), false), cts.Token)
            .GetAwaiter().GetResult();
        Assert.Equal(0x06, TestData.NextByte(sender, cts.Token));

        receive.GetAwaiter().GetResult();
        Assert.Equal(payload, File.ReadAllBytes(target));
    }
}

#pragma warning restore xUnit1031
