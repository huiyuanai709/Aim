using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// Byte meta-engine for one ASCII pattern, in the shape of ripgrep's
/// <c>regex_automata::meta::Regex</c>. An exact literal or a small literal
/// alternation is the match (SIMD / Teddy). Otherwise a required-literal
/// prefilter with no false negatives narrows the haystack, and a lazy byte DFA
/// reports match spans. The Pike VM is the fallback when the DFA cannot be built
/// (<c>\Z</c>, or a state cap). Backreferences and lookaround never reach here.
/// </summary>
internal sealed class MetaRegex
{
    private readonly ByteProgram? _fast;
    private readonly LazyDfa? _dfa;
    private readonly PikeProgram? _pike;
    private readonly LiteralQuery? _literals;
    private readonly bool _ignoreCase;
    private readonly SimdLiteralScanner? _lineNeedle;
    private readonly byte[] _lineBytes = [];
    private readonly bool _atLineStart;
    private readonly Func<ReadOnlySpan<byte>, int, int>? _findLineHit;
    private readonly Func<ReadOnlySpan<byte>, int, int>? _findAnyHit;

    private MetaRegex(ByteProgram? fast, LazyDfa? dfa, PikeProgram? pike, LiteralQuery? literals, byte[] required, bool ignoreCase)
    {
        _fast = fast;
        _dfa = dfa;
        _pike = pike;
        _literals = literals;
        _ignoreCase = ignoreCase;
        _findLineHit = fast switch
        {
            ClassRunProgram { SingleByteSuffices: true } run => run.NextMember,
            SequenceProgram { IsLineLocal: true } sequence => sequence.NextMatch,
            ClassSequenceProgram sequence => sequence.NextMatch,
            WordLiteralProgram { LineLocal: true } word => word.NextMatch,
            LineStartLiteralProgram { LineLocal: true } start => start.NextMatch,
            _ => null,
        };
        _findAnyHit = _findLineHit;
        if (dfa == null || pike == null || CanCrossLine(pike))
        {
            return;
        }

        if (!HasAbsoluteAnchor(pike))
        {
            _lineNeedle = literals?.LineScanner(ignoreCase);
            if (_lineNeedle == null && !dfa.HasWindow && required is [var rarest, ..]
                && ByteFrequency.PerMille(rarest) <= MaxLineByteFrequency)
            {
                _lineBytes = required;
            }
        }

        // The first instruction after Save must be ^ on every branch. Checking
        // the parsed program also rules out escaped carets and ^foo|bar.
        var insts = pike.Instructions;
        _atLineStart = !HasLineFilter && insts[insts[pike.AnchoredStart].X].Op == PikeProgram.Op.Bol;

        // A literal at the end of the match gives the start with a short walk back, without the rest of the line.
        if (dfa.NeverEmpty && !_atLineStart && !(_lineNeedle != null && dfa.ContextFree && literals!.HasSuffix))
        {
            _findLineHit = NextLineHit;
            _findAnyHit = NextLineHitEnd;
        }
    }

    /// <summary>A byte more common than this is on too many lines to choose them by it.</summary>
    private const int MaxLineByteFrequency = 12;

    private bool HasLineFilter => _lineNeedle != null || _lineBytes.Length != 0;

    public static MetaRegex Wrap(ByteProgram program, string pattern, bool ignoreCase)
    {
        ByteProgram? fast = program is LiteralProgram or LiteralAltProgram or ClassRunProgram or SequenceProgram or ClassBoundaryProgram
            or LiteralGapProgram or ClassSequenceProgram or WordLiteralProgram or LineStartLiteralProgram
            ? program
            : null;
        PikeProgram? pike = null;
        LazyDfa? dfa = null;
        if (fast == null)
        {
            pike = program switch
            {
                PikeProgram direct => direct,
                DfaProgram wrapped => wrapped.Pike,
                _ => null,
            };
            if (pike != null && LazyDfa.TryCreate(pike, out var built))
            {
                dfa = built;
            }
        }

        var literals = LiteralQuery.FromPatterns([pattern], regex: true);
        return new MetaRegex(fast, dfa, pike, literals, program.RequiredBytes, ignoreCase);
    }

