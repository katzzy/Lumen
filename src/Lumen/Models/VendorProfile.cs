using System.Text.RegularExpressions;

namespace Lumen.Models;

public sealed class VendorProfile
{
    private IReadOnlyList<QuickCommand> _quickCommands = Array.Empty<QuickCommand>();
    private Regex[]? _compiledDetectPatterns;

    public string Id { get; init; } = "generic";
    public string Name { get; init; } = "通用";
    public string Family { get; init; } = "";
    public int DefaultBaud { get; init; } = 9600;
    public string Encoding { get; init; } = "utf-8";
    public string? PagingCommand { get; init; }
    public string? PromptPattern { get; init; }
    public IReadOnlyList<string> DetectPatterns { get; init; } = Array.Empty<string>();
    public string Notes { get; init; } = "";

    /// <summary>
    /// Quick commands of this vendor. Callers get a defensive copy because the
    /// catalog is a shared static list: mutating an element used to change the
    /// vendor defaults for the rest of the process. QuickCommand itself stays
    /// mutable because the session editor binds its fields two-way.
    /// </summary>
    public IReadOnlyList<QuickCommand> QuickCommands
    {
        get => _quickCommands.Select(command => command.Clone()).ToList();
        init => _quickCommands = value ?? Array.Empty<QuickCommand>();
    }

    /// <summary>
    /// Detection patterns compiled once per vendor instead of re-compiling a
    /// Regex on every received chunk. The catalog is static, so the entries are
    /// compiled at most once per process; a benign race only compiles twice.
    /// </summary>
    public IReadOnlyList<Regex> CompiledDetectPatterns
    {
        get
        {
            var compiled = _compiledDetectPatterns;
            if (compiled is not null) return compiled;

            compiled = DetectPatterns
                .Select(pattern => new Regex(
                    pattern,
                    RegexFactory.Options,
                    RegexFactory.RuleTimeout))
                .ToArray();
            _compiledDetectPatterns = compiled;
            return compiled;
        }
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Family) ? Name : $"{Name} {Family}";

    public override string ToString() => DisplayName;
}
