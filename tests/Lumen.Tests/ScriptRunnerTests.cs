using System.Text;
using Lumen.Models;
using Lumen.Terminal;
using Xunit;

// These test methods drive synchronous engines (the transfer protocol loop, the
// session poll loop, named-pipe I/O), so blocking waits are intentional here.
// xUnit1031 is disabled per file instead of for the whole project.
#pragma warning disable xUnit1031


namespace Lumen.Tests;

/// <summary>
/// Execution of the script DSL (the review noted that send/wait/log/expect were
/// parsed but never executed in a test) and the transfer error paths (Q-03).
/// </summary>
public sealed class ScriptRunnerTests
{
    private static (TerminalSession Session, RecordingTransport Transport) NewSession(
        string name = "script runner")
    {
        var transport = new RecordingTransport();
        var profile = SessionProfile.CreateDefault(name);
        profile.AutoLog = false;
        var session = new TerminalSession(profile, transport, new AppSettings { AutoLog = false });
        session.ConnectAsync().GetAwaiter().GetResult();
        return (session, transport);
    }

    /// <summary>Clock that only advances while the session polls for output.</summary>
    private static void UseDeterministicClock(TerminalSession session)
    {
        long now = 0;
        session.Clock = () => now;
        session.PollDelay = (_, _) =>
        {
            now += 1000;
            return Task.CompletedTask;
        };
    }

    [Fact]
    public void Runner_Executes_Send_SendLine_Wait_And_Log()
    {
        var (session, transport) = NewSession();
        using (session)
        {
            Assert.True(AutomationScript.TryParse(
                "send A\nsendline B\nwait 1\nlog done", out var steps, out string error), error);

            AutomationScriptRunner.RunAsync(steps, session, null, CancellationToken.None)
                .GetAwaiter().GetResult();

            // "send A" sends raw text, "sendline B" appends CR.
            Assert.Equal("AB\r", Encoding.UTF8.GetString(transport.Sent.ToArray()));
        }
    }

    [Fact]
    public void Runner_Reports_The_Escape_Parser_Error()
    {
        var (session, _) = NewSession();
        using (session)
        {
            Assert.True(AutomationScript.TryParse("send \\q", out var steps, out _));
            var error = Assert.Throws<InvalidOperationException>(() =>
                AutomationScriptRunner.RunAsync(steps, session, null, CancellationToken.None)
                    .GetAwaiter().GetResult());
            Assert.Contains("未知转义序列", error.Message);
        }
    }

    [Fact]
    public void Runner_Aborts_When_Expect_Times_Out()
    {
        var (session, _) = NewSession();
        using (session)
        {
            UseDeterministicClock(session);
            Assert.True(AutomationScript.TryParse("expect @100 ready\nsend A", out var steps, out _));
            var error = Assert.Throws<InvalidOperationException>(() =>
                AutomationScriptRunner.RunAsync(steps, session, null, CancellationToken.None)
                    .GetAwaiter().GetResult());
            Assert.Contains("等待输出超时", error.Message);
        }
    }

    [Fact]
    public void Runner_Continues_On_Timeout_When_The_Step_Opts_In()
    {
        var (session, transport) = NewSession();
        using (session)
        {
            UseDeterministicClock(session);
            Assert.True(AutomationScript.TryParse("expect? @100 ready\nsend Z", out var steps, out _));
            AutomationScriptRunner.RunAsync(steps, session, null, CancellationToken.None)
                .GetAwaiter().GetResult();
            // The following step still ran after the tolerated timeout.
            Assert.Equal("Z", Encoding.UTF8.GetString(transport.Sent.ToArray()));
        }
    }
}

#pragma warning restore xUnit1031
