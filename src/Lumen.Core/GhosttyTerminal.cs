using System.Runtime.InteropServices;
using System.Text;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]

namespace Lumen.Core;

internal sealed unsafe class GhosttyTerminal : IDisposable
{
    private const string Library = "ghostty-vt.dll";
    private const int NoValue = -4;
    private const int OutOfSpace = -3;
    private const int PrimaryScreen = 0;
    private const int ScreenPoint = 2;
    private const int ScrollToRow = 3;
    private const int ScrollToBottom = 1;
    private static readonly CellStyle DefaultStyle = new(-1, -1);
    private static readonly string[] Ascii = Enumerable.Range(0, 128).Select(c => ((char)c).ToString()).ToArray();
    private readonly WriteReply writeReply;
    private readonly int historyLimit;
    private nint terminal, renderState, rowIterator, cells, historyAnchor;
    private long rowOrigin, anchorRow, previousPrimaryEnd;
    private Cell[][] viewport = [];
    private Cell[] scratchRow = [], emptyRow = [];
    private readonly Dictionary<RowId, Cell[]> capturedRows = new();
    private Decoder? decoder;
    private Encoder? encoder;
    private bool refreshAll = true;
    private int columns, rows;

    internal GhosttyTerminal(int columns, int rows, int history, string encoding, Action<string> reply)
    {
        historyLimit = history;
        if (history < 0) throw new ArgumentOutOfRangeException(nameof(history));
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Lumen includes the Windows x64 build of libghostty-vt.");
        writeReply = (_, _, data, length) => reply(Encoding.UTF8.GetString(new ReadOnlySpan<byte>(data, checked((int)length))));
        try
        {
            Check(ghostty_terminal_new(0, out terminal, checked((ushort)columns), checked((ushort)rows)));
            Check(ghostty_render_state_new(0, out renderState));
            Check(ghostty_render_state_row_iterator_new(0, out rowIterator));
            Check(ghostty_render_state_row_cells_new(0, out cells));
            nuint byteLimit = history == 0 ? 0 : nuint.MaxValue;
            nuint lineLimit = checked((nuint)history);
            Check(ghostty_terminal_set(terminal, TerminalOption.ScrollbackMaxBytes, &byteLimit));
            Check(ghostty_terminal_set(terminal, TerminalOption.ScrollbackMaxLines, &lineLimit));
            Check(ghostty_terminal_set(terminal, TerminalOption.WritePty, (void*)Marshal.GetFunctionPointerForDelegate(writeReply)));
            this.columns = columns;
            this.rows = rows;
            SetDecoder(encoding);
            UpdateHistoryAnchor();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal long FirstRow
    {
        get
        {
            long total = checked((long)GetScrollbar().Total);
            return CurrentOrigin + Math.Max(0, total - rows - historyLimit);
        }
    }

    internal long EndRow => CurrentOrigin + checked((long)GetScrollbar().Total);
    private long CurrentOrigin => IsPrimary ? rowOrigin : 0;
    private bool IsPrimary
    {
        get
        {
            int screen;
            Check(ghostty_terminal_get(Handle, TerminalData.ActiveScreen, &screen));
            return screen == PrimaryScreen;
        }
    }

    private nint Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(terminal == 0, this);
            return terminal;
        }
    }
    internal int CursorX => ReadCursor(TerminalData.CursorX);
    internal int CursorY => ReadCursor(TerminalData.CursorY);
    internal bool CursorVisible
    {
        get
        {
            byte value;
            Check(ghostty_terminal_get(Handle, TerminalData.CursorVisible, &value));
            return value != 0;
        }
    }

    internal bool Mode(ushort mode)
    {
        ModeConfig config = new() { Mode = mode };
        Check(ghostty_terminal_get(Handle, TerminalData.Mode, &config));
        return config.Value != 0;
    }

    internal void SetEncoding(string encoding)
    {
        SetDecoder(encoding);
        // Cancel a partial sequence and leave alternate screens before resetting the live modes.
        Write("\u0018\u001b[?1049l\u001b[?1047l\u001b[?47l"u8);
        int x = CursorX, y = CursorY;
        Write("\u001b[!p\u001b[0m\u001b[?1;6;2004;2026l\u001b[4l\u001b[?7;25h\u001b(B\u001b)B\u000f\u001b[r"u8);
        Write(Encoding.ASCII.GetBytes($"\u001b[{y + 1};{x + 1}H"));
        UpdateHistoryAnchor();
        refreshAll = true;
    }

