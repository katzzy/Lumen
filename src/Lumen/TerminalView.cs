using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using Lumen.Core;

namespace Lumen;

public sealed class TerminalView : FrameworkElement
{
    private const double Padding = 16, ScrollWidth = 10, FontSize = 14.5, CellHeight = 23;
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");
    private static readonly Typeface Normal = new(new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI, SimSun"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface Bold = new(Normal.FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private readonly Brush Background = ThemeBrush("Surface", 0x101014);
    private readonly Brush Selection = ThemeBrush("TerminalSelection", 0x4c3a28);
    private readonly Brush Foreground = ThemeBrush("Ink", 0xf4f0ea);
    private readonly Brush Muted = ThemeBrush("Muted", 0x948e86);
    private readonly Brush FocusBrush = ThemeBrush("Accent", 0xe9b87c);
    private readonly Pen CursorPen;
    private static readonly int[] Palette = [0x1a1f29, 0xf4808a, 0x80d7aa, 0xe8c579, 0x8cacf9, 0xdca0ef,
        0x71d9dd, 0xe1e9f4, 0x75829a, 0xff9fa8, 0x9ee8be, 0xffdd9d, 0xa4bdff, 0xe9baf5, 0x97f0ed, 0xffffff];
    private readonly Dictionary<int, Brush> colors = new();
    private readonly Dictionary<(string, Brush, bool, bool), FormattedText> labels = new();
    private sealed record RowDrawing(ReadOnlyMemory<Cell> Cells, DrawingGroup Background, DrawingGroup Text);
    private RowDrawing?[] rowDrawings = new RowDrawing?[1];
    private ReadOnlyMemory<Cell>[] visibleRows = new ReadOnlyMemory<Cell>[1];
    private TranslateTransform[] rowPositions = [RowPosition(0)];
    private (long Row, int Column)? anchor, caret;
    private Session? session;
    private long offset, drawnOffset;
    private bool hex;
    private int rows = 1, columns = 1;
    private double cellWidth = 8, pixelsPerDip = 1;
    private long revision = -1;
    private (Regex Match, Brush Brush)[] rules = [];
    private byte[] hexBytes = [];
    private long hexOffset;
    private (long Start, long End)? hexMatch;
    private (string Label, string Input, int Cursor, bool Bottom)? prompt;
    public bool Following { get; private set; } = true;
    public bool HasSelection => hexMatch is { } match
        ? session?.ContainsRecentRange(match.Start, match.End) == true
        : anchor.HasValue && caret.HasValue;
    public long Offset => offset;
    public int VisibleRows => rows;
    public long DrawnRevision { get; private set; } = -1;

    public TerminalView()
    {
        CursorPen = new Pen(FocusBrush, 1.4);
        Focusable = true;
        ClipToBounds = true;
        InputMethod.SetIsInputMethodEnabled(this, true);
        IsKeyboardFocusWithinChanged += (_, _) => InvalidateVisual();
    }

    public void Bind(Session next, bool showHex, HighlightRule[]? highlights, long? viewOffset)
    {
        session = next;
        hex = showHex;
        rules = (highlights ?? []).Select(rule => (rule.CreateMatcher(),
            BrushFor((Color)ColorConverter.ConvertFromString(rule.Color)))).ToArray();
        anchor = caret = null;
        hexMatch = null;
        Following = !viewOffset.HasValue;
        offset = viewOffset ?? 0;
        revision = -1;
        Array.Clear(rowDrawings);
        Array.Clear(visibleRows);
        Resize();
    }

    public (long First, long Last) Bounds()
    {
        if (session is null) return (0, 0);
        if (hex)
        {
            long first = hexOffset / BytesPerRow;
            long end = (hexOffset + hexBytes.Length + BytesPerRow - 1) / BytesPerRow;
            return (first, Math.Max(first, end - rows));
        }
        lock (session.Terminal.Sync)
            return (session.Terminal.FirstRow, Math.Max(session.Terminal.FirstRow, session.Terminal.EndRow - rows));
    }

    public bool UpdateViewport(bool force = false)
    {
        if (session is null) return false;
        long latest = session.Revision;
        if (!force && latest == revision) return false;
        revision = latest;
        if (hex)
        {
            (hexOffset, hexBytes) = session.RecentBytes();
            if (hexMatch is { } match && match.Start < hexOffset) hexMatch = null;
        }
        var (first, last) = Bounds();
        offset = Following ? last : Math.Clamp(offset, first, last);
        InvalidateVisual();
        return true;
    }

    public void ScrollTo(long row)
    {
        var (first, last) = Bounds();
        offset = Math.Clamp(row, first, last);
        Following = offset == last;
        InvalidateVisual();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Highlight(long row, int start, int end)
    {
        anchor = (row, start);
        caret = (row, end);
        ScrollTo(row - rows / 2);
    }

    public bool HighlightHex(long start, int length)
    {
        if (!hex || session is null || length <= 0) return false;
        UpdateViewport(force: true);
        long end = start + length;
        if (start < hexOffset || end > hexOffset + hexBytes.Length || !session.ContainsRecentRange(start, end)) return false;
        hexMatch = (start, end);
        anchor = caret = null;
        ScrollTo(start / BytesPerRow - rows / 2);
        return true;
    }

    public void SelectVisible()
    {
        hexMatch = null;
        anchor = (offset, 0);
        caret = (offset + rows - 1, columns - 1);
        InvalidateVisual();
    }

    public string SelectedText(bool visibleWhenEmpty = false)
    {
        if (session is null) return "";
        if (hexMatch is { } match)
        {
            if (session.ContainsRecentRange(match.Start, match.End))
            {
                int start = (int)(match.Start - hexOffset);
                int end = (int)(match.End - hexOffset);
                var selected = new StringBuilder();
                for (int i = start; i < end; i++)
                {
                    if (i > start) selected.Append(' ');
                    selected.Append(hexBytes[i].ToString("X2"));
                }
                return selected.ToString();
            }
            if (!visibleWhenEmpty) return "";
        }
        else if (!HasSelection && !visibleWhenEmpty) return "";

        var (first, last) = OrderedSelection();
        if (hex)
        {
            var text = new StringBuilder();
            for (long row = Math.Max(first.Row, hexOffset / BytesPerRow);
                 row <= Math.Min(last.Row, (hexOffset + hexBytes.Length) / BytesPerRow); row++)
            {
                if (text.Length > 0) text.AppendLine();
                string line = HexLine(row);
                int start = row == first.Row ? first.Column : 0;
                int end = row == last.Row ? last.Column + 1 : line.Length;
                if (start < line.Length) text.Append(line.AsSpan(start, Math.Max(0, Math.Min(end, line.Length) - start)));
            }
            return text.ToString();
        }
        return session.Terminal.Copy(first.Row, first.Column, last.Row, last.Column);
    }

    private ((long Row, int Column) First, (long Row, int Column) Last) OrderedSelection()
    {
        var start = anchor ?? (offset, 0);
        var end = caret ?? (offset + rows - 1, columns - 1);
        return start.CompareTo(end) <= 0 ? (start, end) : (end, start);
    }

    public void MoveSelection(Key key)
    {
        hexMatch = null;
        anchor ??= (offset, 0);
        var end = caret ?? anchor.Value;
        end = key switch
        {
            Key.Up => (end.Row - 1, end.Column),
            Key.Down => (end.Row + 1, end.Column),
            Key.Left => (end.Row, Math.Max(0, end.Column - 1)),
            Key.Right => (end.Row, Math.Min(columns - 1, end.Column + 1)),
            Key.Home => (end.Row, 0),
            Key.End => (end.Row, columns - 1),
            _ => end
        };
        var (first, last) = Bounds();
        caret = (Math.Clamp(end.Row, first, last + rows - 1), end.Column);
        if (caret.Value.Row < offset) ScrollTo(caret.Value.Row);
        else if (caret.Value.Row >= offset + rows) ScrollTo(caret.Value.Row - rows + 1);
        InvalidateVisual();
    }

    public event EventHandler? ViewportChanged;
    protected override AutomationPeer OnCreateAutomationPeer() => new TerminalPeer(this);
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Resize();
    }
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Resize();
    }

