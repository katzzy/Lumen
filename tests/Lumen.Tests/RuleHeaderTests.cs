using Lumen.Models;
using Xunit;

namespace Lumen.Tests;

/// <summary>
/// The generated rule-file headers must explain how matching works (AR-04): regex,
/// case-insensitive by default, and the two-line form for rules with options.
/// </summary>
public sealed class RuleHeaderTests
{
    [Fact]
    public void Expect_Header_Documents_Case_Sensitivity_And_Two_Line_Form()
    {
        string header = AutomationTextParser.BuildExpectRules(Array.Empty<ExpectRule>());

        Assert.Contains("忽略大小写", header);
        Assert.Contains("(?-i)", header);
        Assert.Contains("@expect cooldown=5", header);

        // The header must stay valid input: it parses back to no rules.
        Assert.True(AutomationTextParser.TryParseExpectRules(header, out var rules, out string error), error);
        Assert.Empty(rules);
    }

    [Fact]
    public void Highlight_Header_Documents_Case_Sensitivity_And_Two_Line_Form()
    {
        string header = AutomationTextParser.BuildHighlightRules(Array.Empty<HighlightRule>());

        Assert.Contains("忽略大小写", header);
        Assert.Contains("(?-i)", header);
        Assert.Contains("@highlight enabled=false", header);

        Assert.True(
            AutomationTextParser.TryParseHighlightRules(header, out var rules, out string error), error);
        Assert.Empty(rules);
    }
}