    private void SetDecoder(string encoding)
    {
        Encoding source = TerminalEncoding.Get(encoding);
        decoder = source.CodePage == Encoding.UTF8.CodePage ? null : source.GetDecoder();
        encoder = decoder is null ? null : Encoding.UTF8.GetEncoder();
    }

    internal void Feed(ReadOnlySpan<byte> bytes)
    {
        if (decoder is null)
        {
            Write(bytes);
            UpdateHistoryAnchor();
            return;
        }

        Span<char> chars = stackalloc char[2048];
        Span<byte> utf8 = stackalloc byte[6144];
        while (!bytes.IsEmpty)
        {
            decoder.Convert(bytes, chars, false, out int read, out int written, out _);
            int encoded = encoder!.GetBytes(chars[..written], utf8, flush: false);
            Write(utf8[..encoded]);
            bytes = bytes[read..];
        }
        UpdateHistoryAnchor();
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        fixed (byte* data = bytes)
            ghostty_terminal_vt_write(Handle, data, (nuint)bytes.Length);
    }

    private void UpdateHistoryAnchor()
    {
        if (!IsPrimary) return;
        long total = checked((long)GetScrollbar().Total);
        // Native history is pruned in pages. A tracked row tells us how many
        // leading rows vanished, even when the total size stayed constant.
        if (historyAnchor != 0)
        {
            int status = ghostty_tracked_grid_ref_point(historyAnchor, ScreenPoint, out PointCoordinate point);
            if (status == NoValue)
                rowOrigin = previousPrimaryEnd;
            else
            {
                Check(status);
                rowOrigin = Math.Max(rowOrigin, anchorRow - point.Y);
            }
        }
        long screen = Math.Max(0, total - rows);
        Point activeTop = new() { Tag = ScreenPoint, Y = checked((uint)screen) };
        if (historyAnchor == 0)
            Check(ghostty_terminal_grid_ref_track(Handle, activeTop, out historyAnchor));
        else
            Check(ghostty_tracked_grid_ref_set(historyAnchor, Handle, activeTop));
        anchorRow = rowOrigin + screen;
        previousPrimaryEnd = rowOrigin + total;
    }

    internal void Resize(int newColumns, int newRows)
    {
        Check(ghostty_terminal_resize(Handle, checked((ushort)newColumns), checked((ushort)newRows), 0, 0));
        columns = newColumns;
        rows = newRows;
        UpdateHistoryAnchor();
        capturedRows.Clear();
        scratchRow = [];
        refreshAll = true;
    }

    internal (long First, int Count) ReadRows(long first, Span<ReadOnlyMemory<Cell>> result)
    {
        Scrollbar state = GetScrollbar();
        long total = checked((long)state.Total);
        long origin = CurrentOrigin;
        first = Math.Clamp(first, origin + Math.Max(0, total - rows - historyLimit), origin + total);
        long relative = first - origin;
        int remaining = (int)Math.Min(total - relative, result.Length);
        int written = 0;
        while (written < remaining)
        {
            long bottom = Math.Max(0, total - rows);
            ulong target = (ulong)Math.Min(relative + written, bottom);
            if (state.Offset != target)
            {
                ghostty_terminal_scroll_viewport(terminal, new ScrollViewport { Tag = target == (ulong)bottom ? ScrollToBottom : ScrollToRow, Row = target });
                state = GetScrollbar();
                refreshAll = true;
            }

            UpdateViewport();
            int startInViewport = checked((int)(relative + written - (long)state.Offset));
            int count = Math.Min(rows - startInViewport, remaining - written);
            if (count <= 0) throw new InvalidOperationException("Ghostty viewport did not reach the requested row.");
            for (int i = 0; i < count; i++)
                result[written + i] = viewport[startInViewport + i];
            written += count;
        }
        return (first, written);
    }

    private void UpdateViewport()
    {
        Check(ghostty_render_state_update(renderState, Handle));
        if (viewport.Length != rows)
        {
            viewport = new Cell[rows][];
            refreshAll = true;
        }

        fixed (nint* iterator = &rowIterator)
            Check(ghostty_render_state_get(renderState, RenderData.RowIterator, iterator));
        if (capturedRows.Count > rows * 4) capturedRows.Clear();
        if (refreshAll)
        {
            int y = 0;
            while (ghostty_render_state_row_iterator_next(rowIterator) != 0)
                viewport[y++] = ReadRow();
        }
        else
        {
            while (ghostty_render_state_row_iterator_next_dirty(rowIterator, out ushort y) != 0)
                viewport[y] = ReadRow();
        }
        Check(ghostty_render_state_clean(renderState));
        refreshAll = false;
    }

