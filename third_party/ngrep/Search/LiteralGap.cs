using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// <c>literal .* literal</c> or <c>literal .+ literal</c>, greedy or lazy, where the dot
/// may contain the second literal. A sequence program cannot take that shape: it would
/// consume the suffix while eating the gap. This scans for the prefix, then the suffix
/// on the same line (or in the rest of the file when the dot matches newline).
/// </summary>
internal sealed class LiteralGapProgram : ByteProgram
{
    private readonly int _prefixLength;
    private readonly int _suffixLength;
    private readonly int _minGap;
    private readonly bool _lazy;
    private readonly bool _dotAll;
    private readonly bool _ignoreCase;

    /// <summary>The dot matches newline, so a match can cross the read boundary. Early stop stays off.</summary>
    public bool DotAll => _dotAll;
    private readonly byte[] _suffixBytes;
    private readonly SimdLiteralScanner _prefix;
    private readonly SimdLiteralScanner _suffix;

    public LiteralGapProgram(byte[] prefix, byte[] suffix, int minGap, bool lazy, bool dotAll, bool ignoreCase)
    {
        _prefixLength = prefix.Length;
        _suffixLength = suffix.Length;
        _minGap = minGap;
        _lazy = lazy;
        _dotAll = dotAll;
        _ignoreCase = ignoreCase;
        _suffixBytes = suffix;
        _prefix = SimdLiteralScanner.Create([prefix], ignoreCase);
        _suffix = SimdLiteralScanner.Create([suffix], ignoreCase);
    }

    public override bool AsciiOnly => true;

