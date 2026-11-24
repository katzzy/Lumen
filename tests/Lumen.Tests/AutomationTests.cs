using Lumen.Models;
using Lumen.Services;
using Lumen.Terminal;
using Xunit;

// These test methods drive synchronous engines (the transfer protocol loop, the
// session poll loop, named-pipe I/O), so blocking waits are intentional here.
// xUnit1031 is disabled per file instead of for the whole project.
#pragma warning disable xUnit1031


namespace Lumen.Tests;

/// <summary>Automation rule parsing, regex handling, the runtime worker and the
/// text stripper that feeds it.</summary>
public sealed class AutomationTests
{
    [Fact]
    public void Highlight_Color_Without_Pattern_Is_Rejected()
    {
        Assert.True(!AutomationTextParser.TryParseHighlightRules(
            "@highlight color=#00FF00\n!foo => #22D3EE", out _, out _),
            "highlight color without pattern rejected");
    }

    [Fact]
    public void Expect_Pattern_Requires_An_Escaped_Leading_At()
    {
        Assert.True(!AutomationTextParser.TryParseExpectRules("@pattern => r", out _, out _),
            "unescaped leading at rejected");
        Assert.True(AutomationTextParser.TryParseExpectRules(@"\@pattern => r", out var atRules, out _) &&
            atRules.Count == 1 && atRules[0].Pattern.StartsWith('@'),
            $"escaped leading at accepted: {atRules.Count}");
    }

    [Fact]
    public void Expect_Cooldown_Must_Be_A_Plain_Integer()
    {
        Assert.True(!AutomationTextParser.TryParseExpectRules(
            "@expect cooldown=+1000\nPassword: => admin", out _, out _),
            "cooldown rejects a signed value");
        Assert.True(AutomationTextParser.TryParseExpectRules(
            "@expect cooldown=1000\nPassword: => admin", out var cooldownRules, out _) &&
            cooldownRules.Count == 1 && cooldownRules[0].CooldownMs == 1000,
            "cooldown accepts a plain value");
    }

    [Fact]
    public void Regex_Validation_Matches_Case_Insensitively()
    {
        Assert.True(RegexFactory.TryCompile("error", out var compiledRule, out _) &&
            compiledRule.IsMatch("ERROR"), "regex validation matches case-insensitively");
    }

    [Fact]
    public void Regex_Factory_Rejects_Catastrophic_And_Invalid_Patterns()
    {
        Assert.True(!RegexFactory.TryCompile("(a+)+$", out _, out string catastrophicError),
            catastrophicError);
        Assert.True(!RegexFactory.TryCompile("[", out _, out _), "invalid regex rejected");
    }

    [Fact]
    public void Profile_Normalize_Disables_Rules_That_Cannot_Run()
    {
        var invalidRuleProfile = SessionProfile.CreateDefault("bad rules");
        invalidRuleProfile.ExpectRules.Add(new ExpectRule
        {
            Pattern = "(a+)+$",
            IsRegex = true,
            Response = "x",
            Enabled = true
        });
        invalidRuleProfile.HighlightRules.Add(new HighlightRule
        {
            Pattern = "[",
            IsRegex = true,
            Color = "#00FF00",
            Enabled = true
        });
        invalidRuleProfile.Normalize();
        Assert.True(!invalidRuleProfile.ExpectRules[0].Enabled && !invalidRuleProfile.HighlightRules[0].Enabled,
            $"normalize disables rules that cannot run: " +
            $"{invalidRuleProfile.ExpectRules[0].Enabled}/{invalidRuleProfile.HighlightRules[0].Enabled}");
    }

    [Fact]
    public void ColorText_Validates_Hex_Colours()
    {
        Assert.True(ColorText.IsHexColor("#A1b2C3") && !ColorText.IsHexColor("red") && !ColorText.IsHexColor(null),
            "hex colour helper agrees");
    }