    private Cell[] ReadRow()
    {
        RowId id;
        Check(ghostty_render_state_row_get(rowIterator, RowData.Id, &id));
        CellsView raw;
        Check(ghostty_render_state_row_get(rowIterator, RowData.RawCells, &raw));
        if (raw.Length != (nuint)columns)
            throw new InvalidOperationException("Ghostty returned an unexpected terminal row width.");
        if (scratchRow.Length != columns)
        {
            scratchRow = new Cell[columns];
            emptyRow = new Cell[columns];
            Array.Fill(emptyRow, new Cell(null, DefaultStyle));
        }
        Span<byte> scratch = stackalloc byte[64];
        bool iteratorReady = false;
        for (int x = 0; x < columns; x++)
        {
            ulong cell = raw.Pointer[x];
            uint codepoint;
            int wide, tag;
            byte styled;
            Check(ghostty_cell_get(cell, CellData.Codepoint, &codepoint));
            Check(ghostty_cell_get(cell, CellData.Wide, &wide));
            Check(ghostty_cell_get(cell, CellData.ContentTag, &tag));
            Check(ghostty_cell_get(cell, CellData.HasStyling, &styled));

            CellStyle style = DefaultStyle;
            string? text = wide is 2 or 3 ? Cell.Continuation : codepoint switch
            {
                0 => null,
                < 128 => Ascii[codepoint],
                _ => new Rune(checked((int)codepoint)).ToString()
            };
            if (styled != 0 || tag != 0)
            {
                if (!iteratorReady)
                {
                    fixed (nint* rowCells = &cells)
                        Check(ghostty_render_state_row_get(rowIterator, RowData.Cells, rowCells));
                    iteratorReady = true;
                }
                Check(ghostty_render_state_row_cells_select(cells, checked((ushort)x)));
                if (tag == 1 && wide is not (2 or 3)) text = ReadGrapheme(scratch);
                if (styled != 0 || tag is 2 or 3)
                    style = ReadStyle(ref text);
            }
            scratchRow[x] = new Cell(text, style);
        }
        if (capturedRows.TryGetValue(id, out Cell[]? previous) && scratchRow.AsSpan().SequenceEqual(previous))
            return previous;
        return capturedRows[id] = scratchRow.AsSpan().SequenceEqual(emptyRow) ? emptyRow : (Cell[])scratchRow.Clone();
    }

    private string ReadGrapheme(Span<byte> scratch)
    {
        fixed (byte* ptr = scratch)
        {
            Buffer buffer = new() { Pointer = ptr, Capacity = (nuint)scratch.Length };
            int status = ghostty_render_state_row_cells_get(cells, RowCellData.GraphemesUtf8, &buffer);
            if (status != OutOfSpace)
            {
                Check(status);
                return Encoding.UTF8.GetString(scratch[..checked((int)buffer.Length)]);
            }
            var bytes = new byte[checked((int)buffer.Length)];
            fixed (byte* large = bytes)
            {
                buffer = new() { Pointer = large, Capacity = (nuint)bytes.Length };
                Check(ghostty_render_state_row_cells_get(cells, RowCellData.GraphemesUtf8, &buffer));
                return Encoding.UTF8.GetString(bytes.AsSpan(0, checked((int)buffer.Length)));
            }
        }
    }

    private CellStyle ReadStyle(ref string? text)
    {
        NativeStyle style;
        Check(ghostty_render_state_row_cells_get(cells, RowCellData.Style, &style));
        if ((style.Flags & 32) != 0) text = null;
        int background = style.Background.Value;
        if (background == -1)
        {
            Rgb rgb;
            int status = ghostty_render_state_row_cells_get(cells, RowCellData.Background, &rgb);
            if (status != NoValue)
            {
                Check(status);
                background = 0x1000000 | rgb.Red << 16 | rgb.Green << 8 | rgb.Blue;
            }
        }
        return new CellStyle(style.Foreground.Value, background, (style.Flags & 1) != 0,
            (style.Flags & 0x700) != 0, (style.Flags & 16) != 0);
    }

    private ushort ReadCursor(TerminalData data)
    {
        ushort value;
        Check(ghostty_terminal_get(Handle, data, &value));
        return value;
    }

