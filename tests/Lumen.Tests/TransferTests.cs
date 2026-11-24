using System.IO;
using System.Text;
using Lumen.Terminal;
using Lumen.Transfer;
using Xunit;

// These test methods drive synchronous engines (the transfer protocol loop, the
// session poll loop, named-pipe I/O), so blocking waits are intentional here.
// xUnit1031 is disabled per file instead of for the whole project.
#pragma warning disable xUnit1031


namespace Lumen.Tests;

/// <summary>XMODEM/YMODEM engine, header sanitising and transfer-channel plumbing.</summary>
public sealed class TransferTests
{
    [Theory]
    [InlineData(TransferProtocol.Xmodem, 512, "xmodem")]
    [InlineData(TransferProtocol.Xmodem, 300, "xmodem padded")]
    [InlineData(TransferProtocol.Xmodem1K, 2048, "xmodem-1k")]
    [InlineData(TransferProtocol.XmodemChecksum, 512, "xmodem-checksum")]
    [InlineData(TransferProtocol.Ymodem, 2500, "ymodem")]
    public void Transfer_RoundTrips(TransferProtocol protocol, int size, string name)
    {
        using var dir = new TempDirectory("lumen-transfer");
        string source = dir.File("send.bin");
        string target = dir.File("recv.bin");

        var data = new byte[size];
        new Random(1234567 + size).NextBytes(data);
        File.WriteAllBytes(source, data);

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var send = FileTransferEngine.RunAsync(
                new TransferOptions(protocol, TransferDirection.Send, source), sender, null, cts.Token);
            var receive = FileTransferEngine.RunAsync(
                new TransferOptions(protocol, TransferDirection.Receive, target), receiver, null, cts.Token);
            Task.WhenAll(send, receive).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Assert.Fail($"{name} round trip: {ex.Message}");
        }

