using System.Text;
using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// Confirms an ASCII literal on the file bytes. Source files are almost all ASCII,
/// where a byte offset is a UTF-16 offset, so a hit does not decode the whole file.
/// First-hit reads (<c>-l</c>) stop once the matching line is in hand.
/// </summary>
internal static class ByteConfirm
{
    [ThreadStatic]
    private static StopState? _state;

    public static bool CanHandle(MatchPlan plan)
    {
        // -x is a whole-line match. A substring hit in the bytes is not enough.
        if (plan.MixedCase || plan.Invert || plan.Regex || plan.LineRegexp || plan.Literals == null)
        {
            return false;
        }

        return plan.Literals.TryAsciiOr(plan.IgnoreCase, out _, out _, out _);
    }

    /// <summary>
    /// A stop callback that is not stored in the thread-static slot.
    /// Reads resume on another pool thread; <see cref="Adopt"/> binds this callback there before confirm.
    /// The callback remembers a miss so confirmation does not scan the file again.
    /// </summary>
    public static ReadStop? ArmFresh(MatchPlan plan)
    {
        if ((plan.MaxCount == null && !plan.StopAtFirst && !plan.ExistenceOnly)
            || plan.Word || !CanHandle(plan) || PatternHasNewline(plan))
        {
            return null;
        }

        int? lines = null;
        var after = 0;
        if (plan.MaxCount is int maxCount && maxCount > 0)
        {
            lines = maxCount;
            after = plan.After;
        }

        if (plan.StopAtFirst || plan.ExistenceOnly)
        {
            if (lines is int capped)
            {
                lines = Math.Min(capped, 1);
            }
            else if (!plan.WantsContext)
            {
                lines = 1;
            }
        }

        if (lines is not int limit)
        {
            return null;
        }

        if (plan.MaxCount is null)
        {
            after = 0;
        }

        if (!plan.Literals!.TryAsciiOr(plan.IgnoreCase, out var any, out _, out var lengths))
        {
            return null;
        }

        var max = 1;
        foreach (var length in lengths)
        {
            if (length > max)
            {
                max = length;
            }
        }

        var state = new StopState();
        state.Arm(any, max, limit, after, plan.ExistenceOnly && !plan.IgnoreCase && !plan.WantsContext);
        return state.Stop;
    }