    public override void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var from = 0;
        while (from <= text.Length - _prefixLength)
        {
            var rel = _prefix.IndexOfAny(text[from..]);
            if (rel < 0)
            {
                return;
            }

            var start = from + rel;
            if (!TryMatch(text, start, allowNewline, out var end))
            {
                // The first prefix on a line sees every later suffix on that line.
                if (!_dotAll)
                {
                    var newline = text[start..].IndexOf((byte)'\n');
                    if (newline < 0)
                    {
                        return;
                    }

                    from = start + newline + 1;
                    continue;
                }

                from = start + 1;
                continue;
            }

            AddHit(text, allowNewline, stopAtFirst, hits, start, end - start);
            if (stopAtFirst && hits.Count > 0)
            {
                return;
            }

            from = end > start ? end : start + 1;
        }
    }

    public int CountLines(ReadOnlySpan<byte> text, bool allowNewline, int limit)
    {
        if (limit <= 0 || text.Length < _prefixLength)
        {
            return 0;
        }

        var lines = 0;
        var from = 0;
        while (from <= text.Length - _prefixLength && lines < limit)
        {
            var rel = _prefix.IndexOfAny(text[from..]);
            if (rel < 0)
            {
                return lines;
            }

            var start = from + rel;
            if (!TryMatch(text, start, allowNewline, out var end))
            {
                if (!_dotAll)
                {
                    var breakAt = text[start..].IndexOf((byte)'\n');
                    if (breakAt < 0)
                    {
                        return lines;
                    }

                    from = start + breakAt + 1;
                    continue;
                }

                from = start + 1;
                continue;
            }

            lines++;
            var newline = text[start..].IndexOf((byte)'\n');
            var nextLine = newline < 0 ? text.Length : start + newline + 1;
            from = end > nextLine ? end : nextLine;
        }

        return lines;
    }

    /// <summary>
    /// One raw row per matching line. A dot that matches newline can cross lines, so that
    /// shape stays on the span walker which already copies the starting line.
    /// </summary>
    public bool TryWriteRaw(ReadOnlySpan<byte> text, bool allowNewline, RawSink raw, int limit)
    {
        if (_dotAll)
        {
            return false;
        }

        _ = allowNewline;
        if (limit <= 0 || text.Length < _prefixLength)
        {
            return true;
        }

        var from = 0;
        var line = 1;
        var lineStart = 0;
        var scanned = 0;
        while (raw.Rows.Count < limit && from <= text.Length - _prefixLength)
        {
            var rel = _prefix.IndexOfAny(text[from..]);
            if (rel < 0)
            {
                return true;
            }

            var start = from + rel;
            Advance(text, ref line, ref lineStart, ref scanned, start);
            if (!TryMatch(text, start, allowNewline: false, out _))
            {
                var breakAt = text[start..].IndexOf((byte)'\n');
                if (breakAt < 0)
                {
                    return true;
                }

                from = start + breakAt + 1;
                continue;
            }

            var newline = text[lineStart..].IndexOf((byte)'\n');
            var end = newline < 0 ? text.Length : lineStart + newline;
            var textEnd = end;
            if (textEnd > lineStart && text[textEnd - 1] == (byte)'\r')
            {
                textEnd--;
            }

            var column = start - lineStart + 1;
            var prefix = text[lineStart..start];
            if (prefix.ContainsAnyInRange((byte)128, (byte)255))
            {
                column = 1 + System.Text.Encoding.UTF8.GetCharCount(prefix);
            }

            raw.Add(text[lineStart..textEnd], line, column, lineStart);
            if (newline < 0)
            {
                return true;
            }

            lineStart = end + 1;
            line++;
            from = lineStart;
        }

        return true;
    }

    private bool TryMatch(ReadOnlySpan<byte> text, int start, bool allowNewline, out int end)
    {
        end = 0;
        var gapStart = start + _prefixLength + _minGap;
        var limit = _dotAll ? text.Length : LineEnd(text, start);
        if (gapStart > limit - _suffixLength && gapStart > limit)
        {
            return false;
        }

        if (gapStart > limit || limit - gapStart < _suffixLength)
        {
            return false;
        }

        var region = text[gapStart..limit];
        if (!FindSuffix(region, last: !_lazy, out var rel))
        {
            return false;
        }

        var suffixAt = gapStart + rel;

        end = suffixAt + _suffixLength;
        if (!allowNewline && !_dotAll)
        {
            return true;
        }

        if (!allowNewline && text[start..end].IndexOf((byte)'\n') >= 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// A source line is short. Setting up a SIMD scan per line costs more than walking it.
    /// Long regions (minified lines, dot-all) stay on the SIMD scanner.
    /// </summary>
    private bool FindSuffix(ReadOnlySpan<byte> region, bool last, out int index)
    {
        index = -1;
        if (region.Length < _suffixLength)
        {
            return false;
        }

        if (region.Length >= 128)
        {
            if (!last)
            {
                index = _suffix.IndexOfAny(region);
                return index >= 0;
            }

            return LastSuffix(region, out index);
        }

        var needle = _suffixBytes;
        var n0 = needle[0];
        var nlen = needle.Length;
        var limit = region.Length - nlen;
        for (var i = 0; i <= limit; i++)
        {
            if (!ByteEqual(region[i], n0))
            {
                continue;
            }

            if (!SuffixAt(region, i))
            {
                continue;
            }

            index = i;
            if (!last)
            {
                return true;
            }
        }

        return index >= 0;
    }

    private bool SuffixAt(ReadOnlySpan<byte> haystack, int at)
    {
        var needle = _suffixBytes;
        if (!_ignoreCase)
        {
            return haystack.Slice(at, needle.Length).SequenceEqual(needle);
        }

        for (var i = 0; i < needle.Length; i++)
        {
            if (!ByteEqual(haystack[at + i], needle[i]))
            {
                return false;
            }
        }

        return true;
    }

    private bool ByteEqual(byte left, byte right) =>
        !_ignoreCase ? left == right : SimdLiteralScanner.AsciiEqual(left, right);

    private bool LastSuffix(ReadOnlySpan<byte> region, out int index)
    {
        index = -1;
        var from = 0;
        while (from <= region.Length - _suffixLength)
        {
            var rel = _suffix.IndexOfAny(region[from..]);
            if (rel < 0)
            {
                break;
            }

            index = from + rel;
            from = index + 1;
        }

        return index >= 0;
    }

    /// <summary>
    /// First match at or after <paramref name="from"/>. <paramref name="text"/> must be a
    /// prefix of complete lines (or the whole file at EOF). The dot-all shape is not used here.
    /// </summary>
    public bool TryFindFrom(ReadOnlySpan<byte> text, ref int from, out int index, out int length)
    {
        index = 0;
        length = 0;
        if (_dotAll || from < 0)
        {
            return false;
        }

        while (from <= text.Length - _prefixLength)
        {
            var rel = _prefix.IndexOfAny(text[from..]);
            if (rel < 0)
            {
                from = text.Length;
                return false;
            }

            var start = from + rel;
            if (!TryMatch(text, start, allowNewline: false, out var end))
            {
                var newline = text[start..].IndexOf((byte)'\n');
                from = newline < 0 ? text.Length : start + newline + 1;
                continue;
            }

            index = start;
            length = end - start;
            from = end > start ? end : start + 1;
            return true;
        }

        return false;
    }

    private static int LineEnd(ReadOnlySpan<byte> text, int start)
    {
        var rel = text[start..].IndexOf((byte)'\n');
        return rel < 0 ? text.Length : start + rel;
    }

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

/// <summary>
/// Stops a <c>-l</c> / <c>-q</c> read of <c>foo.*bar</c> once a complete line matches.
/// The same thread confirms the file, and <see cref="TryTake"/> reports that result so
/// the bytes are not scanned again. A dot that matches newline is not armed.
/// </summary>
internal static class GapEarlyStop
{
    [ThreadStatic]
    private static State? _state;

    public static ReadStop? TryArm(MatchPlan plan)
    {
        if (!plan.StopAtFirst || plan.Word || plan.WantsContext || plan.Metas is not { Length: 1 })
        {
            return null;
        }

        if (plan.Metas[0].LineGap is not { } gap)
        {
            return null;
        }

        var state = _state ??= new State();
        state.Arm(gap);
        return state.OnRead;
    }

    /// <summary>
    /// True when this thread's read already finished the file. <paramref name="hit"/> is
    /// false for a completed miss. False when the read did not run this stop, or it only
    /// saw a prefix (a large file was mapped and still needs a full confirm).
    /// </summary>
    public static bool TryTake(out int index, out int length, out bool hit)
    {
        index = 0;
        length = 0;
        hit = false;
        var state = _state;
        if (state == null || !state.Active)
        {
            return false;
        }

        state.Active = false;
        if (!state.Done)
        {
            return false;
        }

        hit = state.Hit;
        index = state.Index;
        length = state.Length;
        return true;
    }

    public static void Disarm()
    {
        if (_state != null)
        {
            _state.Active = false;
        }
    }

    private sealed class State
    {
        private LiteralGapProgram? _gap;
        private int _scan;
        private int _bom;
        private bool _bomChecked;

        public State() => OnRead = Read;

        public ReadStop OnRead { get; }

        public bool Active { get; set; }

        public bool Done { get; private set; }

        public bool Hit { get; private set; }

        public int Index { get; private set; }

        public int Length { get; private set; }

        public void Arm(LiteralGapProgram gap)
        {
            _gap = gap;
            _scan = 0;
            _bom = 0;
            _bomChecked = false;
            Active = true;
            Done = false;
            Hit = false;
            Index = 0;
            Length = 0;
        }

        private bool Read(ReadOnlySpan<byte> span, bool endOfFile)
        {
            if (!Active || Done || _gap == null)
            {
                return Done && Hit;
            }

            if (!_bomChecked)
            {
                _bom = TextFiles.Utf8BomLength(span);
                _scan = _bom;
                _bomChecked = true;
            }

            var end = endOfFile ? span.Length : CompleteEnd(span);
            if (end > _scan && _gap.TryFindFrom(span[..end], ref _scan, out var index, out var length))
            {
                Hit = true;
                Index = index - _bom;
                Length = length;
                Done = true;
                return true;
            }

            if (endOfFile)
            {
                Done = true;
            }

            return false;
        }

        private static int CompleteEnd(ReadOnlySpan<byte> span)
        {
            var newline = span.LastIndexOf((byte)'\n');
            return newline < 0 ? 0 : newline + 1;
        }
    }
}
