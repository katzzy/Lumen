using Lumen.Models;
using Lumen.Services;
using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>The automation script DSL: step parsing, timeouts and separators.</summary>
public sealed class ScriptTests
{
    [Fact]
    public void Script_Parses_All_Step_Kinds()
    {
        Assert.True(AutomationScript.TryParse(
            "sendline enable\nwait 50\nexpect @500 Password: 500\nlog ready", out var scriptSteps, out _) &&
            scriptSteps.Count == 4 &&
            scriptSteps[0].Kind == ScriptStepKind.SendLine &&
            scriptSteps[1].Kind == ScriptStepKind.Wait &&
            scriptSteps[2].Kind == ScriptStepKind.Expect &&
            scriptSteps[2].TimeoutMs == 500 &&
            scriptSteps[2].Text == "Password: 500" &&
            scriptSteps[3].Kind == ScriptStepKind.Log,
            "script parse");
    }

    [Fact]
    public void Expect_Keeps_A_Trailing_Number_In_The_Pattern()
    {
        Assert.True(AutomationScript.TryParse("expect Listening on port 80", out var trailingSteps, out _) &&
            trailingSteps.Count == 1 &&
            trailingSteps[0].Text == "Listening on port 80" &&
            trailingSteps[0].TimeoutMs == AutomationScript.DefaultExpectTimeoutMs,
            trailingSteps.Count > 0 ? $"{trailingSteps[0].Text}/{trailingSteps[0].TimeoutMs}" : "no step");
    }

    [Fact]
    public void Expect_Timeout_Aborts_By_Default()
    {
        Assert.True(AutomationScript.TryParse("expect @200 ready", out var abortSteps, out _) &&
            abortSteps.Count == 1 && !abortSteps[0].ContinueOnTimeout,
            "expect timeout aborts by default");
    }

    [Fact]
    public void Expect_Question_Continues_On_Timeout()
    {
        Assert.True(AutomationScript.TryParse("expect? @200 ready", out var continueSteps, out _) &&
            continueSteps.Count == 1 && continueSteps[0].ContinueOnTimeout && continueSteps[0].IsRegex,
            "expect? continues on timeout");
    }

    [Fact]
    public void Expect_Bang_Question_Is_Literal_And_Continues()
    {
        Assert.True(AutomationScript.TryParse("expect!? @250 ADC 1023", out var literalContinue, out _) &&
            literalContinue.Count == 1 &&
            !literalContinue[0].IsRegex &&
            literalContinue[0].ContinueOnTimeout &&
            literalContinue[0].Text == "ADC 1023",
            literalContinue.Count > 0 ? literalContinue[0].Text : "no step");
    }

    [Fact]
    public void Send_Keeps_Leading_And_Trailing_Spaces()
    {
        Assert.True(AutomationScript.TryParse("send  x  ", out var spacedSteps, out _) &&
            spacedSteps.Count == 1 && spacedSteps[0].Text == " x  ",
            spacedSteps.Count > 0 ? $"[{spacedSteps[0].Text}]" : "no step");
    }

    [Fact]
    public void Bad_Script_Is_Rejected()
    {
        Assert.True(!AutomationScript.TryParse("bogus command", out _, out _), "bad script rejected");
    }

    [Fact]
    public void Expect_Accepts_An_Explicit_Timeout()
    {
        Assert.True(AutomationScript.TryParse("expect @500 Password: 500", out var timedSteps, out _) &&
            timedSteps.Count == 1 &&
            timedSteps[0].Text == "Password: 500" &&
            timedSteps[0].TimeoutMs == 500,
            "expect explicit timeout");
    }

    [Fact]
    public void Expect_Literal_Accepts_An_Explicit_Timeout()
    {
        Assert.True(AutomationScript.TryParse("expect! @250 ADC 1023", out var literalSteps, out _) &&
            literalSteps.Count == 1 &&
            literalSteps[0].Text == "ADC 1023" &&
            !literalSteps[0].IsRegex &&
            literalSteps[0].TimeoutMs == 250,
            "expect literal explicit timeout");
    }

    [Fact]
    public void Script_Accepts_Tab_Separators()
    {
        Assert.True(AutomationScript.TryParse("sendline\tenable", out var tabSteps, out _) &&
            tabSteps.Count == 1 &&
            tabSteps[0].Kind == ScriptStepKind.SendLine &&
            tabSteps[0].Text == "enable",
            "script accepts tab separators");
    }
}
