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

    public void Complete() => Body = Buffer.WrittenSpan.ToArray();
}