    [Fact]
    public void VtTextStripper_Removes_Escape_Sequences()
    {
        var stripper = new VtTextStripper();
        string first = stripper.Strip("logi");
        string second = stripper.Strip("\x1b[32mn: ");
        Assert.True(first == "logi" && second == "n: " && (first + second) == "login: ",
            $"stripper removes colour codes across chunks: [{first}][{second}]");
        Assert.True(stripper.Strip("\x1b]0;title\aok") == "ok",
            $"stripper removes osc payload: {stripper.Strip("\x1b]0;title\aok")}");
        stripper.Reset();
        Assert.True(stripper.Strip("a\x1b[") == "a" && stripper.Strip("32mb") == "b",
            "stripper handles a split sequence");
    }

    [Fact]
    public void Expect_Mode_Matches_Through_Colour_Codes()
    {
        var stripAutomation = new AutomationRuntime();
        string stripResponse = "";
        stripAutomation.SendText = text => stripResponse = text;
        stripAutomation.Update(
            new[] { new ExpectRule { Pattern = "login:", IsRegex = false, Response = "admin" } },
            Array.Empty<HighlightRule>());
        stripAutomation.Feed("logi\x1b[32mn: ");
        Assert.True(stripResponse == "admin\r", $"expect mode matches through colour codes: {stripResponse}");
    }

    [Fact]
    public void Expect_Lines_Parse_And_Bad_Lines_Are_Rejected()
    {
        Assert.True(AutomationTextParser.TryParseExpectRules(
            "Password: => admin\n!+Switch> => enable", out var expectRules, out _) &&
            expectRules.Count == 2 &&
            expectRules[0].IsRegex && expectRules[0].Once &&
            !expectRules[1].IsRegex && !expectRules[1].Once,
            string.Join(",", expectRules.Select(r => $"{r.Pattern}/{r.IsRegex}/{r.Once}")));
        Assert.True(!AutomationTextParser.TryParseExpectRules("missing separator", out _, out _),
            "bad expect line rejected");
    }

    [Fact]
    public void Highlight_Lines_Parse_And_Bad_Colors_Are_Rejected()
    {
        Assert.True(AutomationTextParser.TryParseHighlightRules(
            "ERROR|fail => #F85149\n!Switch# => #22D3EE", out var highlightRules, out _) &&
            highlightRules.Count == 2 &&
            highlightRules[0].IsRegex && !highlightRules[1].IsRegex,
            string.Join(",", highlightRules.Select(r => r.Pattern)));
        Assert.True(!AutomationTextParser.TryParseHighlightRules("ERROR => red", out _, out _),
            "bad highlight color rejected");
    }

    [Fact]
    public void Automation_Runtime_Responds_Once_And_Bumps_Version()
    {
        Assert.True(AutomationTextParser.TryParseExpectRules(
            "Password: => admin\n!+Switch> => enable", out var expectRules, out _),
            "runtime test expect rules parse");
        Assert.True(AutomationTextParser.TryParseHighlightRules(
            "ERROR|fail => #F85149\n!Switch# => #22D3EE", out var highlightRules, out _),
            "runtime test highlight rules parse");

        var automation = new AutomationRuntime();
        string automationResponse = "";
        automation.SendText = text => automationResponse = text;
        automation.Update(expectRules, highlightRules);
        automation.Feed("User Access Verification\r\nPassword: ");
        Assert.True(automationResponse == "admin\r", $"expect response: {automationResponse}");
        automationResponse = "";
        automation.Feed("Password: ");
        Assert.True(automationResponse.Length == 0, $"expect once: {automationResponse}");
        Assert.True(automation.Highlights.Count == 2, "highlight runtime keeps both rules");
        Assert.True(automation.Highlights[0].Regex.IsMatch("an ERROR occurred") &&
            automation.Highlights[1].Regex.IsMatch("Switch#"), "highlight runtime matches");

        int oldAutomationVersion = automation.Version;
        automation.Update(expectRules, highlightRules);
        Assert.True(automation.Version > oldAutomationVersion,
            $"automation version bumps on rule edit: {oldAutomationVersion} -> {automation.Version}");
    }

    [Fact]
    public void Repeatable_Expect_Consumes_Matched_Text()
    {
        var repeatAutomation = new AutomationRuntime();
        int repeatResponses = 0;
        repeatAutomation.SendText = _ => repeatResponses++;
        repeatAutomation.Update(new[]
        {
            new ExpectRule
            {
                Pattern = "ready",
                IsRegex = false,
                Response = "go",
                Once = false,
                CooldownMs = 0
            }
        }, null);
        repeatAutomation.Feed("device ready\r\n");
        repeatAutomation.Feed("unrelated output");
        Assert.True(repeatResponses == 1, $"expect repeat consumes matched text: {repeatResponses}");
    }

    [Fact]
    public void Expect_Rule_Text_RoundTrips_Flags_And_Delimiters()
    {
        var roundTripRules = new List<ExpectRule>
        {
            new()
            {
                Pattern = "+5V",
                IsRegex = false,
                Response = "ok",
                AppendEnter = false,
                Once = false,
                CooldownMs = 0,
                Enabled = false
            },
            new() { Pattern = "a=>b", IsRegex = true, Response = "c=>d" },
            new() { Pattern = "#", IsRegex = false, Response = "hash" },
            new() { Pattern = "@expect", IsRegex = true, Response = "at" }
        };
        string roundTripText = AutomationTextParser.BuildExpectRules(roundTripRules);
        bool roundTripParsed = AutomationTextParser.TryParseExpectRules(
            roundTripText, out var roundTripResult, out string roundTripError);
        Assert.True(roundTripParsed && roundTripResult.Count == 4 &&
            roundTripResult[0].Pattern == "+5V" &&
            !roundTripResult[0].IsRegex && !roundTripResult[0].Once &&
            !roundTripResult[0].AppendEnter && roundTripResult[0].CooldownMs == 0 &&
            !roundTripResult[0].Enabled &&
            roundTripResult[1].Pattern == "a=>b" && roundTripResult[1].Response == "c=>d" &&
            roundTripResult[2].Pattern == "#" && !roundTripResult[2].IsRegex &&
            roundTripResult[3].Pattern == "@expect",
            roundTripError + "\n" + roundTripText);

        var exactRules = new List<ExpectRule>
        {
            new()
            {
                Pattern = " leading ",
                IsRegex = false,
                Response = " response\nline2 ",
                AppendEnter = false,
                Once = false,
                CooldownMs = 0,
                Enabled = false
            },
            new() { Pattern = "a\\=>b", IsRegex = true, Response = "x" },
            new() { Pattern = " ", IsRegex = false, Response = "space" }
        };
        string exactText = AutomationTextParser.BuildExpectRules(exactRules);
        bool exactParsed = AutomationTextParser.TryParseExpectRules(
            exactText, out var exactResult, out string exactError);
        Assert.True(exactParsed && exactResult.Count == 3 &&
            exactResult[0].Pattern == " leading " &&
            exactResult[0].Response == " response\nline2 " &&
            !exactResult[0].IsRegex && !exactResult[0].Once &&
            !exactResult[0].AppendEnter && exactResult[0].CooldownMs == 0 &&
            !exactResult[0].Enabled &&
            exactResult[1].Pattern == "a\\=>b" &&
            exactResult[2].Pattern == " " && !exactResult[2].IsRegex,
            exactError + "\n" + exactText);
    }

    [Fact]
    public void Highlight_Rule_Text_RoundTrips_Flags_And_Delimiters()
    {
        var roundTripHighlights = new List<HighlightRule>
        {
            new() { Pattern = "#", IsRegex = false, Color = "#F85149", Enabled = false },
            new() { Pattern = "a=>b", IsRegex = true, Color = "#22D3EE" },
            new() { Pattern = "@highlight", IsRegex = true, Color = "#F0B429" }
        };
        string highlightText = AutomationTextParser.BuildHighlightRules(roundTripHighlights);
        bool highlightParsed = AutomationTextParser.TryParseHighlightRules(
            highlightText, out var highlightResult, out string highlightError);
        Assert.True(highlightParsed && highlightResult.Count == 3 &&
            highlightResult[0].Pattern == "#" && !highlightResult[0].IsRegex &&
            !highlightResult[0].Enabled && highlightResult[0].Color == "#F85149" &&
            highlightResult[1].Pattern == "a=>b" &&
            highlightResult[2].Pattern == "@highlight",
            highlightError + "\n" + highlightText);

        var exactHighlights = new List<HighlightRule>
        {
            new() { Pattern = " padded ", IsRegex = false, Color = "#F85149", Enabled = false }
        };
        string exactHighlightText = AutomationTextParser.BuildHighlightRules(exactHighlights);
        bool exactHighlightParsed = AutomationTextParser.TryParseHighlightRules(
            exactHighlightText, out var exactHighlightResult, out string exactHighlightError);
        Assert.True(exactHighlightParsed && exactHighlightResult.Count == 1 &&
            exactHighlightResult[0].Pattern == " padded " &&
            !exactHighlightResult[0].IsRegex &&
            !exactHighlightResult[0].Enabled &&
            exactHighlightResult[0].Color == "#F85149",
            exactHighlightError + "\n" + exactHighlightText);
    }

    [Fact]
    public void Bad_Automation_Options_Are_Rejected()
    {
        Assert.True(!AutomationTextParser.TryParseExpectRules(
            "@expect cooldown=999999\nx => y", out _, out _), "bad expect options rejected");
        Assert.True(!AutomationTextParser.TryParseExpectRules("@expect pattern=unquoted", out _, out _),
            "exact expect requires quoted pattern");
        Assert.True(!AutomationTextParser.TryParseExpectRules("@expect response=\"x\"", out _, out _),
            "exact expect requires pattern");
        Assert.True(!AutomationTextParser.TryParseExpectRules("@expect enabled=false", out _, out _),
            "orphan expect options rejected");
    }

    [Fact]
    public void Invalid_Automation_Regex_Is_Reported()
    {
        var invalidAutomation = new AutomationRuntime();
        invalidAutomation.Update(new[] { new ExpectRule { Pattern = "(", IsRegex = true } }, null);
        Assert.True(invalidAutomation.LastError is not null && !invalidAutomation.HasExpectRules,
            "invalid automation regex reported");
    }

    [Fact]
    public void Automation_Worker_Processes_Queued_Text()
    {
        var postedAutomation = new AutomationRuntime();
        try
        {
            var postedResponse = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            postedAutomation.SendText = text => postedResponse.TrySetResult(text);
            postedAutomation.Update(new[]
            {
                new ExpectRule { Pattern = "Password:", IsRegex = false, Response = "admin", Once = true }
            }, null);
            postedAutomation.Post("Password: ");
            Assert.True(postedResponse.Task.Wait(1000) && postedResponse.Task.Result == "admin\r",
                $"automation worker processes queued text: {postedResponse.Task.Status}");
        }
        finally
        {
            postedAutomation.Dispose();
        }
    }
}

#pragma warning restore xUnit1031
