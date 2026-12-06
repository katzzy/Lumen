using System.Text;

namespace Lumen.Core;

public readonly record struct CellStyle(int Foreground = -1, int Background = -1, bool Bold = false,
    bool Underline = false, bool Inverse = false);
public readonly record struct Cell(string? Text, CellStyle Style)
{
    public const string Continuation = "";
}

public sealed class Terminal : IDisposable
{
    private readonly GhosttyTerminal backend;
    public object Sync { get; } = new();
    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public bool ApplicationCursor { get { lock (Sync) return backend.Mode(1); } }
    public bool BracketedPaste { get { lock (Sync) return backend.Mode(2004); } }
    public bool CursorVisible { get { lock (Sync) return backend.CursorVisible; } }
    public int CursorX { get { lock (Sync) return backend.CursorX; } }
    public int CursorY { get { lock (Sync) return backend.CursorY; } }
    public long FirstRow { get { lock (Sync) return backend.FirstRow; } }
    public long EndRow { get { lock (Sync) return backend.EndRow; } }
    public long ScreenRow { get { lock (Sync) return EndRow - Rows; } }
    public event Action<string>? Reply;

    public Terminal(int columns, int rows, int historyLimit, string encoding)
    {
        backend = new GhosttyTerminal(columns, rows, historyLimit, encoding, value => Reply?.Invoke(value));
        Columns = columns;
        Rows = rows;
    }

    public void SetEncoding(string encoding)
    {
        lock (Sync) backend.SetEncoding(encoding);
    }

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        lock (Sync) backend.Feed(bytes);
    }

    public void Resize(int columns, int rows)
    {
        lock (Sync)
        {
            if (columns == Columns && rows == Rows) return;
            backend.Resize(columns, rows);
            Columns = columns;
            Rows = rows;
        }
    }

    public Cell[] At(long row)
    {
        lock (Sync)
        {
            if (row < FirstRow || row >= EndRow) return [];
            return Snapshot(row, 1).Lines[0];
        }
    }

    public (long First, int Count) ReadRows(long start, Span<ReadOnlyMemory<Cell>> rows)
    {
        lock (Sync) return backend.ReadRows(start, rows);
    }

    public (long First, Cell[][] Lines) Snapshot(long start, int count)
    {
        lock (Sync)
        {
            start = Math.Clamp(start, FirstRow, EndRow);
            var rows = new ReadOnlyMemory<Cell>[checked((int)Math.Min(EndRow - start, count))];
            backend.ReadRows(start, rows);
            return (start, Array.ConvertAll(rows, static row => row.ToArray()));
        }
    }

    public static string Text(ReadOnlySpan<Cell> row, int start = 0, int end = int.MaxValue)
    {
        var output = new StringBuilder();
        for (int i = Math.Max(0, start); i < Math.Min(end, row.Length); i++)
            output.Append(row[i].Text ?? " ");
        return output.ToString().TrimEnd(' ');
    }

    public string Copy(long first, int firstColumn, long last, int lastColumn)
    {
        lock (Sync)
        {
            var output = new StringBuilder();
            long from = Math.Max(first, FirstRow);
            int count = checked((int)Math.Max(0, Math.Min(last, EndRow - 1) - from + 1));
            var captured = new ReadOnlyMemory<Cell>[count];
            backend.ReadRows(from, captured);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) output.AppendLine();
                long row = from + i;
                output.Append(Text(captured[i].Span, row == first ? firstColumn : 0, row == last ? lastColumn + 1 : int.MaxValue));
            }
            return output.ToString();
        }
    }

    public void Dispose()
    {
        lock (Sync) backend.Dispose();
    }
}
