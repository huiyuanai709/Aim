using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// Literals with a word boundary on one or both sides: <c>\bTODO\b</c>, <c>\b(?:foo|bar)</c>. The literal scan
/// finds candidates and only the bytes next to one are read. ASCII text only: outside ASCII, <c>\b</c>
/// depends on the category of the neighbouring character.
/// </summary>
internal sealed class WordLiteralProgram(byte[][] needles, bool ignoreCase, bool left, bool right) : ByteProgram
{
    private readonly SimdLiteralScanner _scanner = SimdLiteralScanner.Create(needles, ignoreCase);

    public override void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var from = 0;
        while (TryNext(text, from, out var index, out var length))
        {
            hits.Add(new ByteMatch(index, length));
            if (stopAtFirst)
            {
                return;
            }

            from = index + length;
        }
    }

    internal int NextMatch(ReadOnlySpan<byte> text, int from) => TryNext(text, from, out var index, out _) ? index : text.Length;

    private bool TryNext(ReadOnlySpan<byte> text, int from, out int index, out int length)
    {
        length = 0;
        for (index = from; ; index++)
        {
            var relative = _scanner.IndexOfAny(text[index..]);
            if (relative < 0)
            {
                return false;
            }

            index += relative;
            if (left && !IsBoundary(text, index))
            {
                continue;
            }

            foreach (var needle in needles)
            {
                if (needles.Length > 1 && !ByteAutomaton.Equal(text[index..], needle, ignoreCase))
                {
                    continue;
                }

                if (!right || IsBoundary(text, index + needle.Length))
                {
                    length = needle.Length;
                    return true;
                }
            }
        }
    }

    private static bool IsBoundary(ReadOnlySpan<byte> text, int index) =>
        (index > 0 && ByteAutomaton.IsWord(text[index - 1])) != (index < text.Length && ByteAutomaton.IsWord(text[index]));
}

/// <summary>
/// <c>^return</c> or <c>^[ \t]*return</c>. The literal is scanned for and the class is checked backward to the
/// line start, so a line without the literal is never visited. The literal's first byte is not in the class,
/// which leaves one possible end for the run.
/// </summary>
internal sealed class LineStartLiteralProgram : ByteProgram
{
    private readonly SimdLiteralScanner _scanner;
    private readonly int _length;
    private readonly bool[] _indent;
    private readonly int _minimum;

    public LineStartLiteralProgram(byte[] needle, bool ignoreCase, bool[] indent, int minimum)
    {
        _scanner = SimdLiteralScanner.Create([needle], ignoreCase);
        _length = needle.Length;
        _indent = indent;
        _minimum = minimum;
    }

    public override void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var from = 0;
        while (TryNext(text, from, out var start, out var end))
        {
            hits.Add(new ByteMatch(start, end - start));
            if (stopAtFirst)
            {
                return;
            }

            from = end;
        }
    }

    internal int NextMatch(ReadOnlySpan<byte> text, int from) => TryNext(text, from, out var start, out _) ? start : text.Length;

    private bool TryNext(ReadOnlySpan<byte> text, int from, out int start, out int end)
    {
        for (var at = from; ; at++)
        {
            var relative = _scanner.IndexOfAny(text[at..]);
            if (relative < 0)
            {
                start = 0;
                end = 0;
                return false;
            }

            at += relative;
            start = at;
            while (start > 0 && _indent[text[start - 1]])
            {
                start--;
            }

            if ((start == 0 || text[start - 1] == (byte)'\n') && at - start >= _minimum)
            {
                end = at + _length;
                return true;
            }
        }
    }
}
