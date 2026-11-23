namespace Lumen.Terminal;

/// <summary>
/// Bounded byte buffer feeding the live hex view. Kept independent from the VT
/// parser so every received byte is visible even when it is not printable.
///
/// The storage is a ring buffer trimmed on whole line boundaries: the previous
/// List&lt;byte&gt; removed from the front on every append once it was full, which
/// moved about a megabyte of memory on the IO thread during a fast transfer.
/// </summary>
public sealed class HexBuffer
{
    public const int BytesPerLine = 16;

    private readonly object _gate = new();
    private readonly byte[] _buffer;
    private int _start;
    private int _count;
    private long _baseOffset;

    public HexBuffer(int capacity = 1024 * 1024)
    {
        int requested = Math.Max(BytesPerLine * 64, capacity);
        // Whole lines only, so a dropped line keeps the offset of the next one.
        _buffer = new byte[requested / BytesPerLine * BytesPerLine];
    }

    public long BaseOffset
    {
        get { lock (_gate) return _baseOffset; }
    }

    public long TotalBytes
    {
        get { lock (_gate) return _baseOffset + _count; }
    }

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public int LineCount
    {
        get { lock (_gate) return (_count + BytesPerLine - 1) / BytesPerLine; }
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_gate)
        {
            if (data.Length > _buffer.Length)
            {
                // Keep the newest bytes that fit, aligned to a line boundary.
                int keep = _buffer.Length;
                int skipped = data.Length - keep;
                data = data[^keep..];
                // Everything dropped here (stored bytes plus the skipped prefix)
                // has to be reflected in the absolute offsets.
                _baseOffset += _count + skipped;
                _start = 0;
                _count = 0;
            }

            while (_buffer.Length - _count < data.Length) DropLine();

            int index = 0;
            while (index < data.Length)
            {
                int position = (_start + _count) % _buffer.Length;
                int contiguous = Math.Min(data.Length - index, _buffer.Length - position);
                data.Slice(index, contiguous).CopyTo(_buffer.AsSpan(position));
                index += contiguous;
                _count += contiguous;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _start = 0;
            _count = 0;
            _baseOffset = 0;
        }
    }

    public long LineOffset(int lineIndex)
    {
        lock (_gate) return _baseOffset + (long)lineIndex * BytesPerLine;
    }

    /// <summary>Copies one rendered line of bytes and returns how many were written.</summary>
    public int CopyLine(int lineIndex, Span<byte> destination)
    {
        lock (_gate)
        {
            long relative = (long)lineIndex * BytesPerLine;
            if (relative < 0 || relative >= _count) return 0;

            int offset = (int)relative;
            int count = Math.Min(Math.Min(BytesPerLine, destination.Length), _count - offset);
            int position = (_start + offset) % _buffer.Length;
            int contiguous = Math.Min(count, _buffer.Length - position);
            _buffer.AsSpan(position, contiguous).CopyTo(destination);
            if (contiguous < count)
            {
                _buffer.AsSpan(0, count - contiguous).CopyTo(destination[contiguous..]);
            }
            return count;
        }
    }

    public byte[] ToArray()
    {
        lock (_gate)
        {
            var result = new byte[_count];
            int first = Math.Min(_count, _buffer.Length - _start);
            _buffer.AsSpan(_start, first).CopyTo(result);
            if (first < _count) _buffer.AsSpan(0, _count - first).CopyTo(result.AsSpan(first));
            return result;
        }
    }

    /// <summary>Drops the oldest line so the ring always starts on a line boundary.</summary>
    private void DropLine()
    {
        if (_count <= 0) return;
        int drop = Math.Min(BytesPerLine, _count);
        _start = (_start + drop) % _buffer.Length;
        _count -= drop;
        _baseOffset += drop;
    }
}