        bool equal = File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(data);
        Assert.True(equal,
            $"{name} round trip: expected={size} actual={(File.Exists(target) ? new FileInfo(target).Length : -1)}");
    }

    [Fact]
    public void YmodemHeader_Parses_Sz_Size_Field()
    {
        var header = new byte[128];
        var name = Encoding.ASCII.GetBytes("firmware.bin");
        Array.Copy(name, header, name.Length);
        var sizeField = Encoding.ASCII.GetBytes("4096 1700000000 100644 0 0 ");
        Array.Copy(sizeField, 0, header, name.Length + 1, sizeField.Length);
        FileTransferEngine.ParseYmodemHeader(header, out var parsedName, out var parsedSize);
        Assert.True(parsedSize == 4096 && parsedName == "firmware.bin",
            $"ymodem header parses sz size field: {parsedName}/{parsedSize}");
    }

    [Fact]
    public void SanitizeReceivedName_Strips_Directories()
    {
        string sanitized = FileTransferEngine.SanitizeReceivedName(@"..\..\windows\evil.exe");
        Assert.True(sanitized == "evil.exe", $"ymodem header name strips directories: {sanitized}");
    }

    [Fact]
    public void SanitizeReceivedName_Falls_Back_For_Invalid_Names()
    {
        Assert.True(FileTransferEngine.SanitizeReceivedName("..") == "received.bin",
            "ymodem header name rejects traversal");
        Assert.True(FileTransferEngine.SanitizeReceivedName("a<b>.bin") == "received.bin",
            "ymodem header name rejects invalid characters");
        Assert.True(FileTransferEngine.SanitizeReceivedName("") == "received.bin",
            "ymodem header name falls back when empty");
    }

    [Fact]
    public void DrainInput_Consumes_Stale_Bytes()
    {
        var drainA = new LoopChannel();
        var drainB = new LoopChannel();
        drainA.Connect(drainB);
        drainB.Connect(drainA);
        drainB.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None).GetAwaiter().GetResult();
        FileTransferEngine.DrainInputAsync(drainA, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(drainA.ReadByteAsync(20, CancellationToken.None).GetAwaiter().GetResult() == -1,
            "transfer drain consumes stale bytes");
    }

    [Fact]
    public void Ymodem_Receive_Parses_Sz_Header_Into_Directory()
    {
        using var dir = new TempDirectory("lumen-ymodem");

        var szPayload = new byte[300];
        for (int i = 0; i < szPayload.Length; i++)
        {
            szPayload[i] = (byte)(i * 7 % 251);
        }

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receive = FileTransferEngine.RunAsync(
            new TransferOptions(TransferProtocol.Ymodem, TransferDirection.Receive, dir.FullPath),
            receiver, null, cts.Token);

        bool ok = true;
        string detail = "";
        try
        {
            ok &= TestData.NextByte(sender, cts.Token) == 0x43; // 'C'

            var header = new byte[128];
            var name = Encoding.ASCII.GetBytes("szfile.bin");
            Array.Copy(name, header, name.Length);
            var sizeField = Encoding.ASCII.GetBytes($"{szPayload.Length} 1700000000 100644 0 0 ");
            Array.Copy(sizeField, 0, header, name.Length + 1, sizeField.Length);
            sender.WriteAsync(TestData.TransferFrame(0, header, oneK: false), cts.Token).GetAwaiter().GetResult();
            ok &= TestData.NextByte(sender, cts.Token) == 0x06; // ACK header
            ok &= TestData.NextByte(sender, cts.Token) == 0x43; // 'C' for the data block

            sender.WriteAsync(TestData.TransferFrame(1, szPayload, oneK: true), cts.Token).GetAwaiter().GetResult();
            ok &= TestData.NextByte(sender, cts.Token) == 0x06;

            sender.WriteAsync(new byte[] { 0x04 }, cts.Token).GetAwaiter().GetResult(); // EOT
            ok &= TestData.NextByte(sender, cts.Token) == 0x06;
            ok &= TestData.NextByte(sender, cts.Token) == 0x43; // 'C' for the empty header
            sender.WriteAsync(TestData.TransferFrame(0, Array.Empty<byte>(), oneK: false), cts.Token)
                .GetAwaiter().GetResult();
            ok &= TestData.NextByte(sender, cts.Token) == 0x06;

            receive.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ok = false;
            detail = ex.Message;
        }

        string expected = dir.File("szfile.bin");
        byte[] written = File.Exists(expected) ? File.ReadAllBytes(expected) : Array.Empty<byte>();
        Assert.True(ok && written.SequenceEqual(szPayload),
            $"ymodem sz header receive into directory: ok={ok} length={written.Length} {detail}");
        Assert.True(!File.Exists(expected + ".part"), "ymodem receive leaves no part file");
    }

    [Fact]
    public void Cancelled_Receive_Keeps_Existing_File()
    {
        using var dir = new TempDirectory("lumen-ymodem-cancel");

        string target = dir.File("keep.bin");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receive = FileTransferEngine.RunAsync(
            new TransferOptions(TransferProtocol.Ymodem, TransferDirection.Receive, target),
            receiver, null, cts.Token);

        bool failed = false;
        try
        {
            _ = TestData.NextByte(sender, cts.Token); // 'C'

            var header = new byte[128];
            var name = Encoding.ASCII.GetBytes("keep.bin");
            Array.Copy(name, header, name.Length);
            var sizeField = Encoding.ASCII.GetBytes($"{original.Length} 0 0");
            Array.Copy(sizeField, 0, header, name.Length + 1, sizeField.Length);
            sender.WriteAsync(TestData.TransferFrame(0, header, oneK: false), cts.Token).GetAwaiter().GetResult();
            _ = TestData.NextByte(sender, cts.Token); // ACK header
            _ = TestData.NextByte(sender, cts.Token); // 'C'

            sender.WriteAsync(new byte[] { 0x18, 0x18 }, cts.Token).GetAwaiter().GetResult();
            receive.GetAwaiter().GetResult();
        }
        catch (TransferException)
        {
            failed = true;
        }
        catch (Exception)
        {
            failed = false;
        }

        Assert.True(failed && File.ReadAllBytes(target).SequenceEqual(original) && !File.Exists(target + ".part"),
            $"cancelled receive keeps existing file: failed={failed} length={new FileInfo(target).Length}");
    }

    [Fact]
    public void TransportTransferChannel_Reads_In_Order_And_Times_Out()
    {
        using var channel = new TransportTransferChannel(new RecordingTransport());
        channel.Push(new byte[] { 0x01, 0x02, 0x03, 0x04 });
        int b1 = channel.ReadByteAsync(1000, CancellationToken.None).GetAwaiter().GetResult();
        int b2 = channel.ReadByteAsync(1000, CancellationToken.None).GetAwaiter().GetResult();
        byte[] remaining = channel.TakeRemaining();
        int timedOut = channel.ReadByteAsync(50, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(b1 == 1 && b2 == 2, $"transfer channel reads in order: {b1},{b2}");
        Assert.True(remaining.SequenceEqual(new byte[] { 3, 4 }),
            $"transfer channel keeps the rest: remaining={string.Join(',', remaining)}");
        Assert.True(timedOut == -1, $"transfer channel times out: {timedOut}");
    }

    [Fact]
    public void Aborted_Transfer_Channel_Rejects_Reads_And_Writes()
    {
        using var channel = new TransportTransferChannel(new RecordingTransport());
        channel.Push(new byte[] { 9 });
        channel.Abort();
        Assert.True(channel.ReadByteAsync(1000, CancellationToken.None).GetAwaiter().GetResult() == -1,
            "aborted channel reports end of data");

        bool abortedWriteRejected = false;
        try
        {
            channel.WriteAsync(new byte[] { 1 }, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (IOException)
        {
            abortedWriteRejected = true;
        }

        Assert.True(abortedWriteRejected, "aborted channel rejects writes");
    }
}

#pragma warning restore xUnit1031