    private void Resize()
    {
        int oldHexWidth = BytesPerRow;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        bool dpiChanged = dpi != pixelsPerDip;
        if (dpiChanged) { pixelsPerDip = dpi; labels.Clear(); }
        cellWidth = Label("M", Foreground, false, false).WidthIncludingTrailingWhitespace;
        int visibleColumns = Math.Clamp((int)((ActualWidth - Padding * 2 - ScrollWidth) / cellWidth), 1, 400);
        int newRows = Math.Clamp((int)((ActualHeight - Padding * 2) / CellHeight), 1, 150);
        if (newRows != rows)
        {
            rowDrawings = new RowDrawing?[newRows];
            visibleRows = new ReadOnlyMemory<Cell>[newRows];
            rowPositions = Enumerable.Range(0, newRows).Select(RowPosition).ToArray();
        }
        else if (dpiChanged || visibleColumns != columns) Array.Clear(rowDrawings);
        columns = visibleColumns;
        rows = newRows;
        session?.ResizeTerminal(columns, rows);
        UpdateViewport(force: true);
        if (hex && BytesPerRow != oldHexWidth && hexMatch is { } match)
            ScrollTo(match.Start / BytesPerRow - rows / 2);
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var bounds = new Rect(RenderSize);
        context.DrawRectangle(Background, null, bounds);
        context.PushClip(new RectangleGeometry(new Rect(Padding, 0, Math.Max(0, ActualWidth - Padding - ScrollWidth), ActualHeight)));
        drawnOffset = offset;
        if (session is not null)
        {
            var selected = OrderedSelection();
            if (hex)
            {
                if (hexMatch is { } candidate && !session.ContainsRecentRange(candidate.Start, candidate.End))
                    hexMatch = null;
                for (int i = 0; i < rows; i++)
                {
                    string text = HexLine(offset + i);
                    if (hexMatch is { } match)
                    {
                        long rowStart = (offset + i) * BytesPerRow;
                        long start = Math.Max(rowStart, match.Start);
                        long end = Math.Min(rowStart + BytesPerRow, match.End);
                        if (end > start)
                        {
                            int header = rowStart <= uint.MaxValue ? 10 : rowStart.ToString("X8").Length + 2;
                            int column = header + (int)(start - rowStart) * 3;
                            context.DrawRectangle(Selection, null, new Rect(Position(column, i),
                                new Size(((end - start) * 3 - 1) * cellWidth, CellHeight)));
                        }
                    }
                    else PaintSelection(context, selected, offset + i, i);
                    if (text.Length != 0)
                        context.DrawText(Label(text, Foreground, false, false, cache: false), Position(0, i));
                }
            }
            else
            {
                var terminal = session.Terminal;
                long cursorRow;
                int cursorColumn;
                bool cursorVisible;
                int visibleCount;
                lock (terminal.Sync)
                {
                    (drawnOffset, visibleCount) = terminal.ReadRows(offset, visibleRows);
                    cursorRow = terminal.ScreenRow + terminal.CursorY;
                    cursorColumn = terminal.CursorX;
                    cursorVisible = terminal.CursorVisible;
                }
                for (int line = 0; line < visibleCount; line++)
                {
                    long rowNumber = drawnOffset + line;
                    var drawing = DrawRow(rowNumber, visibleRows[line]);
                    var position = rowPositions[line];
                    if (drawing.Background.Children.Count > 0)
                    {
                        context.PushTransform(position);
                        context.DrawDrawing(drawing.Background);
                        context.Pop();
                    }
                    PaintSelection(context, selected, rowNumber, line);
                    if (drawing.Text.Children.Count == 0) continue;
                    context.PushTransform(position);
                    context.DrawDrawing(drawing.Text);
                    context.Pop();
                }
                long visible = cursorRow - drawnOffset;
                if (session.State == SessionState.Online && cursorVisible && visible >= 0 && visible < rows)
                {
                    Point point = Position(cursorColumn, (int)visible);
                    if (IsKeyboardFocused)
                        context.DrawRoundedRectangle(FocusBrush, null,
                            new Rect(point.X, point.Y + CellHeight - 4, cellWidth, 2), 1, 1);
                    else
                        context.DrawRoundedRectangle(null, CursorPen,
                            new Rect(point.X + 0.5, point.Y + 1, cellWidth - 1, CellHeight - 3), 3, 3);
                }
            }
        }
        if (prompt is { } local)
        {
            string[] lines = local.Label.Split('\n');
            int start = local.Bottom ? Math.Max(0, rows - lines.Length) : 0;
            for (int i = 0; i < lines.Length; i++)
            {
                var linePosition = Position(0, start + i);
                context.DrawRectangle(Background, null, new Rect(linePosition.X, linePosition.Y,
                    Math.Max(0, ActualWidth - Padding * 2 - ScrollWidth), CellHeight));
                string text = i == lines.Length - 1 ? lines[i] + local.Input : lines[i];
                context.DrawText(Label(text, i == lines.Length - 1 ? Foreground : Muted, false, false, cache: false), linePosition);
            }
            if (IsKeyboardFocused)
            {
                var position = Position(0, start + lines.Length - 1);
                string before = lines[^1] + local.Input[..local.Cursor];
                double width = Label(before, Foreground, false, false, cache: false).WidthIncludingTrailingWhitespace;
                context.DrawRoundedRectangle(FocusBrush, null, new Rect(position.X + width, position.Y + CellHeight - 4, cellWidth, 2), 1, 1);
            }
        }
        context.Pop();
        DrawnRevision = revision;
    }

