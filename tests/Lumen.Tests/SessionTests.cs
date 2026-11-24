using System.Text;
using Lumen.Models;
using Lumen.Terminal;
using Xunit;

// These test methods drive synchronous engines (the transfer protocol loop, the
// session poll loop, named-pipe I/O), so blocking waits are intentional here.
// xUnit1031 is disabled per file instead of for the whole project.
#pragma warning disable xUnit1031


namespace Lumen.Tests;

/// <summary>TerminalSession transmit lock and the expect cursor.</summary>
public sealed class SessionTests
{
    [Fact]
    public void Session_Input_Lock_Blocks_Every_Transmit_Path()
    {
        var recording = new RecordingTransport();
        var lockProfile = SessionProfile.CreateDefault("lock test");
        lockProfile.AutoLog = false;
        using (var lockSession = new TerminalSession(
                   lockProfile, recording, new AppSettings { AutoLog = false }))
        {
            lockSession.ConnectAsync().GetAwaiter().GetResult();
            lockSession.SendText("A");
            lockSession.InputLocked = true;
            lockSession.SendText("B");
            bool lockedWrite = lockSession.SendBytes(new byte[] { 0x43 });
            Assert.True(!lockedWrite && Encoding.UTF8.GetString(recording.Sent.ToArray()) == "A",
                $"session input lock: {Encoding.UTF8.GetString(recording.Sent.ToArray())}");
        }
    }

    [Fact]
    public void Expect_Consumes_Matched_Output_And_Respects_Boundaries()
    {
        var echoTransport = new RecordingTransport();
        var echoProfile = SessionProfile.CreateDefault("expect cursor test");
        echoProfile.AutoLog = false;
        using (var echoSession = new TerminalSession(
                   echoProfile, echoTransport, new AppSettings { AutoLog = false }))
        {
            echoSession.ConnectAsync().GetAwaiter().GetResult();

            // Deterministic clock: only the poll delay advances it, so a negative wait
            // finishes after one iteration instead of sleeping on the wall clock.
            long echoNow = 0;
            echoSession.Clock = () => echoNow;
            echoSession.PollDelay = (_, _) =>
            {
                echoNow += 1000;
                return Task.CompletedTask;
            };

            echoTransport.Emit("Switch# ");
            bool firstMatch = echoSession.WaitForOutputAsync(
                "Switch#", isRegex: false, 500, CancellationToken.None).GetAwaiter().GetResult();
            bool staleMatch = echoSession.WaitForOutputAsync(
                "Switch#", isRegex: false, 150, CancellationToken.None).GetAwaiter().GetResult();
            echoTransport.Emit("Switch# ");
            bool nextMatch = echoSession.WaitForOutputAsync(
                "Switch#", isRegex: false, 500, CancellationToken.None).GetAwaiter().GetResult();
            Assert.True(firstMatch && !staleMatch && nextMatch,
                $"expect consumes matched output: {firstMatch}/{staleMatch}/{nextMatch}");

            echoTransport.Emit("old prompt");
            echoSession.MarkExpectBoundary();
            bool beforeBoundary = echoSession.WaitForOutputAsync(
                "old prompt", isRegex: false, 150, CancellationToken.None).GetAwaiter().GetResult();
            echoTransport.Emit("old prompt");
            bool afterBoundary = echoSession.WaitForOutputAsync(
                "old prompt", isRegex: false, 500, CancellationToken.None).GetAwaiter().GetResult();
            Assert.True(!beforeBoundary && afterBoundary,
                $"expect boundary excludes pre-send output: {beforeBoundary}/{afterBoundary}");
        }
    }
}

#pragma warning restore xUnit1031