    /// <summary>
    /// ASCII literals around a dot keep the same spans in valid UTF-8: a lead or
    /// continuation byte is never an ASCII literal, and newline is never inside one.
    /// </summary>
    public bool Utf8Safe => _fast is LiteralGapProgram;

    /// <summary>A same-line literal gap. Null when the dot matches newline.</summary>
    public LiteralGapProgram? LineGap => _fast is LiteralGapProgram gap && !gap.DotAll ? gap : null;

    /// <summary>
    /// <c>-l</c> can search before the full-file ASCII scan. A class sequence miss
    /// reads the whole file either way, and scanning it cold is slower than the
    /// ASCII pass warming the bytes first. A boundary or a literal gap often hits
    /// early and would otherwise fault every page of a large map.
    /// </summary>
    public bool StopBeforeAsciiScan => _fast is LiteralGapProgram or ClassBoundaryProgram;

    public bool TryCountLines(ReadOnlySpan<byte> text, bool allowNewline, int limit, out int lines)
    {
        if (_atLineStart)
        {
            lines = ScanLineStarts(text, limit, null, null);
            return true;
        }

        if (_findLineHit != null)
        {
            lines = ScanMatches(text, limit, null);
            return true;
        }

        if (_fast is ClassBoundaryProgram boundary)
        {
            lines = boundary.CountLines(text, allowNewline, limit);
            return true;
        }

        if (_fast is LiteralGapProgram gap)
        {
            lines = gap.CountLines(text, allowNewline, limit);
            return true;
        }

        lines = 0;
        return false;
    }

    public bool TryWriteRaw(ReadOnlySpan<byte> text, bool allowNewline, RawSink raw, int limit)
    {
        if (_atLineStart)
        {
            ScanLineStarts(text, limit, null, raw);
            return true;
        }

        if (_findLineHit != null)
        {
            ScanMatches(text, limit, raw);
            return true;
        }

        if (_fast is ClassBoundaryProgram boundary)
        {
            return boundary.TryWriteRaw(text, allowNewline, raw, limit);
        }

        if (_fast is LiteralGapProgram gap)
        {
            return gap.TryWriteRaw(text, allowNewline, raw, limit);
        }

        return false;
    }

    public void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        if (_fast != null)
        {
            _fast.Collect(text, allowNewline, stopAtFirst, hits);
            return;
        }

        if (_dfa == null)
        {
            _pike?.Collect(text, allowNewline, stopAtFirst, hits);
            return;
        }

        if (_atLineStart)
        {
            ScanLineStarts(text, stopAtFirst ? 1 : int.MaxValue, hits, null);
            return;
        }

        if (HasLineFilter)
        {
            if (_lineNeedle == null || !_dfa.ContextFree || !CollectFromSuffix(text, allowNewline, stopAtFirst, hits))
            {
                CollectLines(text, stopAtFirst, hits);
            }

            return;
        }

        if (_literals != null && _literals.Misses(text, _ignoreCase))
        {
            return;
        }

