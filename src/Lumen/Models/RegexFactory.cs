using System.Text.RegularExpressions;

namespace Lumen.Models;

/// <summary>
/// Single source for the options, timeouts and error text of user-supplied
/// regular expressions. Validation and execution must not disagree: the rules
/// used to be compiled with CultureInvariant for validation and matched with
/// IgnoreCase at runtime, so a pattern could pass validation and behave
/// differently (or not at all) afterwards.
/// </summary>
public static class RegexFactory
{
    /// <summary>Budget for a rule that runs on the automation worker.</summary>
    public static readonly TimeSpan RuleTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>Budget for a highlight match on the render thread.</summary>
    public static readonly TimeSpan HighlightTimeout = TimeSpan.FromMilliseconds(25);

    public const RegexOptions Options =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>
    /// Text used to prove that a pattern can actually run. The second probe is a
    /// backtracking trap, so patterns such as "(a+)+$" are rejected at import
    /// time instead of burning the full timeout on every later chunk.
    /// </summary>
    private static readonly string[] ProbeTexts =
    {
        "lumen-regex-probe 0123456789 abcdef",
        new string('a', 32) + "!"
    };

    /// <summary>
    /// Compiles a pattern with the runtime options and confirms it completes on
    /// the probes, so catastrophic backtracking is rejected at import time
    /// instead of stalling the worker on every later chunk.
    /// </summary>
    public static bool TryCompile(
        string pattern,
        out Regex regex,
        out string error,
        TimeSpan? timeout = null)
    {
        error = "";
        try
        {
            regex = new Regex(pattern, Options, timeout ?? RuleTimeout);
            foreach (var probe in ProbeTexts) _ = regex.Match(probe);
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            regex = null!;
            error = $"正则匹配超时（>{((timeout ?? RuleTimeout).TotalMilliseconds):0} ms）";
            return false;
        }
        catch (Exception ex)
        {
            regex = null!;
            error = ex.Message;
            return false;
        }
    }
}
