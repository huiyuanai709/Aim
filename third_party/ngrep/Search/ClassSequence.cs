using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// Two or more disjoint ASCII class runs, optionally wrapped in <c>\b</c>. The classes do not overlap, so
/// each run ends at the first byte that is not in it and the match does not backtrack. The scan looks for
/// a single byte of the shape when one is rarer than the first class, such as the <c>-</c> of
/// <c>\d{4}-\d{2}</c>, and measures the runs before it backwards. A failed first run is skipped whole.
/// </summary>
internal sealed class ClassSequenceProgram : ByteProgram
{
    public const int MaxRuns = 32;

    private readonly uint[] _members = new uint[256];
    private readonly int[] _mins;
    private readonly int[] _maxes;
    private readonly bool _leadWord;
    private readonly bool _trailWord;
    private readonly ClassFinder _first;
    private readonly int _pivot = -1;
    private readonly byte _pivotByte;

    public ClassSequenceProgram(ulong[] masks, int[] mins, int[] maxes, bool leadWord, bool trailWord)
    {
        _mins = mins;
        _maxes = Array.ConvertAll(maxes, static max => max < 0 ? int.MaxValue : max);
        _leadWord = leadWord;
        _trailWord = trailWord;
        _first = ClassFinder.Create(masks[0], masks[1], masks[2], masks[3]);
        var rarest = ByteFrequency.PerMille(masks[0], masks[1]);
        for (var run = 0; run < mins.Length; run++)
        {
            var bytes = 0;
            byte last = 0;
            for (var value = 0; value < 256; value++)
            {
                if ((masks[(run * 4) + (value >> 6)] >> (value & 63) & 1) != 0)
                {
                    _members[value] |= 1U << run;
                    bytes++;
                    last = (byte)value;
                }
            }

            if (bytes == 1 && mins[run] == 1 && maxes[run] == 1 && ByteFrequency.PerMille(last) <= rarest)
            {
                rarest = ByteFrequency.PerMille(last);
                _pivot = run;
                _pivotByte = last;
            }
        }
    }

    public override bool AsciiOnly => true;

    public override void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var from = 0;
        while (TryFind(text, from, out var start, out var end))
        {
            AddHit(text, allowNewline, stopAtFirst, hits, start, end - start);
            if (stopAtFirst && hits.Count > 0)
            {
                return;
            }

            from = end;
        }
    }

    /// <summary>Start of the first match at or after <paramref name="from"/>, or the text length.</summary>
    public int NextMatch(ReadOnlySpan<byte> text, int from) => TryFind(text, from, out var start, out _) ? start : text.Length;

    private bool TryFind(ReadOnlySpan<byte> text, int from, out int start, out int end) =>
        _pivot < 0 ? TryFindFirst(text, from, out start, out end) : TryFindPivot(text, from, out start, out end);

    private bool TryFindPivot(ReadOnlySpan<byte> text, int from, out int start, out int end)
    {
        for (var scan = from; ; scan++)
        {
            var gap = text[scan..].IndexOf(_pivotByte);
            if (gap < 0)
            {
                start = end = 0;
                return false;
            }

            scan += gap;
            if (TryStartBefore(text, from, scan, out start) && TryMatch(text, start, out end))
            {
                return true;
            }
        }
    }

    /// <summary>Leftmost start of the runs that come before the pivot at <paramref name="pivot"/>.</summary>
    private bool TryStartBefore(ReadOnlySpan<byte> text, int from, int pivot, out int start)
    {
        start = pivot;
        for (var run = _pivot - 1; run >= 0; run--)
        {
            var end = start;
            while (start > from && end - start < _maxes[run] && IsMember(text[start - 1], run))
            {
                start--;
            }

            if (end - start < _mins[run])
            {
                return false;
            }

            if (run == 0)
            {
                return TryBoundary(text, ref start, end - _mins[0]);
            }
        }

        return true;
    }

    private bool TryFindFirst(ReadOnlySpan<byte> text, int from, out int start, out int end)
    {
        while (true)
        {
            start = _first.Next(text, from);
            if (start >= text.Length)
            {
                end = 0;
                return false;
            }

            var runEnd = start + 1;
            while (runEnd < text.Length && IsMember(text[runEnd], 0))
            {
                runEnd++;
            }

            // Every start in this run has the same bytes after it, so one of them stands for all.
            start = runEnd - Math.Min(runEnd - start, _maxes[0]);
            if (runEnd - start >= _mins[0] && TryBoundary(text, ref start, runEnd - _mins[0]) && TryMatch(text, start, out end))
            {
                return true;
            }

            from = runEnd;
        }
    }

    /// <summary>Moves <paramref name="start"/> to the first word boundary up to <paramref name="last"/> when the shape begins with <c>\b</c>.</summary>
    private bool TryBoundary(ReadOnlySpan<byte> text, ref int start, int last)
    {
        while (_leadWord && !IsBoundary(text, start))
        {
            if (++start > last)
            {
                return false;
            }
        }

        return true;
    }

    private bool TryMatch(ReadOnlySpan<byte> text, int start, out int end)
    {
        end = start;
        if (_leadWord && !IsBoundary(text, start))
        {
            return false;
        }

        for (var run = 0; run < _mins.Length; run++)
        {
            var runStart = end;
            while (end < text.Length && end - runStart < _maxes[run] && IsMember(text[end], run))
            {
                end++;
            }

            if (end - runStart < _mins[run])
            {
                return false;
            }
        }

        return !_trailWord || IsBoundary(text, end);
    }

    private bool IsMember(byte value, int run) => (_members[value] >> run & 1) != 0;

    private static bool IsBoundary(ReadOnlySpan<byte> text, int index)
    {
        var left = index > 0 && index <= text.Length && IsWord(text[index - 1]);
        var right = index < text.Length && IsWord(text[index]);
        return left != right;
    }

    private static bool IsWord(byte value) => value == (byte)'_' || char.IsAsciiLetterOrDigit((char)value);
}