    public void SetPrompt(string? label, string input = "", int cursor = 0, bool bottom = false)
    {
        (string, string, int, bool)? next = label is null ? null : (label, input, cursor, bottom);
        if (prompt == next) return;
        prompt = next;
        InvalidateVisual();
    }

    public string AutomationText()
    {
        string content = SelectedText(visibleWhenEmpty: true);
        return prompt is { } local ? content + Environment.NewLine + local.Label + local.Input : content;
    }

    private void PaintSelection(DrawingContext context, ((long Row, int Column) First, (long Row, int Column) Last) selection,
        long row, int line)
    {
        if (!HasSelection || row < selection.First.Row || row > selection.Last.Row) return;
        int start = row == selection.First.Row ? selection.First.Column : 0;
        int end = row == selection.Last.Row ? selection.Last.Column + 1 : columns;
        if (end <= start) return;
        context.DrawRectangle(Selection, null, new Rect(Position(start, line), new Size((end - start) * cellWidth, CellHeight)));
    }

    private RowDrawing DrawRow(long row, ReadOnlyMemory<Cell> snapshot)
    {
        int slot = (int)(row % rowDrawings.Length);
        if (rowDrawings[slot] is { } cached)
        {
            if (cached.Cells.Equals(snapshot)) return cached;
            // A new row can contain the same text as the previous row in this slot.
            if (cached.Cells.Span.SequenceEqual(snapshot.Span))
                return rowDrawings[slot] = cached with { Cells = snapshot };
        }

        var cells = snapshot.Span;
        var background = new DrawingGroup();
        var text = new DrawingGroup();
        Brush? highlight = RowHighlight(cells);
        int limit = Math.Min(columns, cells.Length);
        using (var fill = background.Open())
        using (var glyphs = text.Open())
        {
            for (int i = 0; i < limit; i++)
            {
                var cell = cells[i];
                var style = cell.Style;
                double x = i * cellWidth;
                int bg = style.Inverse ? style.Foreground : style.Background;
                if (bg >= 0 || style.Inverse)
                    fill.DrawRectangle(ColorBrush(bg, style.Inverse ? Foreground : Background), null,
                        new Rect(x, 0, cellWidth + 0.25, CellHeight));
                if (string.IsNullOrEmpty(cell.Text) || (cell.Text == " " && !style.Underline)) continue;
                int fg = style.Inverse ? style.Background : style.Foreground;
                glyphs.DrawText(Label(cell.Text, highlight ?? ColorBrush(fg, style.Inverse ? Background : Foreground),
                    style.Bold, style.Underline), new Point(x, 0));
            }
        }
        background.Freeze();
        text.Freeze();
        return rowDrawings[slot] = new(snapshot, background, text);
    }