    private Scrollbar GetScrollbar()
    {
        Scrollbar value;
        Check(ghostty_terminal_get(Handle, TerminalData.Scrollbar, &value));
        return value;
    }

    private static void Check(int result)
    {
        if (result != 0) throw new InvalidOperationException($"libghostty-vt returned {result}.");
    }

    public void Dispose()
    {
        if (historyAnchor != 0) ghostty_tracked_grid_ref_free(historyAnchor);
        historyAnchor = 0;
        if (cells != 0) ghostty_render_state_row_cells_free(cells);
        if (rowIterator != 0) ghostty_render_state_row_iterator_free(rowIterator);
        if (renderState != 0) ghostty_render_state_free(renderState);
        if (terminal != 0) ghostty_terminal_free(terminal);
        cells = rowIterator = renderState = terminal = 0;
        capturedRows.Clear();
        viewport = [];
        scratchRow = emptyRow = [];
        GC.KeepAlive(writeReply);
        GC.SuppressFinalize(this);
    }

    ~GhosttyTerminal() => Dispose();

    private enum TerminalOption { WritePty = 2, ScrollbackMaxBytes = 28, ScrollbackMaxLines = 29 }
    private enum TerminalData { CursorX = 3, CursorY = 4, ActiveScreen = 6, CursorVisible = 7, Scrollbar = 9, Mode = 37 }
    private enum RenderData { RowIterator = 4 }
    private enum RowData { Cells = 3, RawCells = 5, Id = 7 }
    private enum CellData { Codepoint = 1, ContentTag = 2, Wide = 3, HasStyling = 5 }
    private enum RowCellData { Style = 2, Background = 5, GraphemesUtf8 = 9 }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct RowId(ulong High, ulong Low);

    [StructLayout(LayoutKind.Explicit, Size = 8)]
    private struct PointCoordinate
    {
        [FieldOffset(4)] public uint Y;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Point
    {
        [FieldOffset(0)] public int Tag;
        [FieldOffset(12)] public uint Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Scrollbar { public ulong Total, Offset, Length; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct ScrollViewport
    {
        [FieldOffset(0)] public int Tag;
        [FieldOffset(8)] public ulong Row;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModeConfig { public ushort Mode; public byte Value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Buffer { public byte* Pointer; public nuint Capacity, Length; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CellsView { public ulong* Pointer; public nuint Length; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rgb { public byte Red, Green, Blue; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StyleColor
    {
        public byte Tag, Red, Green, Blue;
        internal readonly int Value => Tag switch
        {
            1 => Red,
            2 => 0x1000000 | Red << 16 | Green << 8 | Blue,
            _ => -1
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeStyle
    {
        public StyleColor Foreground, Background, Underline;
        public ushort Flags, Reserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void WriteReply(nint terminal, nint userdata, byte* data, nuint length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_terminal_new(nint allocator, out nint terminal, ushort cols, ushort rows);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void ghostty_terminal_free(nint terminal);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_terminal_grid_ref_track(nint terminal, Point point, out nint reference);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_tracked_grid_ref_set(nint reference, nint terminal, Point point);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_tracked_grid_ref_point(nint reference, int tag, out PointCoordinate point);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void ghostty_tracked_grid_ref_free(nint reference);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void ghostty_terminal_vt_write(nint terminal, byte* data, nuint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_terminal_resize(nint terminal, ushort cols, ushort rows, uint cellWidth, uint cellHeight);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void ghostty_terminal_scroll_viewport(nint terminal, ScrollViewport viewport);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_terminal_get(nint terminal, TerminalData data, void* value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_terminal_set(nint terminal, TerminalOption option, void* value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_new(nint allocator, out nint state);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void ghostty_render_state_free(nint state);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_update(nint state, nint terminal);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_clean(nint state);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_get(nint state, RenderData data, void* value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_row_iterator_new(nint allocator, out nint iterator);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void ghostty_render_state_row_iterator_free(nint iterator);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern byte ghostty_render_state_row_iterator_next(nint iterator);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern byte ghostty_render_state_row_iterator_next_dirty(nint iterator, out ushort y);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_row_get(nint iterator, RowData data, void* value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_row_cells_new(nint allocator, out nint cells);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void ghostty_render_state_row_cells_free(nint cells);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_row_cells_get(nint cells, RowCellData data, void* value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_render_state_row_cells_select(nint cells, ushort x);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int ghostty_cell_get(ulong cell, CellData data, void* value);
}
