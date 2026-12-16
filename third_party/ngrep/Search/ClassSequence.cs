using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// Two or more disjoint ASCII class runs, optionally wrapped in <c>\b</c>.
/// The classes do not overlap, so each run ends at the first byte that is not in it
/// and the match does not backtrack. A leading uppercase class is found with a SIMD
/// range scan; the rest of the shape is checked from that byte.
/// </summary>
internal sealed class ClassSequenceProgram : ByteProgram
{
    private readonly Run[] _runs;
    private readonly bool _leadWord;
    private readonly bool _trailWord;
    private readonly ClassFinder _first;

    private readonly struct Run
    {
        public Run(ulong m0, ulong m1, ulong m2, ulong m3, int min, int max)
        {
            M0 = m0;
            M1 = m1;
            M2 = m2;
            M3 = m3;
            Min = min;
            Max = max;
        }

        public ulong M0 { get; }

        public ulong M1 { get; }

        public ulong M2 { get; }

        public ulong M3 { get; }

        public int Min { get; }

        public int Max { get; }
    }

    public ClassSequenceProgram(ulong[] masks, int[] mins, int[] maxes, bool leadWord, bool trailWord)
    {
        _runs = new Run[mins.Length];
        for (var i = 0; i < mins.Length; i++)
        {
            var o = i * 4;
            _runs[i] = new Run(masks[o], masks[o + 1], masks[o + 2], masks[o + 3], mins[i], maxes[i]);
        }

        _leadWord = leadWord;
        _trailWord = trailWord;
        _first = ClassFinder.Create(_runs[0].M0, _runs[0].M1, _runs[0].M2, _runs[0].M3);
    }

    public override bool AsciiOnly => true;

    public override void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var i = 0;
        while (i < text.Length)
        {
            var at = _first.Next(text, i);
            if (at >= text.Length)
            {
                return;
            }

            if (!MatchAt(text, at, out var end))
            {
                i = at + 1;
                continue;
            }

            AddHit(text, allowNewline, stopAtFirst, hits, at, end - at);
            if (stopAtFirst && hits.Count > 0)
            {
                return;
            }

            i = end > at ? end : at + 1;
        }
    }

    public int CountLines(ReadOnlySpan<byte> text, bool allowNewline, int limit)
    {
        _ = allowNewline;
        if (limit <= 0 || text.Length == 0)
        {
            return 0;
        }

        var lines = 0;
        var i = 0;
        while (i < text.Length && lines < limit)
        {
            var at = _first.Next(text, i);
            if (at >= text.Length)
            {
                return lines;
            }

            if (!MatchAt(text, at, out _))
            {
                i = at + 1;
                continue;
            }

            lines++;
            var newline = text[at..].IndexOf((byte)'\n');
            if (newline < 0)
            {
                return lines;
            }

            i = at + newline + 1;
        }

        return lines;
    }

    public bool TryWriteRaw(ReadOnlySpan<byte> text, bool allowNewline, RawSink raw, int limit)
    {
        _ = allowNewline;
        if (limit <= 0 || text.Length == 0)
        {
            return true;
        }

        var i = 0;
        var line = 1;
        var lineStart = 0;
        var scanned = 0;
        while (i < text.Length && raw.Rows.Count < limit)
        {
            var at = _first.Next(text, i);
            if (at >= text.Length)
            {
                return true;
            }

            Advance(text, ref line, ref lineStart, ref scanned, at);
            if (!MatchAt(text, at, out _))
            {
                i = at + 1;
                continue;
            }

            var newline = text[lineStart..].IndexOf((byte)'\n');
            var end = newline < 0 ? text.Length : lineStart + newline;
            var textEnd = end;
            if (textEnd > lineStart && text[textEnd - 1] == (byte)'\r')
            {
                textEnd--;
            }

            raw.Add(text[lineStart..textEnd], line, at - lineStart + 1, lineStart);
            if (newline < 0)
            {
                return true;
            }

            lineStart = end + 1;
            line++;
            i = lineStart;
        }

        return true;
    }

    private bool MatchAt(ReadOnlySpan<byte> text, int start, out int end)
    {
        end = start;
        if (_leadWord && !IsBoundary(text, start))
        {
            return false;
        }

        var i = start;
        foreach (var run in _runs)
        {
            var count = 0;
            var cap = run.Max < 0 ? int.MaxValue : run.Max;
            while (count < cap && i < text.Length && ByteAutomaton.MaskHas(run.M0, run.M1, run.M2, run.M3, text[i]))
            {
                i++;
                count++;
            }

            if (count < run.Min)
            {
                return false;
            }
        }

        if (_trailWord && !IsBoundary(text, i))
        {
            return false;
        }

        if (i == start)
        {
            return false;
        }

        end = i;
        return true;
    }

    private static bool IsBoundary(ReadOnlySpan<byte> text, int index)
    {
        var left = index > 0 && index <= text.Length && IsWord(text[index - 1]);
        var right = index < text.Length && IsWord(text[index]);
        return left != right;
    }

    private static bool IsWord(byte value) =>
        value == (byte)'_'
        || value is >= (byte)'0' and <= (byte)'9'
        || value is >= (byte)'A' and <= (byte)'Z'
        || value is >= (byte)'a' and <= (byte)'z';

    /// <summary>
    /// Moves the line cursor forward. <paramref name="scanned"/> is the first byte not yet
    /// searched for a newline, so a long line with many candidates is not reread.
    /// </summary>
    private static void Advance(ReadOnlySpan<byte> text, ref int line, ref int lineStart, ref int scanned, int index)
    {
        if (scanned < lineStart)
        {
            scanned = lineStart;
        }

        if (index < scanned)
        {
            return;
        }

        while (true)
        {
            var gap = text[scanned..index].IndexOf((byte)'\n');
            if (gap < 0)
            {
                scanned = index;
                return;
            }

            lineStart = scanned + gap + 1;
            scanned = lineStart;
            line++;
        }
    }
}