    private Brush? RowHighlight(ReadOnlySpan<Cell> cells)
    {
        if (rules.Length == 0 || cells.Length == 0) return null;
        string text = Terminal.Text(cells);
        foreach (var (regex, brush) in rules)
        {
            try { if (regex.IsMatch(text)) return brush; }
            catch (RegexMatchTimeoutException) { }
        }
        return null;
    }

    private int BytesPerRow => columns >= 73 ? 16 : columns >= 42 ? 8 : 4;
    public int HexColumns => BytesPerRow;

    private string HexLine(long row)
    {
        int width = BytesPerRow;
        long start = row * width;
        if (start >= hexOffset + hexBytes.Length || hexBytes.Length == 0) return "";
        var text = new StringBuilder($"{start:X8}  ");
        var ascii = new StringBuilder(width);
        for (int i = 0; i < width; i++)
        {
            long index = start + i - hexOffset;
            if (index < 0 || index >= hexBytes.Length) { text.Append("   "); ascii.Append(' '); continue; }
            byte value = hexBytes[index];
            text.Append(value.ToString("X2")).Append(' ');
            ascii.Append(value is >= 32 and <= 126 ? (char)value : '·');
        }
        return text.Append("  ").Append(ascii).ToString();
    }

    private Point Position(int column, int row) => new(Padding + column * cellWidth, Padding + row * CellHeight);