        _dfa.Collect(text, allowNewline, stopAtFirst, hits);
    }

    // For line-local classes and sequences, a count or plain row only needs the
    // first hit. A dense line can contain millions of later matches.
    private int ScanMatches(ReadOnlySpan<byte> text, int limit, RawSink? raw)
    {
        var from = 0;
        var line = 1;
        var count = 0;
        while (count < limit && from < text.Length)
        {
            var at = raw == null ? _findAnyHit!(text, from) : _findLineHit!(text, from);
            if (at == text.Length)
            {
                break;
            }

            count++;
            var lf = text[at..].IndexOf((byte)'\n');
            var end = lf < 0 ? text.Length : at + lf;
            if (raw != null)
            {
                var skipped = text[from..at];
                var start = from + skipped.LastIndexOf((byte)'\n') + 1;
                line += skipped[..(start - from)].Count((byte)'\n');
                var stop = end > start && text[end - 1] == (byte)'\r' ? end - 1 : end;
                raw.Add(text[start..stop], line, at - start + 1, start);
                line++;
            }

            from = end + 1;
        }

        return count;
    }

    // Only a line start can match, and a successful match cannot consume LF.
    // Keep the full input for anchors such as \z. A failed prefix can skip to
    // the next LF with IndexOf instead of running the DFA over every byte.
    private int ScanLineStarts(ReadOnlySpan<byte> text, int limit, List<ByteMatch>? hits, RawSink? raw)
    {
        var count = 0;
        var start = 0;
        for (var line = 1; count < limit; line++)
        {
            var matched = _dfa!.TryAnchored(text, start, text.Length, out var end);
            if (matched)
            {
                count++;
                hits?.Add(new ByteMatch(start, end - start));
                if (raw == null && count == limit)
                {
                    break;
                }
            }

            var lf = text[start..].IndexOf((byte)'\n');
            if (matched && raw != null)
            {
                var stop = lf < 0 ? text.Length : start + lf;
                if (stop > start && text[stop - 1] == (byte)'\r')
                {
                    stop--;
                }

                raw.Add(text[start..stop], line, 1, start);
            }

            if (lf < 0)
            {
                break;
            }

            start += lf + 1;
        }

        return count;
    }

    /// <summary>
    /// The required literal's offset is the anchor. Reverse from the end of that literal
    /// to the match start, then an anchored forward scan only covers the match. The bytes
    /// before the match are not fed to the automaton. The pattern has no <c>^ $ \b</c> and no class with a
    /// newline, so the automaton stops at the line break by itself. False when no single suffix literal is available.
    /// </summary>
    private bool CollectFromSuffix(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var offsets = Offsets();
        if (!_literals!.TrySuffixOffsets(text, _ignoreCase, offsets, out var literalLength))
        {
            return false;
        }

        var scanFrom = 0;
        var index = 0;
        var local = LocalHits();
        while (index < offsets.Count)
        {
            var literal = offsets[index];
            if (literal < scanFrom)
            {
                index++;
                continue;
            }

            var literalEnd = literal + literalLength;
            if (literalEnd > text.Length)
            {
                break;
            }

            var limitStart = scanFrom;
            var limitEnd = text.Length;
            var start = _dfa!.MatchStart(text, literalEnd);
            if (start >= limitStart && start <= literal
                && _dfa.TryAnchored(text, start, limitEnd, out var end)
                && end >= literalEnd)
            {
                hits.Add(new ByteMatch(start, end - start));
                if (stopAtFirst)
                {
                    return true;
                }

                scanFrom = end > start ? end : start + 1;
                continue;
            }

            // The literal is not a valid end (the pattern continues past it, or the
            // reverse start falls outside this line). Confirm the slice with the forward DFA.
            if (!allowNewline)
            {
                var lineStart = LineStart(text, literal);
                if (lineStart > limitStart)
                {
                    limitStart = lineStart;
                }

                limitEnd = LineEnd(text, literal);
            }

            local.Clear();
            // An earlier hit on this line leaves limitStart inside it, and ^ or \b has to see what comes before.
            var sliceStart = LineStart(text, limitStart);
            _dfa.Collect(text[sliceStart..limitEnd], allowNewline, stopAtFirst, local, limitStart - sliceStart);
            foreach (var hit in local)
            {
                hits.Add(new ByteMatch(hit.Index + sliceStart, hit.Length));
                if (stopAtFirst)
                {
                    return true;
                }
            }

            scanFrom = limitEnd > scanFrom ? limitEnd : scanFrom + 1;
        }

        return true;
    }

    private static int LineStart(ReadOnlySpan<byte> text, int index)
    {
        if (index <= 0)
        {
            return 0;
        }

        var newline = text[..index].LastIndexOf((byte)'\n');
        return newline < 0 ? 0 : newline + 1;
    }

    private static int LineEnd(ReadOnlySpan<byte> text, int index)
    {
        var relative = text[index..].IndexOf((byte)'\n');
        return relative < 0 ? text.Length : index + relative;
    }

    private static bool ContainsNewline(ReadOnlySpan<byte> text, int index, int length)
    {
        var end = index + length;
        if (end > text.Length)
        {
            end = text.Length;
        }

        for (var i = index; i < end; i++)
        {
            if (text[i] == (byte)'\n')
            {
                return true;
            }
        }

        return false;
    }

    [ThreadStatic]
    private static List<int>? _offsets;

    [ThreadStatic]
    private static List<ByteMatch>? _local;

    private static List<int> Offsets()
    {
        var list = _offsets;
        if (list == null)
        {
            list = new List<int>(16);
            _offsets = list;
        }

        return list;
    }

    private static List<ByteMatch> LocalHits()
    {
        var list = _local;
        if (list == null)
        {
            list = new List<ByteMatch>(4);
            _local = list;
        }

        return list;
    }

    private void CollectLines(ReadOnlySpan<byte> text, bool stopAtFirst, List<ByteMatch> hits)
    {
        for (var from = 0; TryNextLine(text, from, out var start, out var end); from = end + 1)
        {
            _dfa!.Collect(text, start, end, allowNewline: false, stopAtFirst, hits);
            if (stopAtFirst && hits.Count > 0)
            {
                return;
            }
        }
    }

    /// <summary>Start of the first match at or after the line start <paramref name="from"/>, or the text length.</summary>
    private int NextLineHit(ReadOnlySpan<byte> text, int from)
    {
        for (; TryNextLine(text, from, out var start, out var end); from = end + 1)
        {
            if (_dfa!.NextMatch(text, start, end, out var match, out _))
            {
                return match;
            }
        }

        return text.Length;
    }

    /// <summary>Like <see cref="NextLineHit"/>, with the last byte of the match, which needs no walk back.</summary>
    private int NextLineHitEnd(ReadOnlySpan<byte> text, int from)
    {
        for (; TryNextLine(text, from, out var start, out var end); from = end + 1)
        {
            var match = _dfa!.FirstEnd(text, start, end);
            if (match >= 0)
            {
                return match - 1;
            }
        }

        return text.Length;
    }

    /// <summary>
    /// The next line that has the literal or the bytes every match contains, or all the rest of the text when
    /// there is no such filter. <paramref name="from"/> is a line start.
    /// </summary>
    private bool TryNextLine(ReadOnlySpan<byte> text, int from, out int start, out int end)
    {
        start = from;
        end = text.Length;
        if (!HasLineFilter)
        {
            return from < text.Length;
        }

        while (from < text.Length)
        {
            var rest = text[from..];
            var found = _lineNeedle != null ? _lineNeedle.IndexOfAny(rest) : rest.IndexOf(_lineBytes[0]);
            if (found < 0)
            {
                return false;
            }

            start = from + rest[..found].LastIndexOf((byte)'\n') + 1;
            end = LineEnd(text, from + found);
            var complete = true;
            for (var i = 1; i < _lineBytes.Length && complete; i++)
            {
                complete = text[start..end].Contains(_lineBytes[i]);
            }

            if (complete)
            {
                return true;
            }

            from = end + 1;
        }

        return false;
    }

    private static bool CanCrossLine(PikeProgram pike)
    {
        var insts = pike.Instructions;
        // The unanchored prefix is an any-byte loop, and that class contains newline.
        // It sits outside the match, so it does not let a match cross a line.
        var skip = -1;
        var split = pike.UnanchoredStart;
        if ((uint)split < (uint)insts.Length && insts[split].Op == PikeProgram.Op.Split)
        {
            var any = insts[split].Y;
            if ((uint)any < (uint)insts.Length
                && insts[any].Op == PikeProgram.Op.Class
                && insts[any].M0 == ~0UL
                && insts[any].M1 == ~0UL
                && insts[any].M2 == ~0UL
                && insts[any].M3 == ~0UL)
            {
                skip = any;
            }
        }

        for (var pc = 0; pc < insts.Length; pc++)
        {
            if (pc == skip)
            {
                continue;
            }

            ref var inst = ref insts[pc];
            if (inst.Op == PikeProgram.Op.Class && ByteAutomaton.MaskHas(inst.M0, inst.M1, inst.M2, inst.M3, (byte)'\n'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAbsoluteAnchor(PikeProgram pike)
    {
        foreach (var inst in pike.Instructions)
        {
            if (inst.Op is PikeProgram.Op.Bos or PikeProgram.Op.Eos or PikeProgram.Op.Eow)
            {
                return true;
            }
        }

        return false;
    }
}