    private static bool PatternHasNewline(MatchPlan plan)
    {
        foreach (var pattern in plan.Patterns)
        {
            if (pattern.IndexOf('\n') >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Makes <see cref="TryHandle"/> see the stop state <paramref name="stop"/> closes over.</summary>
    public static void Adopt(ReadStop? stop)
    {
        if (stop?.Target is StopState state)
        {
            _state = state;
        }
    }

    public static void Disarm()
    {
        if (_state != null)
        {
            _state.Active = false;
        }
    }

    public static bool TryHandle(ReadOnlySpan<byte> span, string relativePath, MatchPlan plan, List<SearchMatch> matches, out bool matched)
    {
        matched = false;
        var state = _state;
        var streamed = state is { Active: true };
        var knownMiss = false;
        if (streamed)
        {
            state!.Active = false;
            knownMiss = !state.NonAscii && state.Hit < 0;
        }

        if (!CanHandle(plan))
        {
            return false;
        }

        // A byte miss is final for an ASCII needle, including inside a non-ASCII file.
        if (knownMiss)
        {
            return true;
        }

        if (plan.Report == ReportMode.FilesWithoutMatch && !plan.CollectAll)
        {
            matched = HasHit(span, plan);
            return true;
        }

        var before = matches.Count;
        if (!Collect(span, relativePath, plan, matches))
        {
            return false;
        }

        matched = matches.Count > before;
        return true;
    }

    /// <summary>Path-only and quiet CLI reports have no need for a line, column or match object.</summary>
    public static bool TryExists(ReadOnlySpan<byte> bytes, MatchPlan plan, out bool matched)
    {
        matched = false;
        if (plan.LineScanner is not { } scanner)
        {
            return false;
        }

        // A positive early stop already knows whether the needle occurs. Invert is
        // not armed that way: a miss means every line is a hit, so the scan below
        // has to see the lines.
        if (!plan.Invert && _state is { Active: true, NonAscii: false } state)
        {
            matched = state.Hit >= 0;
            return true;
        }

        var text = bytes[TextFiles.Utf8BomLength(bytes)..];
        if (plan.HasFoldedKelvin(text))
        {
            return false;
        }

        if (plan.Invert)
        {
            // An ASCII needle cannot be invented by a bad UTF-8 sequence. A
            // multibyte needle can, so that file stays on the decoder.
            if (!scanner.IsLineLocal || (!scanner.IsAscii && !System.Text.Unicode.Utf8.IsValid(text)))
            {
                return false;
            }

            matched = HasNonMatchingLine(scanner, text);
            return true;
        }

        matched = scanner.ContainsAny(text);
        return true;
    }

    /// <summary>One row per matching line. A byte OR returns the first column across all alternatives.</summary>
    public static bool TryHandleRaw(
        ReadOnlySpan<byte> span,
        MatchPlan plan,
        RawSink raw,
        out bool matched)
    {
        matched = false;
        var text = span[TextFiles.Utf8BomLength(span)..];
        var scanner = plan.LineScanner;
        var length = 1; // A lower bound is sufficient unless checking a word boundary.
        if (scanner == null)
        {
            if (!CanHandle(plan) || !plan.Literals!.TryAsciiOr(plan.IgnoreCase, out scanner, out _, out var lengths)
                || lengths.Length != 1)
            {
                return false;
            }

            length = lengths[0];
        }

        if (plan.HasFoldedKelvin(text))
        {
            return false;
        }

        // A recorded miss means the needle is absent. For a positive search that
        // is an empty report. For -v it is every line, so the scan still runs.
        if (!plan.Invert && _state is { Active: true, NonAscii: false, Hit: < 0 })
        {
            return true;
        }

        if (plan.Invert)
        {
            // -w and a needle that can cross a line are not this complement.
            if (plan.Word || !scanner.IsLineLocal || !CollectRawInverted(text, plan, scanner, raw))
            {
                return false;
            }

            matched = raw.Rows.Count > 0;
            return true;
        }

        if (!plan.OneRowPerLine)
        {
            // Two literals can match at one place, and the match engines pick between them.
            if (plan.Literals == null || !plan.Literals.TryAsciiOr(plan.IgnoreCase, out _, out _, out var each) || each.Length != 1)
            {
                return false;
            }

            length = each[0];
        }

        if (!CollectRaw(text, plan, scanner, length, raw))
        {
            return false;
        }

        matched = raw.Rows.Count > 0;
        return true;
    }

    /// <summary>
    /// ASCII or UTF-8 substring counts need neither line strings nor whole-file UTF-8
    /// validation. LF cannot occur within a multibyte character, and no character outside
    /// ASCII folds to an ASCII letter here.
    /// </summary>
    public static bool TryCountLines(ReadOnlySpan<byte> span, MatchPlan plan, out int lines)
    {
        lines = 0;
        if (!plan.CountLinesOnly || plan.WantsContext)
        {
            return false;
        }

        var limit = plan.MaxCount ?? int.MaxValue;
        span = span[TextFiles.Utf8BomLength(span)..];
        if (plan.LineScanner is { } scanner)
        {
            // -m already counted these lines while the file was being read.
            if (!plan.Invert && _state is { Active: true, NonAscii: false } state)
            {
                lines = state.MatchedLines;
                return true;
            }

            if (plan.HasFoldedKelvin(span))
            {
                return false;
            }

            if (plan.Invert)
            {
                var total = span.Count((byte)'\n') + (!span.IsEmpty && span[^1] != (byte)'\n' ? 1 : 0);
                lines = Math.Min(limit, total - CountLines(scanner, span, int.MaxValue));
                return true;
            }

            lines = CountLines(scanner, span, limit);
            return true;
        }

        if (!plan.Word || !CanHandle(plan)
            || !plan.Literals!.TryAsciiOr(plan.IgnoreCase, out var any, out var each, out var lengths))
        {
            return false;
        }

        lines = CountWordLines(span, any, each, lengths, limit);
        return true;
    }

    private static int CountLines(SimdLiteralScanner scanner, ReadOnlySpan<byte> span, int limit)
    {
        var from = 0;
        var lines = 0;
        while (from < span.Length && lines < limit)
        {
            var rel = scanner.IndexOfAny(span[from..]);
            if (rel < 0)
            {
                return lines;
            }

            var index = from + rel;
            lines++;
            var newline = span[index..].IndexOf((byte)'\n');
            if (newline < 0)
            {
                return lines;
            }

            from = index + newline + 1;
        }

        return lines;
    }

    private static int CountWordLines(
        ReadOnlySpan<byte> span,
        SimdLiteralScanner any,
        SimdLiteralScanner[]? each,
        int[] lengths,
        int limit)
    {
        var from = 0;
        var lines = 0;
        while (from < span.Length && lines < limit)
        {
            var best = -1;
            for (var n = 0; n < lengths.Length; n++)
            {
                var scanner = each == null ? any : each[n];
                var index = Find(scanner, span, from, lengths[n], word: true);
                if (index >= 0 && (best < 0 || index < best))
                {
                    best = index;
                }
            }

            if (best < 0)
            {
                return lines;
            }

            lines++;
            var newline = span[best..].IndexOf((byte)'\n');
            if (newline < 0)
            {
                return lines;
            }

            from = best + newline + 1;
        }

        return lines;
    }

    private static bool HasHit(ReadOnlySpan<byte> span, MatchPlan plan)
    {
        plan.Literals!.TryAsciiOr(plan.IgnoreCase, out var any, out var each, out var lengths);
        if (!plan.Word)
        {
            return any.IndexOfAny(span) >= 0;
        }

        for (var n = 0; n < lengths.Length; n++)
        {
            var scanner = each == null ? any : each[n];
            if (Find(scanner, span, 0, lengths[n], word: true) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when some line does not contain <paramref name="scanner"/>. Empty input has
    /// no lines. Only the current line is searched, so a miss on the first line does
    /// not read the rest of the needle scan.
    /// </summary>
    private static bool HasNonMatchingLine(SimdLiteralScanner scanner, ReadOnlySpan<byte> span)
    {
        var index = 0;
        while (index < span.Length)
        {
            var newline = span[index..].IndexOf((byte)'\n');
            var lineEnd = newline < 0 ? span.Length : index + newline;
            if (scanner.IndexOfAny(span[index..lineEnd]) < 0)
            {
                return true;
            }

            if (newline < 0)
            {
                return false;
            }

            index = lineEnd + 1;
        }

        return false;
    }

    /// <summary>
    /// One row per line that does not contain the needle. Column is 1. A trailing CR
    /// is not part of the line. False when a printed line would not round-trip through
    /// the UTF-8 decoder, so the string path can emit U+FFFD instead.
    /// </summary>
    private static bool CollectRawInverted(
        ReadOnlySpan<byte> span,
        MatchPlan plan,
        SimdLiteralScanner scanner,
        RawSink raw)
    {
        if (!Ascii.IsValid(span) && !System.Text.Unicode.Utf8.IsValid(span))
        {
            return false;
        }

        var limit = plan.MaxCount ?? int.MaxValue;
        var line = 1;
        var index = 0;
        var nextHit = NextHit(scanner, span, 0);
        while (index < span.Length && raw.Rows.Count < limit)
        {
            var newline = span[index..].IndexOf((byte)'\n');
            var lineEnd = newline < 0 ? span.Length : index + newline;
            if (nextHit >= 0 && nextHit < index)
            {
                nextHit = NextHit(scanner, span, index);
            }

            var matches = nextHit >= index && nextHit < lineEnd;
            if (!matches)
            {
                var contentEnd = lineEnd;
                if (contentEnd > index && span[contentEnd - 1] == (byte)'\r')
                {
                    contentEnd--;
                }

                raw.Add(span[index..contentEnd], line, 1, index);
            }
            else
            {
                nextHit = NextHit(scanner, span, newline < 0 ? span.Length : lineEnd + 1);
            }

            line++;
            index = newline < 0 ? span.Length : lineEnd + 1;
        }

        return true;
    }

    private static int NextHit(SimdLiteralScanner scanner, ReadOnlySpan<byte> span, int from)
    {
        if ((uint)from >= (uint)span.Length)
        {
            return -1;
        }

        var relative = scanner.IndexOfAny(span[from..]);
        return relative < 0 ? -1 : from + relative;
    }

    /// <summary>
    /// One output row per matching line, in file order, across all literals. A line with
    /// several hits reports the first one, and the line body is copied as-is. With <c>-o</c>
    /// and <c>--vimgrep</c> each hit of the one literal has a row. False when a printed line is not valid UTF-8 and the decoded path must confirm instead.
    /// </summary>
    private static bool CollectRaw(
        ReadOnlySpan<byte> span,
        MatchPlan plan,
        SimdLiteralScanner scanner,
        int length,
        RawSink raw)
    {
        var limit = plan.MaxCount ?? int.MaxValue;
        var line = 1;
        var lineStart = 0;
        var from = 0;
        for (var lines = 0; lines < limit && from <= span.Length - length; lines++)
        {
            var index = Find(scanner, span, from, length, plan.Word);
            if (index < 0)
            {
                return true;
            }

            // Sparse matches can skip thousands of lines. Count LF in SIMD and
            // search backward for the last one instead of visiting each line.
            var skipped = span[lineStart..index];
            var last = skipped.LastIndexOf((byte)'\n');
            if (last >= 0)
            {
                line += skipped[..(last + 1)].Count((byte)'\n');
                lineStart += last + 1;
            }

            var newline = span[index..].IndexOf((byte)'\n');
            var end = newline < 0 ? span.Length : index + newline;
            var textEnd = end;
            if (textEnd > lineStart && span[textEnd - 1] == (byte)'\r')
            {
                textEnd--;
            }

            var lineSpan = span[lineStart..textEnd];
            var ascii = Ascii.IsValid(lineSpan);
            if (!ascii && !System.Text.Unicode.Utf8.IsValid(lineSpan))
            {
                return false;
            }

            var column = ascii ? index - lineStart + 1 : TextFiles.Column(span, lineStart, index);
            if (plan.OneRowPerLine)
            {
                raw.Add(lineSpan, line, column, lineStart);
            }
            else
            {
                while (true)
                {
                    raw.Add(plan.RawMatchText ? span.Slice(index, length) : lineSpan, line, column, plan.RawMatchText ? index : lineStart);
                    var next = Find(scanner, span[..end], index + length, length, plan.Word);
                    if (next < 0)
                    {
                        break;
                    }

                    column += ascii ? next - index : Encoding.UTF8.GetCharCount(span[index..next]);
                    index = next;
                }
            }

            if (newline < 0)
            {
                return true;
            }

            // One row per line: skip the rest of this line's hits.
            lineStart = end + 1;
            line++;
            from = lineStart;
        }

        return true;
    }

    /// <summary>False when a hit sits in a file that is not UTF-8 and columns must be decoded.</summary>
    private static bool Collect(ReadOnlySpan<byte> span, string relativePath, MatchPlan plan, List<SearchMatch> matches)
    {
        span = span[TextFiles.Utf8BomLength(span)..];
        plan.Literals!.TryAsciiOr(plan.IgnoreCase, out var any, out var each, out var lengths);
        var hits = new List<Hit>(4);
        if (plan.StopAtFirst)
        {
            var bestAt = int.MaxValue;
            var bestLen = 0;
            for (var n = 0; n < lengths.Length; n++)
            {
                var scanner = each == null ? any : each[n];
                var idx = Find(scanner, span, 0, lengths[n], plan.Word);
                if (idx >= 0 && idx < bestAt)
                {
                    bestAt = idx;
                    bestLen = lengths[n];
                }
            }

            if (bestAt == int.MaxValue)
            {
                return true;
            }

            hits.Add(new Hit(bestAt, bestLen));
        }
        else if (plan.Word && plan.MaxCount is int wordMax && lengths.Length == 1)
        {
            var len = lengths[0];
            var scanner = each == null ? any : each[0];
            var from = 0;
            var line = 1;
            var cursor = 0;
            var kept = 0;
            var last = 0;
            while (from <= span.Length - len)
            {
                var idx = Find(scanner, span, from, len, word: true);
                if (idx < 0)
                {
                    break;
                }

                for (var i = cursor; i < idx; i++)
                {
                    if (span[i] == (byte)'\n')
                    {
                        line++;
                    }
                }

                cursor = idx;
                if (kept == 0 || line != last)
                {
                    if (kept >= wordMax)
                    {
                        break;
                    }

                    kept++;
                    last = line;
                }

                hits.Add(new Hit(idx, len));
                from = idx + len;
            }
        }
        else
        {
            var exclusive = int.MaxValue;
            if (!plan.Word && plan.MaxCount is int maxLines && maxLines > 0 && !PatternHasNewline(plan))
            {
                exclusive = MatchingPrefixEnd(any, span, maxLines);
            }

            for (var n = 0; n < lengths.Length; n++)
            {
                var scanner = each == null ? any : each[n];
                var len = lengths[n];
                var from = 0;
                while (from < exclusive && from <= span.Length - len)
                {
                    var idx = Find(scanner, span, from, len, plan.Word);
                    if (idx < 0 || idx >= exclusive)
                    {
                        break;
                    }

                    hits.Add(new Hit(idx, len));
                    from = idx + len;
                }
            }

            // A single scanner already produces strictly increasing offsets.
            if (lengths.Length > 1 && hits.Count > 1)
            {
                hits.Sort(static (left, right) =>
                {
                    var index = left.Index.CompareTo(right.Index);
                    return index != 0 ? index : left.Length.CompareTo(right.Length);
                });
                var deduped = new List<Hit>(hits.Count);
                foreach (var hit in hits)
                {
                    if (deduped.Count > 0)
                    {
                        var last = deduped[^1];
                        if (last.Index == hit.Index && last.Length == hit.Length)
                        {
                            continue;
                        }
                    }

                    deduped.Add(hit);
                }

                hits = deduped;
            }
        }

        if (hits.Count == 0)
        {
            return true;
        }

        var before = matches.Count;
        // One hit per file is the common confirm. Counting newlines up to that
        // hit avoids building a line-start table for the rest of the file.
        if (!plan.WantsContext && hits.Count == 1)
        {
            return EmitOne(span, relativePath, hits[0], matches, plan);
        }

        var starts = LineStarts(span);
        var charStarts = CharStarts(span, starts);
        var lineCount = span.Length == 0 ? 0 : span[^1] == (byte)'\n' ? starts.Length - 1 : starts.Length;
        // Hits are in order. A minified line can contain the needle thousands of times;
        // one string (and one context pair) is shared by every hit on that line, and only
        // that line is checked for UTF-8 validity. An ASCII needle matches the same bytes
        // in UTF-8, and 0x0A never appears inside a multi-byte sequence, so the hit is real.
        // Byte offsets stop being character offsets on a non-ASCII line, and only that
        // line's column is counted in characters.
        var sharedLine = 0;
        var columnFrom = 0;
        var utf16Column = 1;
        var sharedAscii = true;
        string? sharedText = null;
        IReadOnlyList<ContextLine>? sharedBefore = null;
        IReadOnlyList<ContextLine>? sharedAfter = null;
        var lineNumber = 1;
        foreach (var hit in hits)
        {
            while (lineNumber < starts.Length && starts[lineNumber] <= hit.Index)
            {
                lineNumber++;
            }

            var column = hit.Index - starts[lineNumber - 1] + 1;
            if (sharedText == null || lineNumber != sharedLine)
            {
                sharedLine = lineNumber;
                columnFrom = starts[lineNumber - 1];
                utf16Column = 1;
                var (textStart, textEnd) = LineBounds(span, starts, lineNumber);
                var lineSpan = span[textStart..textEnd];
                sharedAscii = Ascii.IsValid(lineSpan);
                if (!sharedAscii && !System.Text.Unicode.Utf8.IsValid(lineSpan))
                {
                    matches.RemoveRange(before, matches.Count - before);
                    return false;
                }

                sharedText = plan.NeedLineText ? Text(lineSpan) : "";
                (sharedBefore, sharedAfter) = Context(span, starts, charStarts, lineCount, lineNumber, plan);
            }

            if (!sharedAscii)
            {
                // ASCII needles always start on a UTF-8 boundary. Count only the
                // new interval, even on a minified line with thousands of hits.
                utf16Column += Encoding.UTF8.GetCharCount(span[columnFrom..hit.Index]);
                columnFrom = hit.Index;
                column = utf16Column;
            }

            matches.Add(new SearchMatch(
                relativePath,
                lineNumber,
                column,
                plan.NeedMatchText ? Text(span.Slice(hit.Index, hit.Length)) : "",
                sharedText,
                sharedBefore,
                sharedAfter,
                charStarts[lineNumber - 1] + column - 1));
        }

        return true;
    }

    private static bool EmitOne(ReadOnlySpan<byte> span, string relativePath, Hit hit, List<SearchMatch> matches, MatchPlan plan)
    {
        var index = hit.Index;
        var line = 1 + span[..index].Count((byte)'\n');
        var newline = span[..index].LastIndexOf((byte)'\n');
        var start = newline < 0 ? 0 : newline + 1;
        var rel = span[(index + hit.Length)..].IndexOf((byte)'\n');
        var end = rel < 0 ? span.Length : index + hit.Length + rel;
        var textEnd = end;
        if (textEnd > start && span[textEnd - 1] == (byte)'\r')
        {
            textEnd--;
        }

        var lineSpan = span[start..Math.Max(start, textEnd)];
        var ascii = Ascii.IsValid(lineSpan);
        if (!ascii && !System.Text.Unicode.Utf8.IsValid(lineSpan))
        {
            return false;
        }

        var needText = plan.NeedLineText || plan.NeedMatchText;
        var column = ascii ? index - start + 1 : TextFiles.Column(span, start, index);
        matches.Add(new SearchMatch(
            relativePath,
            line,
            column,
            needText ? Text(span.Slice(index, hit.Length)) : "",
            needText ? Text(lineSpan) : "",
            null,
            null,
            (ascii && Ascii.IsValid(span[..start]) ? start : Encoding.UTF8.GetCharCount(span[..start])) + column - 1));
        return true;
    }

    /// <summary>
    /// Byte index where hits past the first <paramref name="maxLines"/> matching lines begin.
    /// The scanner is not word-aware; callers skip this when <c>-w</c> is set.
    /// </summary>
    private static int MatchingPrefixEnd(SimdLiteralScanner scanner, ReadOnlySpan<byte> span, int maxLines)
    {
        var from = 0;
        var lines = 0;
        while (from < span.Length && lines < maxLines)
        {
            var rel = scanner.IndexOfAny(span[from..]);
            if (rel < 0)
            {
                return span.Length;
            }

            var idx = from + rel;
            var nl = span[idx..].IndexOf((byte)'\n');
            lines++;
            if (nl < 0)
            {
                return span.Length;
            }

            from = idx + nl + 1;
        }

        return from;
    }

    private static int Find(SimdLiteralScanner scanner, ReadOnlySpan<byte> span, int from, int length, bool word)
    {
        while (from <= span.Length - length)
        {
            var rel = scanner.IndexOfAny(span[from..]);
            if (rel < 0)
            {
                return -1;
            }

            var idx = from + rel;
            if (!word || WordBoundary.At(span, idx, length))
            {
                return idx;
            }

            from = idx + 1;
        }

        return -1;
    }

    private static int[] LineStarts(ReadOnlySpan<byte> span)
    {
        // Count is vectorized; the second pass only visits newlines, not every byte.
        var starts = new int[1 + span.Count((byte)'\n')];
        var n = 1;
        var from = 0;
        while (true)
        {
            var rel = span[from..].IndexOf((byte)'\n');
            if (rel < 0)
            {
                break;
            }

            from += rel + 1;
            starts[n++] = from;
        }

        return starts;
    }

    /// <summary>UTF-16 index of each line start, which is what a match offset counts in.</summary>
    private static int[] CharStarts(ReadOnlySpan<byte> span, int[] starts)
    {
        if (Ascii.IsValid(span))
        {
            return starts;
        }

        var chars = new int[starts.Length];
        for (var i = 1; i < starts.Length; i++)
        {
            chars[i] = chars[i - 1] + Encoding.UTF8.GetCharCount(span[starts[i - 1]..starts[i]]);
        }

        return chars;
    }

    /// <summary>Line text bounds after the trailing CR is dropped. <c>End</c> is exclusive.</summary>
    private static (int Start, int End) LineBounds(ReadOnlySpan<byte> span, int[] starts, int line)
    {
        var start = LineStart(starts, line);
        var end = line < starts.Length ? starts[line] - 1 : span.Length;
        if (end > start && span[end - 1] == (byte)'\r')
        {
            end--;
        }

        return (start, end < start ? start : end);
    }

    private static string LineText(ReadOnlySpan<byte> span, int[] starts, int line)
    {
        if (line < 1 || line > starts.Length)
        {
            return "";
        }

        var (start, end) = LineBounds(span, starts, line);
        return Text(span[start..end]);
    }

    /// <summary>1-based line start offset, for the non-ASCII column count.</summary>
    private static int LineStart(int[] starts, int line) =>
        line >= 1 && line <= starts.Length ? starts[line - 1] : 0;

    private static string Text(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);

    private static (IReadOnlyList<ContextLine>? Before, IReadOnlyList<ContextLine>? After) Context(
        ReadOnlySpan<byte> span,
        int[] starts,
        int[] charStarts,
        int lineCount,
        int line,
        MatchPlan plan)
    {
        if (!plan.WantsContext)
        {
            return (null, null);
        }

        return (SliceBefore(span, starts, charStarts, line, plan.Before), SliceAfter(span, starts, charStarts, lineCount, line, plan.After));
    }

    private static ContextLine[] SliceBefore(ReadOnlySpan<byte> span, int[] starts, int[] charStarts, int line, int count)
    {
        if (count <= 0)
        {
            return [];
        }

        var startLine = count >= line ? 1 : line - count;
        var length = line - startLine;
        if (length <= 0)
        {
            return [];
        }

        var lines = new ContextLine[length];
        for (var i = 0; i < length; i++)
        {
            var number = startLine + i;
            lines[i] = new ContextLine(number, LineText(span, starts, number), number - 1 < starts.Length ? charStarts[number - 1] : 0);
        }

        return lines;
    }

    private static ContextLine[] SliceAfter(ReadOnlySpan<byte> span, int[] starts, int[] charStarts, int lineCount, int line, int count)
    {
        if (count <= 0 || line >= lineCount)
        {
            return [];
        }

        var available = lineCount - line;
        var take = count >= available ? available : count;
        var lines = new ContextLine[take];
        for (var i = 0; i < take; i++)
        {
            var number = line + 1 + i;
            lines[i] = new ContextLine(number, LineText(span, starts, number), number - 1 < starts.Length ? charStarts[number - 1] : 0);
        }

        return lines;
    }

    private readonly record struct Hit(int Index, int Length);

    private sealed class StopState
    {
        public StopState() => Stop = OnRead;

        public ReadStop Stop { get; }

        public bool Active { get; set; }

        public int Hit { get; private set; } = -1;

        public bool NonAscii { get; private set; }

        private SimdLiteralScanner? _scanner;

        private int _scan;

        private int _maxLength;

        private int _lineLimit;

        private int _afterLines;

        public int MatchedLines { get; private set; }

        private int _validated;
        private bool _existenceOnly;

        private bool _awaitingLineEnd;

        private int _holdIndex;

        private bool _collectingAfter;

        private int _afterScan;

        private int _afterSeen;

        public void Arm(SimdLiteralScanner scanner, int maxLength, int lineLimit, int afterLines, bool existenceOnly)
        {
            _scanner = scanner;
            _existenceOnly = existenceOnly;
            _maxLength = Math.Max(1, maxLength);
            _lineLimit = Math.Max(1, lineLimit);
            _afterLines = Math.Max(0, afterLines);
            _scan = 0;
            MatchedLines = 0;
            _validated = 0;
            _awaitingLineEnd = false;
            _collectingAfter = false;
            _afterScan = 0;
            _afterSeen = 0;
            Hit = -1;
            NonAscii = false;
            Active = true;
        }

        private bool OnRead(ReadOnlySpan<byte> span, bool endOfFile)
        {
            if (!Active || _scanner == null || NonAscii)
            {
                return false;
            }

            if (_collectingAfter)
            {
                return ConsumeAfter(span, endOfFile);
            }

            while (true)
            {
                if (_awaitingLineEnd)
                {
                    var held = span[_holdIndex..].IndexOf((byte)'\n');
                    if (held < 0)
                    {
                        if (!endOfFile)
                        {
                            _holdIndex = span.Length;
                            return false;
                        }

                        return FinishMatchingLine(span, span.Length, endOfFile);
                    }

                    _awaitingLineEnd = false;
                    if (FinishMatchingLine(span, _holdIndex + held + 1, endOfFile))
                    {
                        return true;
                    }

                    continue;
                }

                if (_scan > span.Length)
                {
                    _scan = 0;
                }

                // A miss is final for an ASCII needle, so the bytes are not validated.
                // Only a hit checks that the prefix is ASCII, and only the new window is scanned.
                var rel = _scanner.IndexOfAny(span[_scan..]);
                if (rel < 0)
                {
                    _scan = endOfFile ? span.Length : Math.Max(_scan, span.Length - _maxLength + 1);
                    return false;
                }

                var idx = _scan + rel;
                // A case-sensitive ASCII substring proves existence even within
                // UTF-8. No need to read the rest of a very long matching line.
                if (_existenceOnly)
                {
                    Hit = idx;
                    return true;
                }

                if (_validated == 0)
                {
                    _validated = Math.Min(TextFiles.Utf8BomLength(span), idx);
                }

                if (!Ascii.IsValid(span[_validated..(idx + 1)]))
                {
                    NonAscii = true;
                    return false;
                }

                _validated = idx + 1;
                if (Hit < 0)
                {
                    Hit = idx;
                }

                MatchedLines++;
                var newline = span[idx..].IndexOf((byte)'\n');
                if (newline < 0)
                {
                    if (!endOfFile)
                    {
                        _awaitingLineEnd = true;
                        _holdIndex = span.Length;
                        return false;
                    }

                    return true;
                }

                if (FinishMatchingLine(span, idx + newline + 1, endOfFile))
                {
                    return true;
                }
            }
        }

        private bool FinishMatchingLine(ReadOnlySpan<byte> span, int lineEnd, bool endOfFile)
        {
            if (MatchedLines < _lineLimit)
            {
                _scan = lineEnd;
                return false;
            }

            if (_afterLines <= 0)
            {
                return true;
            }

            _collectingAfter = true;
            _afterScan = lineEnd;
            _afterSeen = 0;
            return ConsumeAfter(span, endOfFile);
        }

        private bool ConsumeAfter(ReadOnlySpan<byte> span, bool endOfFile)
        {
            for (var i = _afterScan; i < span.Length; i++)
            {
                if (span[i] == (byte)'\n')
                {
                    _afterSeen++;
                    if (_afterSeen >= _afterLines)
                    {
                        return true;
                    }
                }
            }

            _afterScan = span.Length;
            return endOfFile;
        }
    }
}
