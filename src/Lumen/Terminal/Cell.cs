namespace Lumen.Terminal;

[Flags]
public enum CellFlags : ushort
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    Underline = 1 << 3,
    Blink = 1 << 4,
    Reverse = 1 << 5,
    Hidden = 1 << 6,
    Strike = 1 << 7,
    Wide = 1 << 8,
    WideTail = 1 << 9,
    /// <summary>
    /// A blank inserted only because a double-width glyph could not straddle the
    /// right edge. It is dropped on the next reflow instead of becoming a space.
    /// </summary>
    ReflowPadding = 1 << 10
}

public struct Cell
{
    public int Rune;
    public uint Fg;
    public uint Bg;
    public CellFlags Flags;
    public string? Combining;

    public static Cell Empty => new() { Rune = ' ', Fg = 0, Bg = 0, Flags = CellFlags.None };

    public readonly Cell WithRune(int rune) => new()
    {
        Rune = rune,
        Fg = Fg,
        Bg = Bg,
        Flags = Flags,
        Combining = Combining
    };
}
