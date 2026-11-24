using System.Text;
using Lumen.Models;
using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>
/// Decoding one received block (TS-05): the scratch buffer now comes from the
/// shared pool, so a multi-byte character split across two chunks must still
/// decode correctly and land on the screen unchanged.
/// </summary>
public sealed class FeedDecodeTests
{
    [Fact]
    public async Task Multi_Byte_Character_Split_Across_Chunks_Decodes_Correctly()
    {
        var transport = new RecordingTransport();
        var profile = SessionProfile.CreateDefault("decode");
        profile.AutoLog = false;
        using var session = new TerminalSession(profile, transport, new AppSettings { AutoLog = false });
        await session.ConnectAsync();

        byte[] bytes = Encoding.UTF8.GetBytes("中文终端");
        // Split inside "文": the decoder keeps the partial sequence for the next block.
        transport.Emit(bytes.AsSpan(0, 4));
        transport.Emit(bytes.AsSpan(4));

        Assert.Equal("中文终端", session.Buffer.GetScreenLine(0).GetText());
    }

    [Fact]
    public async Task Invalid_Bytes_Do_Not_Break_Later_Blocks()
    {
        var transport = new RecordingTransport();
        var profile = SessionProfile.CreateDefault("decode invalid");
        profile.AutoLog = false;
        using var session = new TerminalSession(profile, transport, new AppSettings { AutoLog = false });
        await session.ConnectAsync();

        transport.Emit(new byte[] { 0xC3 }); // dangling lead byte
        transport.Emit(Encoding.UTF8.GetBytes("ok"));

        string text = session.Buffer.GetScreenLine(0).GetText();
        Assert.Contains("ok", text);
    }
}
