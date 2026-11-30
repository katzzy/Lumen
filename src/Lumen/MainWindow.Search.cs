using System.Text;
using System.Windows;
using System.Windows.Input;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow
{
    private void UpdateSearchInput(Workspace tab)
    {
        Query.Tag = tab.Hex ? "Find hexadecimal bytes" : "Find in scrollback";
        Query.Text = tab.Hex ? tab.HexSearchQuery : tab.SearchQuery;
    }

    private void OpenFind()
    {
        SearchPanel.Visibility = Visibility.Visible;
        Query.Focus();
        Query.SelectAll();
    }

    private void FindClose(object sender, RoutedEventArgs e)
    {
        SearchPanel.Visibility = Visibility.Collapsed;
        Console.Focus();
    }

    private async void FindNext(object sender, RoutedEventArgs e) => await Run(() => Find(false));
    private async void FindPrevious(object sender, RoutedEventArgs e) => await Run(() => Find(true));
    private async void QueryKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            FindClose(sender, e);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            bool reverse = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            await Run(() => Find(reverse));
        }
    }

    private async Task Find(bool reverse)
    {
        if (active is not { } tab || Query.Text.Length == 0) return;
        string query = Query.Text;
        if (tab.Hex)
        {
            await FindHex(tab, query, reverse);
            return;
        }
        bool repeat = tab.SearchQuery == query;
        long start = repeat ? tab.SearchRow : Console.Offset;
        int column = repeat ? tab.SearchColumn : SearchEdge(reverse);
        var terminal = tab.Session.Terminal;
        var result = await Task.Run(() => FindText(terminal, query, start, column, reverse));
        if (!ReferenceEquals(active, tab) || Query.Text != query || tab.Hex || tab.Session.Terminal != terminal) return;

        tab.SearchQuery = query;
        tab.SearchRow = result?.Row ?? -1;
        tab.SearchColumn = result?.Begin ?? 0;
        if (result is { } match) Console.Highlight(match.Row, match.Begin, match.End);
        tab.Report(tab.Stamp, result is null ? "No matching output." : null);
    }

    private readonly record struct TextMatch(long Row, int Begin, int End);

    private static TextMatch? FindText(Terminal terminal, string query, long start, int column, bool reverse)
    {
        long first;
        ReadOnlyMemory<Cell>[] lines;
        lock (terminal.Sync)
        {
            lines = new ReadOnlyMemory<Cell>[(int)(terminal.EndRow - terminal.FirstRow)];
            (first, _) = terminal.ReadRows(terminal.FirstRow, lines);
        }
        if (lines.Length == 0) return null;

        var columnByCharacter = new List<int>();
        var text = new StringBuilder();
        long end = first + lines.Length;
        long row = Math.Clamp(start, first, end - 1);
        // Revisit the starting row after wrapping to search the portion skipped on the first visit.
        for (int visited = 0; visited <= lines.Length; visited++)
        {
            columnByCharacter.Clear();
            text.Clear();
            var cells = lines[(int)(row - first)].Span;
            for (int cell = 0; cell < cells.Length; cell++)
            {
                string characters = cells[cell].Text ?? " ";
                text.Append(characters);
                for (int i = 0; i < characters.Length; i++) columnByCharacter.Add(cell);
            }

            var line = text.ToString().AsSpan().TrimEnd();
            int boundary = visited == 0 ? column : SearchEdge(reverse);
            int match = reverse
                ? FindBackward(line, query, columnByCharacter, boundary)
                : FindForward(line, query, columnByCharacter, boundary);
            if (match >= 0)
                return new(row, columnByCharacter[match], columnByCharacter[match + query.Length - 1]);

            row += reverse ? -1 : 1;
            if (row < first) row = end - 1;
            else if (row >= end) row = first;
        }
        return null;
    }

    private async Task FindHex(Workspace tab, string query, bool reverse)
    {
        byte[] needle = TerminalInput.ParseHex(query);
        var session = tab.Session;
        int width = Console.HexColumns;
        bool repeat = tab.HexSearchQuery == query && tab.HexSearchStart >= 0;
        long start = repeat ? tab.HexSearchStart : (Console.Offset + (reverse ? Console.VisibleRows : 0)) * width;
        long match = await Task.Run(() =>
        {
            if (needle.Length == 0) return -1L;
            var (offset, bytes) = session.RecentBytes();
            var data = bytes.AsSpan();
            long next = start - offset + (repeat && !reverse ? 1 : 0);
            int from = (int)Math.Clamp(next, 0, bytes.Length);
            // Reverse search may match a sequence starting before the boundary and ending after it.
            int limit = (int)Math.Clamp(next + needle.Length - 1L, 0, bytes.Length);
            int found = reverse ? data[..limit].LastIndexOf(needle) : data[from..].IndexOf(needle);
            if (found >= 0) return offset + found + (reverse ? 0 : from);
            found = reverse ? data.LastIndexOf(needle) : data.IndexOf(needle);
            return found < 0 ? -1 : offset + found;
        });
        if (!ReferenceEquals(active, tab) || Query.Text != query || !tab.Hex || tab.Session != session) return;
        bool selected = match >= 0 && Console.HighlightHex(match, needle.Length);
        tab.HexSearchQuery = query;
        tab.HexSearchStart = selected ? match : -1;
        tab.Report(tab.Stamp, selected ? null : "No matching output.");
    }

    private static int SearchEdge(bool reverse) => reverse ? int.MaxValue : -1;

    private static int FindForward(ReadOnlySpan<char> line, string query, List<int> map, int column)
    {
        int start = 0;
        while (start < line.Length && map[start] <= column) start++;
        int match = line[start..].IndexOf(query, StringComparison.OrdinalIgnoreCase);
        return match >= 0 ? start + match : -1;
    }

    private static int FindBackward(ReadOnlySpan<char> line, string query, List<int> map, int column)
    {
        int next = line.LastIndexOf(query, StringComparison.OrdinalIgnoreCase);
        while (next >= 0 && map[next] >= column)
            next = next == 0 ? -1 : line[..(next + query.Length - 1)].LastIndexOf(query, StringComparison.OrdinalIgnoreCase);
        return next;
    }
}
