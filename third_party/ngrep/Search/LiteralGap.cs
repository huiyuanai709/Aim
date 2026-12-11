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

            raw.Add(text[lineStart..textEnd], line, column);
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
