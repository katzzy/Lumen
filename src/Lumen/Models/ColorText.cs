namespace Lumen.Models;

/// <summary>Single validator for the #RRGGBB colours stored in rule text and JSON.</summary>
public static class ColorText
{
    public static bool IsHexColor(string? color) =>
        color is { Length: 7 } && color[0] == '#' && color[1..].All(Uri.IsHexDigit);
}