    private static TranslateTransform RowPosition(int row)
    {
        var transform = new TranslateTransform(Padding, Padding + row * CellHeight);
        transform.Freeze();
        return transform;
    }

    private (long Row, int Column) Hit(Point point) =>
        (drawnOffset + Math.Clamp((int)((point.Y - Padding) / CellHeight), 0, rows - 1),
         Math.Clamp((int)((point.X - Padding) / cellWidth), 0, columns - 1));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        hexMatch = null;
        Focus();
        var cell = Hit(e.GetPosition(this));
        anchor = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && anchor.HasValue ? anchor : cell;
        caret = anchor == cell ? null : cell;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed && anchor.HasValue)
        {
            var position = e.GetPosition(this);
            if (position.Y < 0) ScrollTo(offset - 1);
            else if (position.Y > ActualHeight) ScrollTo(offset + 1);
            var end = Hit(position);
            caret = end == anchor ? null : end;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ScrollTo(offset - Math.Sign(e.Delta) * 3);
        e.Handled = true;
    }

    private FormattedText Label(string text, Brush brush, bool bold, bool underline, bool cache = true)
    {
        var key = (text, brush, bold, underline);
        if (cache && labels.TryGetValue(key, out var found)) return found;
        var label = new FormattedText(text, Culture, FlowDirection.LeftToRight, bold ? Bold : Normal,
            FontSize, brush, pixelsPerDip);
        if (underline) label.SetTextDecorations(TextDecorations.Underline);
        if (cache)
        {
            if (labels.Count >= 2048) labels.Clear();
            labels[key] = label;
        }
        return label;
    }

    private Brush ColorBrush(int color, Brush fallback)
    {
        if (color < 0) return fallback;
        if (colors.TryGetValue(color, out var found)) return found;
        int rgb;
        if (color >= 0x1000000) rgb = color & 0xffffff;
        else if (color < 16) rgb = Palette[color];
        else if (color >= 232) rgb = (8 + (color - 232) * 10) * 0x010101;
        else
        {
            int level(int part) => part == 0 ? 0 : 55 + part * 40;
            int index = color - 16;
            rgb = level(index / 36) << 16 | level(index / 6 % 6) << 8 | level(index % 6);
        }
        if (colors.Count >= 512) colors.Clear();
        return colors[color] = BrushFor(rgb);
    }

    private static Brush BrushFor(int rgb) => BrushFor(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private static Brush BrushFor(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush ThemeBrush(string key, int fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? BrushFor(fallback);

    private sealed class TerminalPeer(TerminalView owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
        protected override string GetClassNameCore() => nameof(TerminalView);
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);
        public bool IsReadOnly => true;
        public string Value => owner.Dispatcher.Invoke(owner.AutomationText);
        public void SetValue(string value) => throw new InvalidOperationException("Terminal output is read-only.");
    }
}
