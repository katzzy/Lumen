using System.Text;

namespace Lumen.Terminal;

public sealed class TerminalLine
{
    public Cell[] Cells;
    public bool Wrapped;

    public TerminalLine(int columns)
    {
        Cells = new Cell[columns];
        Array.Fill(Cells, Cell.Empty);
    }

    private TerminalLine(Cell[] cells, bool wrapped)
    {
        Cells = cells;
        Wrapped = wrapped;
    }

    public int Length => Cells.Length;


    public void Clear()
    {
        Array.Fill(Cells, Cell.Empty);
        Wrapped = false;
    }

    public string GetText(int start = 0, int length = -1) =>
        BuildText(start, length, withMap: false).Text;

    /// <summary>
    /// Returns the line text plus a char-index-to-cell-index map for search highlighting.
    /// Wide glyphs occupy two UTF-16 chars in the text but still map to one cell.
    /// </summary>
    public (string Text, int[] CellAtChar) GetTextWithCells(int start = 0, int length = -1)
    {
        var (text, map) = BuildText(start, length, withMap: true);
        return (text, map ?? Array.Empty<int>());
    }

    private (string Text, int[]? CellAtChar) BuildText(int start, int length, bool withMap)
    {
        if (length < 0) length = Cells.Length - start;
        int end = Math.Min(Cells.Length, Math.Max(start, start + length));
        var sb = new StringBuilder(Math.Max(0, end - start));
        var map = withMap ? new List<int>(Math.Max(0, end - start)) : null;
        Span<char> encoded = stackalloc char[2];

        for (int i = Math.Max(0, start); i < end; i++)
        {
            var cell = Cells[i];
            if ((cell.Flags & CellFlags.WideTail) != 0) continue;
            if ((cell.Flags & CellFlags.ReflowPadding) != 0) continue;

            int rune = cell.Rune == 0 ? ' ' : cell.Rune;
            // Encode into the reusable buffer instead of allocating a string per cell.
            int written = 0;
            if (rune > 0 && rune <= 0x10FFFF && (rune < 0xD800 || rune > 0xDFFF) &&
                Rune.TryCreate(rune, out var runeValue) &&
                runeValue.TryEncodeToUtf16(encoded, out written))
            {
                sb.Append(encoded[..written]);
            }
            else
            {
                written = 1;
                sb.Append(' ');
            }

            if (map is not null)
            {
                for (int n = 0; n < written; n++) map.Add(i);
            }

            if (cell.Combining is not null)
            {
                sb.Append(cell.Combining);
                if (map is not null)
                {
                    for (int n = 0; n < cell.Combining.Length; n++) map.Add(i);
                }
            }
        }

        // Both accessors trim trailing spaces only, so a search hit and the
        // rendered text agree on the same string.
        int textLength = sb.Length;
        while (textLength > 0 && sb[textLength - 1] == ' ') textLength--;
        string value = sb.ToString(0, textLength);
        if (map is not null && map.Count > textLength) map.RemoveRange(textLength, map.Count - textLength);
        return (value, map?.ToArray());
    }
}
