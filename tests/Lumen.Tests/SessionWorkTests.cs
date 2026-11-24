using Lumen.Models;
using Lumen.Terminal;
using Lumen.Transfer;
using Xunit;

namespace Lumen.Tests;

/// <summary>
/// Closing a tab or the window must ask before killing running work (U-12). These
/// tests pin the predicate both close paths use, driven by the real session states.
/// </summary>
public sealed class SessionWorkTests
{
    private static async Task<TerminalSession> NewSessionAsync(string name, string script = "")
    {
        var profile = SessionProfile.CreateDefault(name);
        profile.AutoLog = false;
        profile.Script = script;
        var session = new TerminalSession(
            profile, new RecordingTransport(), new AppSettings { AutoLog = false });
        await session.ConnectAsync();
        return session;
    }

    [Fact]
    public async Task Idle_Session_Reports_No_Work()
    {
        using var session = await NewSessionAsync("idle work");
        Assert.Null(SessionWork.Describe(session));
    }

    [Fact]
    public async Task Paste_Is_Reported_Until_It_Ends()
    {
        using var session = await NewSessionAsync("paste work");

        var paste = session.PasteAsync("one\ntwo\nthree", 50);
        Assert.Equal(SessionWork.PasteLabel, SessionWork.Describe(session));

        session.CancelPaste();
        await paste;
        Assert.Null(SessionWork.Describe(session));
    }

    [Fact]
    public async Task Script_Is_Reported_Until_It_Ends()
    {
        using var session = await NewSessionAsync("script work", "wait 3000");

        var run = session.RunScriptAsync(null, CancellationToken.None);
        Assert.Equal(SessionWork.ScriptLabel, SessionWork.Describe(session));

        session.CancelScript();
        await run;
        Assert.Null(SessionWork.Describe(session));
    }

    [Fact]
    public async Task Transfer_Is_Reported_Until_It_Ends()
    {
        using var session = await NewSessionAsync("transfer work");
        using var dir = new TempDirectory("lumen-work-transfer");
        using var cts = new CancellationTokenSource();

        var transfer = session.RunFileTransferAsync(
            new TransferOptions(TransferProtocol.Ymodem, TransferDirection.Receive, dir.File("recv.bin")),
            null,
            cts.Token);
        Assert.Equal(SessionWork.TransferLabel, SessionWork.Describe(session));

        session.AbortFileTransfer();
        try
        {
            await transfer;
        }
        catch (OperationCanceledException)
        {
            // expected: the abort ends the transfer
        }

        Assert.Null(SessionWork.Describe(session));
    }
}
