using System.Buffers;

namespace Ngrep.Search;

/// <summary>Synchronous callback. Both spans are valid only during the call, before the read is disposed.</summary>
internal delegate void RawLineWriter(string path, ReadOnlySpan<byte> body, ReadOnlySpan<RawLine> rows);

/// <summary>
/// CLI workers record ranges into the BOM-stripped file. Consumers that keep batches
/// past the read get owned copies of the matched lines instead.
/// </summary>
internal sealed class RawSink
{
    private bool _borrow;

    public ArrayBufferWriter<byte> Buffer { get; } = new();

    public List<RawLine> Rows { get; } = new(8);

    /// <summary>The row bodies, set once the file is finished.</summary>
    public byte[]? Body { get; private set; }

    public void Clear()
    {
        Rows.Clear();
        Buffer.ResetWrittenCount();
        Body = null;
    }

    public static RawSink Rent(bool borrow)
    {
        var sink = _rented ??= new RawSink();
        sink.Clear();
        sink._borrow = borrow;
        return sink;
    }

    public List<RawLine> CopyRows()
    {
        var copy = new List<RawLine>(Rows.Count);
        copy.AddRange(Rows);
        return copy;
    }

    [ThreadStatic]
    private static RawSink? _rented;

    public void Add(ReadOnlySpan<byte> line, int lineNumber, int column, int sourceOffset)
    {
        if (!_borrow)
        {
            sourceOffset = Buffer.WrittenCount;
            line.CopyTo(Buffer.GetSpan(line.Length));
            Buffer.Advance(line.Length);
        }

        Rows.Add(new RawLine(lineNumber, column, sourceOffset, line.Length));
    }

    /// <summary>
    /// Adds the lines around each row, which is a whole line of <paramref name="text"/>, and a break between
    /// groups. False when one of the added lines is not UTF-8 and has to be printed from decoded text.
    /// </summary>
    public bool TryAddContext(ReadOnlySpan<byte> text, int before, int after)
    {
        if (Rows.Count == 0)
        {
            return true;
        }

        var rows = new List<RawLine>(Rows.Count * 3);
        var printedEnd = 0;
        var printedLine = 0;
        for (var i = 0; i < Rows.Count; i++)
        {
            var row = Rows[i];
            var start = row.Start;
            var line = row.Line;
            while (row.Line - line < before && start > printedEnd)
            {
                start = printedEnd + text[printedEnd..(start - 1)].LastIndexOf((byte)'\n') + 1;
                line--;
            }

            if (printedLine > 0 && line > printedLine + 1)
            {
                rows.Add(new RawLine(0, 0, 0, 0, RawKind.Break));
            }

            while (line < row.Line)
            {
                if (!TryAddLine(text, line, rows, ref start))
                {
                    return false;
                }

                line++;
            }

            rows.Add(row);
            var lineFeed = text[(row.Start + row.Length)..].IndexOf((byte)'\n');
            printedEnd = lineFeed < 0 ? text.Length : row.Start + row.Length + lineFeed + 1;
            printedLine = row.Line;
            var nextRow = i + 1 < Rows.Count ? Rows[i + 1].Start : text.Length;
            for (var k = 0; k < after && printedEnd < nextRow; k++)
            {
                if (!TryAddLine(text, ++printedLine, rows, ref printedEnd))
                {
                    return false;
                }
            }
        }

        Rows.Clear();
        Rows.AddRange(rows);
        return true;
    }

    private static bool TryAddLine(ReadOnlySpan<byte> text, int line, List<RawLine> rows, ref int start)
    {
        var lineFeed = text[start..].IndexOf((byte)'\n');
        var end = lineFeed < 0 ? text.Length : start + lineFeed;
        var body = text[start..end];
        if (!System.Text.Unicode.Utf8.IsValid(body))
        {
            return false;
        }

        var length = body.Length > 0 && body[^1] == (byte)'\r' ? body.Length - 1 : body.Length;
        rows.Add(new RawLine(line, 0, start, length, RawKind.Context));
        start = lineFeed < 0 ? text.Length : end + 1;
        return true;
    }

    /// <summary>Distinct lines among the rows, which are in line order.</summary>
    public int LineCount()
    {
        var count = 0;
        var line = 0;
        foreach (var row in Rows)
        {
            count += row.Line != line ? 1 : 0;
            line = row.Line;
        }

        return count;
    }

    /// <summary>Moves borrowed row bodies into the sink, for a consumer that keeps them past the read.</summary>
    public void CopyBodies(ReadOnlySpan<byte> text)
    {
        foreach (ref var row in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Rows))
        {
            var start = Buffer.WrittenCount;
            Buffer.Write(text.Slice(row.Start, row.Length));
            row = row with { Start = start };
        }
    }

    public void Complete() => Body = Buffer.WrittenSpan.ToArray();
}
