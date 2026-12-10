using System.Buffers;

namespace Ngrep.Search;

/// <summary>
/// Lazy byte DFA over a Thompson NFA (<see cref="PikeProgram"/>).
/// One transition is an alphabet class, not a thread list. The forward scan reports the
/// end of the leftmost-first match; a reverse walk of the same NFA reports the start.
/// The DFA is built before search and then only read, so files can be searched in parallel.
/// Patterns that blow the state cap are searched with the Pike VM instead.
/// </summary>
internal sealed class LazyDfa
{
    private const int MaxStates = 4096;
    private const int MaxIncoming = 32;

    private readonly PikeProgram _pike;
    private readonly PikeProgram.Inst[] _insts;
    private readonly byte[] _classOf;
    private readonly ushort[] _forward;
    private readonly bool[] _endMatch;
    private readonly int[] _initial;
    private readonly bool _contextFree;
    private readonly int _savePc;
    private readonly int _matchPc;
    private readonly List<int>[] _epsPred;
    private readonly List<ClassPred>[] _classPred;
    private readonly SearchValues<byte>?[] _skip;
    private readonly int[] _anchored;
    private readonly int[][]? _revRows;
    private readonly ushort[]? _revFlatBytes;
    private readonly bool[]? _revSave;
    private readonly int[]? _revOrigin;
    private readonly SearchValues<byte>?[]? _revSkip;
    private readonly bool _revFlat;

    private LazyDfa(
        PikeProgram pike,
        byte[] classOf,
        ushort[] forward,
        bool[] endMatch,
        int[] initial,
        bool contextFree,
        int savePc,
        int matchPc,
        List<int>[] epsPred,
        List<ClassPred>[] classPred,
        SearchValues<byte>?[] skip,
        int[] anchored,
        int[][]? revRows,
        ushort[]? revFlatBytes,
        bool[]? revSave,
        int[]? revOrigin,
        SearchValues<byte>?[]? revSkip,
        bool revFlat)
    {
        _pike = pike;
        _insts = pike.Instructions;
        _classOf = classOf;
        _forward = forward;
        _endMatch = endMatch;
        _initial = initial;
        _contextFree = contextFree;
        _savePc = savePc;
        _matchPc = matchPc;
        _epsPred = epsPred;
        _classPred = classPred;
        _skip = skip;
        _anchored = anchored;
        _revRows = revRows;
        _revFlatBytes = revFlatBytes;
        _revSave = revSave;
        _revOrigin = revOrigin;
        _revSkip = revSkip;
        _revFlat = revFlat;
    }

    /// <summary>No <c>^ $ \b \B \A \z</c>. Newline is an ordinary byte the pattern's classes do not match.</summary>
    internal bool ContextFree => _contextFree;

    public static bool TryCreate(PikeProgram pike, out LazyDfa dfa)
    {
        dfa = null!;
        var insts = pike.Instructions;
        if (insts.Length == 0 || insts.Length > 160)
        {
            return false;
        }

        var save = -1;
        var match = -1;
        var anchors = false;
        var masks = new List<Mask4>(8);
        for (var pc = 0; pc < insts.Length; pc++)
        {
            var op = insts[pc].Op;
            if (op == PikeProgram.Op.Save)
            {
                save = pc;
            }
            else if (op == PikeProgram.Op.Match)
            {
                match = pc;
            }
            else if (op == PikeProgram.Op.Eow)
            {
                // \Z is true only before the final newline. A byte class cannot see that.
                return false;
            }
            else if (op is PikeProgram.Op.Bol or PikeProgram.Op.Eol or PikeProgram.Op.Bos or PikeProgram.Op.Eos or PikeProgram.Op.Word or PikeProgram.Op.NotWord)
            {
                anchors = true;
            }
            else if (op == PikeProgram.Op.Class)
            {
                var mask = new Mask4(insts[pc].M0, insts[pc].M1, insts[pc].M2, insts[pc].M3);
                if (!masks.Contains(mask))
                {
                    masks.Add(mask);
                }
            }
        }

        if (save < 0 || match < 0)
        {
            return false;
        }

        if (!TryAlphabet(insts, masks, out var classOf, out var classCount, out var reps))
        {
            return false;
        }

        var builder = new Builder(pike, insts, classOf, classCount, reps, !anchors);
        if (!builder.Explore())
        {
            return false;
        }

        var rows = builder.Rows;
        var skip = BuildSkips(rows, classOf);
        int[][]? revRows = null;
        bool[]? revSave = null;
        int[]? revOrigin = null;
        SearchValues<byte>?[]? revSkip = null;
        var revFlat = !anchors;
        if (RevBuilder.TryBuild(insts, classOf, classCount, reps, save, match, builder.EpsPred, builder.ClassPred, !anchors, out var built))
        {
            revRows = built.Rows;
            revSave = built.Save;
            revOrigin = built.Origin;
            revSkip = built.Skip;
            revFlat = built.Flat;
        }

        dfa = new LazyDfa(
            pike,
            classOf,
            Expand(rows, classOf),
            builder.EndMatch,
            builder.Initial,
            !anchors,
            save,
            match,
            builder.EpsPred,
            builder.ClassPred,
            skip,
            builder.Anchored,
            revFlat ? null : revRows,
            revFlat && revRows != null ? Expand(revRows, classOf) : null,
            revSave,
            revOrigin,
            revSkip,
            revFlat);
        return true;
    }

    public void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var from = 0;
        while (from <= text.Length)
        {
            if (!NextMatch(text, from, out var start, out var end))
            {
                return;
            }

            var length = end - start;
            if (length >= 0 && start >= from && (allowNewline || !ContainsNewline(text, start, length)))
            {
                hits.Add(new ByteMatch(start, length));
                if (stopAtFirst)
                {
                    return;
                }
            }

            var next = length <= 0 ? start + 1 : end;
            from = next <= from ? from + 1 : next;
        }
    }

    private bool NextMatch(ReadOnlySpan<byte> text, int from, out int start, out int end)
    {
        start = 0;
        end = 0;
        if ((uint)from > (uint)text.Length)
        {
            return false;
        }

        var state = _initial[Context(text, from)];
        var lastEnd = -1;
        var pos = from;
        while (true)
        {
            if (_skip[state] is { } progress && pos < text.Length)
            {
                var rel = text[pos..].IndexOfAny(progress);
                if (rel < 0)
                {
                    pos = text.Length;
                }
                else if (rel > 0)
                {
                    pos += rel;
                }
            }

            if (pos >= text.Length)
            {
                if (_endMatch[state])
                {
                    lastEnd = pos;
                }

                break;
            }

            var packed = _forward[(state << 8) | text[pos]];
            if ((packed & 1) != 0)
            {
                lastEnd = pos;
            }

            var next = packed >>> 1;
            if (next == 0)
            {
                break;
            }

            state = next;
            pos++;
        }

        if (lastEnd < 0)
        {
            return false;
        }

        end = lastEnd;
        start = MatchStart(text, end);
        if (start < from || start > end)
        {
            if (!_pike.TryFind(text, from, out start, out var length))
            {
                return false;
            }

            end = start + length;
        }

        return end >= start;
    }

    /// <summary>
    /// Leftmost start of a match that ends at <paramref name="end"/>.
    /// The reverse byte table answers it when it was built; otherwise the NFA walk does.
    /// </summary>
    internal int MatchStart(ReadOnlySpan<byte> text, int end)
    {
        if ((uint)end > (uint)text.Length)
        {
            return ReverseStart(text, end);
        }

        if (_revFlat)
        {
            return _revFlatBytes == null ? ReverseStart(text, end) : ReverseFlat(text, end);
        }

        return _revRows == null ? ReverseStart(text, end) : ReverseContext(text, end);
    }

    /// <summary>
    /// Class rows expanded to one transition per byte. The hot loop is then a single indexed load.
    /// State ids stay inside <see cref="MaxStates"/>, so the packed forward word fits in 16 bits.
    /// </summary>
    private static ushort[] Expand(int[][] rows, byte[] classOf)
    {
        var dense = new ushort[rows.Length * 256];
        for (var state = 1; state < rows.Length; state++)
        {
            var row = rows[state];
            var dest = state << 8;
            for (var b = 0; b < 256; b++)
            {
                dense[dest + b] = (ushort)row[classOf[b]];
            }
        }

        return dense;
    }

    /// <summary>
    /// Leftmost-first end of a match that must start at <paramref name="start"/> and must
    /// not read at or past <paramref name="limit"/>. <paramref name="limit"/> is the end of
    /// the line for a pattern that cannot cross a newline, treated as the end of the text
    /// the way a line slice is.
    /// </summary>
    internal bool TryAnchored(ReadOnlySpan<byte> text, int start, int limit, out int end)
    {
        end = 0;
        if ((uint)start > (uint)limit || (uint)limit > (uint)text.Length)
        {
            return false;
        }

        var state = _anchored[Context(text, start)];
        var lastEnd = -1;
        var pos = start;
        while (pos < limit)
        {
            if (_skip[state] is { } progress)
            {
                var rel = text[pos..limit].IndexOfAny(progress);
                if (rel < 0)
                {
                    pos = limit;
                    break;
                }

                if (rel > 0)
                {
                    pos += rel;
                }
            }

            var packed = _forward[(state << 8) | text[pos]];
            if ((packed & 1) != 0)
            {
                lastEnd = pos;
            }

            var next = packed >>> 1;
            if (next == 0)
            {
                break;
            }

            state = next;
            pos++;
        }

        if (pos >= limit && state > 0 && _endMatch[state])
        {
            lastEnd = limit;
        }

        if (lastEnd < start)
        {
            return false;
        }

        end = lastEnd;
        return true;
    }

    private int ReverseFlat(ReadOnlySpan<byte> text, int end)
    {
        var state = _revOrigin![0];
        if (state == 0)
        {
            return -1;
        }

        var trans = _revFlatBytes!;
        var save = _revSave!;
        var skip = _revSkip!;
        var best = save[state] ? end : -1;
        var pos = end;
        while (pos > 0 && state != 0)
        {
            if (skip[state] is { } leaving)
            {
                var rel = text[..pos].LastIndexOfAny(leaving);
                if (rel < 0)
                {
                    if (save[state])
                    {
                        best = 0;
                    }

                    break;
                }

                if (rel < pos - 1)
                {
                    if (save[state])
                    {
                        best = rel + 1;
                    }

                    pos = rel + 1;
                    continue;
                }
            }

            var next = trans[(state << 8) | text[pos - 1]];
            if (next == 0)
            {
                break;
            }

            pos--;
            state = next;
            if (save[state])
            {
                best = pos;
            }
        }

        return best;
    }

    private int ReverseContext(ReadOnlySpan<byte> text, int end)
    {
        var state = _revOrigin![OriginKey(text, end)];
        if (state == 0)
        {
            return -1;
        }

        var rows = _revRows!;
        var save = _revSave!;
        var cls = _classOf;
        var best = save[state] ? end : -1;
        var pos = end;
        while (pos > 0 && state != 0)
        {
            var b = text[pos - 1];
            var next = rows[state][(cls[b] << 3) + Context(text, pos - 1)];
            if (next == 0)
            {
                break;
            }

            pos--;
            state = next;
            if (save[state])
            {
                best = pos;
            }
        }

        return best;
    }

    private int OriginKey(ReadOnlySpan<byte> text, int end)
    {
        var ctx = Context(text, end);
        int kind;
        if (end >= text.Length)
        {
            kind = 0;
        }
        else if (text[end] == (byte)'\n')
        {
            kind = 1;
        }
        else if (IsWord(text[end]))
        {
            kind = 2;
        }
        else
        {
            kind = 3;
        }

        return (kind << 3) | ctx;
    }

    private int Context(ReadOnlySpan<byte> text, int from)
    {
        if (_contextFree || from <= 0)
        {
            return _contextFree ? 0 : from == 0 ? CtxStart : 0;
        }

        var ctx = 0;
        if (text[from - 1] == (byte)'\n')
        {
            ctx |= CtxNl;
        }

        if (IsWord(text[from - 1]))
        {
            ctx |= CtxWord;
        }

        return ctx;
    }

    private int ReverseStart(ReadOnlySpan<byte> text, int end)
    {
        var scratch = Scratch();
        var stamp = scratch.Stamp;
        var gen = scratch.Gen;
        var cur = scratch.Cur;
        var next = scratch.Next;
        var stack = scratch.Stack;
        cur.Clear();
        next.Clear();
        stack.Clear();
        RevEps(_matchPc, end, text, stamp, ref gen, cur, stack);
        var best = ContainsSave(cur) ? end : -1;
        var pos = end;
        while (pos > 0 && cur.Count > 0)
        {
            next.Clear();
            var seenNext = ++gen;
            foreach (var pc in cur)
            {
                foreach (var pred in _classPred[pc])
                {
                    if (!MaskHas(pred, text[pos - 1]) || stamp[pred.Pc] == seenNext)
                    {
                        continue;
                    }

                    stamp[pred.Pc] = seenNext;
                    next.Add(pred.Pc);
                }
            }

            if (next.Count == 0)
            {
                break;
            }

            pos--;
            cur.Clear();
            foreach (var seed in next)
            {
                RevEps(seed, pos, text, stamp, ref gen, cur, stack);
            }

            if (ContainsSave(cur))
            {
                best = pos;
            }
        }

        scratch.Gen = gen;
        return best;
    }

    [ThreadStatic]
    private static ReverseScratch? _scratch;

    private ReverseScratch Scratch()
    {
        var scratch = _scratch;
        if (scratch == null || scratch.Stamp.Length < _insts.Length)
        {
            var stamp = new int[Math.Max(_insts.Length, scratch?.Stamp.Length ?? 0)];
            scratch = new ReverseScratch(stamp);
            _scratch = scratch;
        }

        return scratch;
    }

    private sealed class ReverseScratch(int[] stamp)
    {
        public readonly int[] Stamp = stamp;
        public int Gen = 1;
        public readonly List<int> Cur = new(8);
        public readonly List<int> Next = new(8);
        public readonly List<int> Stack = new(8);
    }

    private void RevEps(int seed, int pos, ReadOnlySpan<byte> text, int[] stamp, ref int gen, List<int> into, List<int> stack)
    {
        var token = ++gen;
        if (gen == int.MaxValue)
        {
            Array.Clear(stamp);
            gen = 1;
            token = 1;
        }

        stack.Clear();
        stack.Add(seed);
        for (var i = 0; i < stack.Count; i++)
        {
            var pc = stack[i];
            if (stamp[pc] == token)
            {
                continue;
            }

            stamp[pc] = token;
            into.Add(pc);
            if (pc == _savePc)
            {
                continue;
            }

            foreach (var pred in _epsPred[pc])
            {
                if (AnchorHolds(pred, pos, text))
                {
                    stack.Add(pred);
                }
            }
        }
    }

    private bool ContainsSave(List<int> pcs)
    {
        foreach (var pc in pcs)
        {
            if (pc == _savePc)
            {
                return true;
            }
        }

        return false;
    }

    private bool AnchorHolds(int pc, int pos, ReadOnlySpan<byte> text)
    {
        switch (_insts[pc].Op)
        {
            case PikeProgram.Op.Bol:
                return pos == 0 || (pos > 0 && pos <= text.Length && text[pos - 1] == (byte)'\n');
            case PikeProgram.Op.Eol:
                return pos == text.Length || (pos < text.Length && text[pos] == (byte)'\n');
            case PikeProgram.Op.Bos:
                return pos == 0;
            case PikeProgram.Op.Eos:
                return pos == text.Length;
            case PikeProgram.Op.Eow:
                return pos == text.Length || (pos == text.Length - 1 && text[pos] == (byte)'\n');
            case PikeProgram.Op.Word:
                return IsBoundary(text, pos);
            case PikeProgram.Op.NotWord:
                return !IsBoundary(text, pos);
            default:
                return true;
        }
    }

    private static bool TryAlphabet(PikeProgram.Inst[] insts, List<Mask4> masks, out byte[] classOf, out int classCount, out byte[] reps)
    {
        classOf = new byte[256];
        if (masks.Count > 24)
        {
            classCount = 256;
            reps = new byte[256];
            for (var i = 0; i < 256; i++)
            {
                classOf[i] = (byte)i;
                reps[i] = (byte)i;
            }

            return true;
        }

        var map = new Dictionary<ulong, byte>(32);
        reps = new byte[64];
        classCount = 0;
        for (var b = 0; b < 256; b++)
        {
            ulong sig = 0;
            for (var i = 0; i < masks.Count; i++)
            {
                if (MaskHas(masks[i], (byte)b))
                {
                    sig |= 1UL << i;
                }
            }

            if (b == '\n')
            {
                sig |= 1UL << 62;
            }

            if (IsWord((byte)b))
            {
                sig |= 1UL << 61;
            }

            if (!map.TryGetValue(sig, out var id))
            {
                if (classCount == reps.Length)
                {
                    return false;
                }

                id = (byte)classCount;
                map[sig] = id;
                reps[classCount] = (byte)b;
                classCount++;
            }

            classOf[b] = id;
        }

        return classCount > 0;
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

    private static bool MaskHas(Mask4 mask, byte value) => ByteAutomaton.MaskHas(mask.M0, mask.M1, mask.M2, mask.M3, value);

    private static bool MaskHas(ClassPred pred, byte value) => ByteAutomaton.MaskHas(pred.M0, pred.M1, pred.M2, pred.M3, value);

    private readonly struct Mask4(ulong m0, ulong m1, ulong m2, ulong m3) : IEquatable<Mask4>
    {
        public readonly ulong M0 = m0;
        public readonly ulong M1 = m1;
        public readonly ulong M2 = m2;
        public readonly ulong M3 = m3;

        public bool Equals(Mask4 other) => M0 == other.M0 && M1 == other.M1 && M2 == other.M2 && M3 == other.M3;

        public override bool Equals(object? obj) => obj is Mask4 other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(M0, M1, M2, M3);
    }

    private readonly struct ClassPred(int pc, ulong m0, ulong m1, ulong m2, ulong m3)
    {
        public readonly int Pc = pc;
        public readonly ulong M0 = m0;
        public readonly ulong M1 = m1;
        public readonly ulong M2 = m2;
        public readonly ulong M3 = m3;
    }

    /// <summary>Builds the transition table once. State 0 is dead. Context indexes <see cref="Initial"/>.</summary>
    private sealed class Builder
    {
        private readonly PikeProgram.Inst[] _insts;
        private readonly byte[] _classOf;
        private readonly int _classCount;
        private readonly byte[] _reps;
        private readonly bool _contextFree;
        private readonly int _unanchored;
        private readonly int _anchoredPc;
        private readonly int[] _stamp;
        private readonly List<int>[] _epsPred;
        private readonly List<ClassPred>[] _classPred;
        private readonly List<State> _states = new(64);
        private readonly Dictionary<StateKey, int> _ids = new(64);
        private readonly List<int[]> _rows = new(64) { Array.Empty<int>() };
        private readonly List<bool> _endMatch = new(64) { false };
        private readonly List<int> _sinks = new(8);
        private readonly List<int> _next = new(8);
        private int _gen = 1;

        public Builder(PikeProgram pike, PikeProgram.Inst[] insts, byte[] classOf, int classCount, byte[] reps, bool contextFree)
        {
            _insts = insts;
            _classOf = classOf;
            _classCount = classCount;
            _reps = reps;
            _contextFree = contextFree;
            _unanchored = pike.UnanchoredStart;
            _anchoredPc = pike.AnchoredStart;
            _stamp = new int[insts.Length];
            _epsPred = new List<int>[insts.Length];
            _classPred = new List<ClassPred>[insts.Length];
            for (var i = 0; i < insts.Length; i++)
            {
                _epsPred[i] = new List<int>(2);
                _classPred[i] = new List<ClassPred>(2);
            }

            for (var pc = 0; pc < insts.Length; pc++)
            {
                ref var inst = ref insts[pc];
                switch (inst.Op)
                {
                    case PikeProgram.Op.Split:
                        _epsPred[inst.X].Add(pc);
                        _epsPred[inst.Y].Add(pc);
                        break;
                    case PikeProgram.Op.Jump:
                    case PikeProgram.Op.Save:
                    case PikeProgram.Op.Bol:
                    case PikeProgram.Op.Eol:
                    case PikeProgram.Op.Bos:
                    case PikeProgram.Op.Eos:
                    case PikeProgram.Op.Eow:
                    case PikeProgram.Op.Word:
                    case PikeProgram.Op.NotWord:
                        _epsPred[inst.X].Add(pc);
                        break;
                    case PikeProgram.Op.Class:
                        _classPred[inst.X].Add(new ClassPred(pc, inst.M0, inst.M1, inst.M2, inst.M3));
                        break;
                }
            }

        }

        public int[][] Rows => _rows.ToArray();

        public bool[] EndMatch => _endMatch.ToArray();

        public int[] Initial { get; private set; } = new int[8];

        public int[] Anchored { get; private set; } = new int[8];

        public List<int>[] EpsPred => _epsPred;

        public List<ClassPred>[] ClassPred => _classPred;

        public bool Explore()
        {
            Span<int> seed = stackalloc int[1];
            seed[0] = _unanchored;
            for (var ctx = 0; ctx < 8; ctx++)
            {
                if (_contextFree && ctx != 0)
                {
                    Initial[ctx] = Initial[0];
                    continue;
                }

                var id = Intern(seed, (byte)ctx);
                if (id <= 0)
                {
                    return false;
                }

                Initial[ctx] = id;
            }

            seed[0] = _anchoredPc;
            for (var ctx = 0; ctx < 8; ctx++)
            {
                if (_contextFree && ctx != 0)
                {
                    Anchored[ctx] = Anchored[0];
                    continue;
                }

                var id = Intern(seed, (byte)ctx);
                if (id <= 0)
                {
                    return false;
                }

                Anchored[ctx] = id;
            }

            var queue = new Queue<int>();
            var queued = new HashSet<int>();
            for (var ctx = 0; ctx < 8; ctx++)
            {
                var id = Initial[ctx];
                if (id > 0 && queued.Add(id))
                {
                    queue.Enqueue(id);
                }

                id = Anchored[ctx];
                if (id > 0 && queued.Add(id))
                {
                    queue.Enqueue(id);
                }
            }

            while (queue.Count > 0)
            {
                var state = queue.Dequeue();
                var row = _rows[state];
                for (var cls = 0; cls < _classCount; cls++)
                {
                    if (!TryStep(state, _reps[cls], atEnd: false, out var saw, out var next))
                    {
                        return false;
                    }

                    row[cls] = (next << 1) | (saw ? 1 : 0);
                    if (next > 0 && queued.Add(next))
                    {
                        queue.Enqueue(next);
                    }
                }

                if (!TryStep(state, 0, atEnd: true, out var endSaw, out _))
                {
                    return false;
                }

                _endMatch[state] = endSaw;
            }

            return true;
        }

        private bool TryStep(int state, byte value, bool atEnd, out bool saw, out int next)
        {
            saw = false;
            next = 0;
            var current = _states[state - 1];
            _sinks.Clear();
            var token = ++_gen;
            if (_gen == int.MaxValue)
            {
                Array.Clear(_stamp);
                _gen = 1;
                token = 1;
            }

            foreach (var pc in current.Pcs)
            {
                Close(pc, current.Ctx, value, atEnd, token, _sinks);
            }

            _next.Clear();
            foreach (var pc in _sinks)
            {
                ref var inst = ref _insts[pc];
                if (inst.Op == PikeProgram.Op.Match)
                {
                    saw = true;
                    break;
                }

                if (!atEnd && inst.Op == PikeProgram.Op.Class && ByteAutomaton.MaskHas(inst.M0, inst.M1, inst.M2, inst.M3, value))
                {
                    AddUnique(_next, inst.X);
                }
            }

            if (_next.Count == 0)
            {
                return true;
            }

            var ctx = _contextFree
                ? (byte)0
                : (byte)((value == (byte)'\n' ? CtxNl : 0) | (IsWord(value) ? CtxWord : 0));
            next = InternList(_next, ctx);
            return next > 0;
        }

        private void Close(int pc, byte ctx, byte value, bool atEnd, int token, List<int> sinks)
        {
            while (true)
            {
                if ((uint)pc >= (uint)_insts.Length || _stamp[pc] == token)
                {
                    return;
                }

                _stamp[pc] = token;
                ref var inst = ref _insts[pc];
                switch (inst.Op)
                {
                    case PikeProgram.Op.Split:
                        Close(inst.X, ctx, value, atEnd, token, sinks);
                        pc = inst.Y;
                        continue;
                    case PikeProgram.Op.Jump:
                    case PikeProgram.Op.Save:
                        pc = inst.X;
                        continue;
                    case PikeProgram.Op.Bol:
                        if ((ctx & CtxStart) != 0 || (ctx & CtxNl) != 0)
                        {
                            pc = inst.X;
                            continue;
                        }

                        return;
                    case PikeProgram.Op.Eol:
                        if (atEnd || value == (byte)'\n')
                        {
                            pc = inst.X;
                            continue;
                        }

                        return;
                    case PikeProgram.Op.Bos:
                        if ((ctx & CtxStart) != 0)
                        {
                            pc = inst.X;
                            continue;
                        }

                        return;
                    case PikeProgram.Op.Eos:
                    case PikeProgram.Op.Eow:
                        if (atEnd || (inst.Op == PikeProgram.Op.Eow && !atEnd && value == (byte)'\n'))
                        {
                            // Eow also matches the position before a final newline. The forward
                            // scan learns "final" only at atEnd; a newline here is accepted and
                            // the Pike fallback corrects a rare over-match.
                            pc = inst.X;
                            continue;
                        }

                        return;
                    case PikeProgram.Op.Word:
                        if (WordAt(ctx, value, atEnd))
                        {
                            pc = inst.X;
                            continue;
                        }

                        return;
                    case PikeProgram.Op.NotWord:
                        if (!WordAt(ctx, value, atEnd))
                        {
                            pc = inst.X;
                            continue;
                        }

                        return;
                    default:
                        sinks.Add(pc);
                        return;
                }
            }
        }

        private static bool WordAt(byte ctx, byte value, bool atEnd)
        {
            var left = (ctx & CtxWord) != 0;
            var right = !atEnd && IsWord(value);
            return left != right;
        }

        private int Intern(ReadOnlySpan<int> pcs, byte ctx) => InternCopy(pcs.ToArray(), ctx);

        private int InternList(List<int> pcs, byte ctx)
        {
            var copy = new int[pcs.Count];
            for (var i = 0; i < pcs.Count; i++)
            {
                copy[i] = pcs[i];
            }

            return InternCopy(copy, ctx);
        }

        private int InternCopy(int[] copy, byte ctx)
        {
            if (copy.Length > MaxIncoming || _states.Count >= MaxStates)
            {
                return 0;
            }
            var key = new StateKey(copy, ctx);
            if (_ids.TryGetValue(key, out var id))
            {
                return id;
            }

            id = _states.Count + 1;
            _states.Add(new State(copy, ctx));
            _ids[key] = id;
            _rows.Add(new int[_classCount]);
            _endMatch.Add(false);
            return id;
        }

        private static void AddUnique(List<int> list, int pc)
        {
            foreach (var have in list)
            {
                if (have == pc)
                {
                    return;
                }
            }

            list.Add(pc);
        }
    }

    private readonly struct State(int[] pcs, byte ctx)
    {
        public readonly int[] Pcs = pcs;
        public readonly byte Ctx = ctx;
    }

    private readonly struct StateKey(int[] pcs, byte ctx) : IEquatable<StateKey>
    {
        private readonly int[] _pcs = pcs;
        private readonly byte _ctx = ctx;

        public bool Equals(StateKey other)
        {
            if (_ctx != other._ctx || _pcs.Length != other._pcs.Length)
            {
                return false;
            }

            for (var i = 0; i < _pcs.Length; i++)
            {
                if (_pcs[i] != other._pcs[i])
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is StateKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_ctx);
            foreach (var pc in _pcs)
            {
                hash.Add(pc);
            }

            return hash.ToHashCode();
        }
    }

    private static SearchValues<byte>?[] BuildSkips(int[][] rows, byte[] classOf)
    {
        var skips = new SearchValues<byte>?[rows.Length];
        for (var state = 1; state < rows.Length; state++)
        {
            var row = rows[state];
            if (row.Length == 0)
            {
                continue;
            }

            var self = 0;
            var leaving = new List<byte>(8);
            for (var b = 0; b < 256; b++)
            {
                var packed = row[classOf[b]];
                if ((packed & 1) == 0 && (packed >>> 1) == state)
                {
                    self++;
                }
                else
                {
                    leaving.Add((byte)b);
                }
            }

            if (self >= 192 && leaving.Count > 0 && leaving.Count <= 64)
            {
                skips[state] = SearchValues.Create(leaving.ToArray());
            }
        }

        return skips;
    }

    /// <summary>
    /// Reverse byte table. A state is the NFA positions reachable at one match cursor.
    /// Stepping on the previous byte is one lookup. Patterns that blow the cap keep the NFA walk.
    /// </summary>
    private sealed class RevBuilder
    {
        private const int MaxStates = 4096;

        private readonly PikeProgram.Inst[] _insts;
        private readonly int _classCount;
        private readonly byte[] _reps;
        private readonly int _save;
        private readonly int _match;
        private readonly List<int>[] _epsPred;
        private readonly List<ClassPred>[] _classPred;
        private readonly bool _flat;
        private readonly int[] _stamp;
        private readonly List<int[]> _states = [];
        private readonly Dictionary<StateKey, int> _ids = new(64);
        private readonly List<int[]> _rows = [Array.Empty<int>()];
        private readonly List<bool> _saveAt = [false];
        private readonly List<int> _seeds = new(8);
        private readonly List<int> _stack = new(8);
        private readonly List<int> _into = new(8);
        private int _gen = 1;
        private bool _overflow;

        private RevBuilder(
            PikeProgram.Inst[] insts,
            int classCount,
            byte[] reps,
            int save,
            int match,
            List<int>[] epsPred,
            List<ClassPred>[] classPred,
            bool flat)
        {
            _insts = insts;
            _classCount = classCount;
            _reps = reps;
            _save = save;
            _match = match;
            _epsPred = epsPred;
            _classPred = classPred;
            _flat = flat;
            _stamp = new int[insts.Length];
        }

        internal readonly struct Table(int[][] rows, bool[] save, int[] origin, SearchValues<byte>?[] skip, bool flat)
        {
            public int[][] Rows { get; } = rows;
            public bool[] Save { get; } = save;
            public int[] Origin { get; } = origin;
            public SearchValues<byte>?[] Skip { get; } = skip;
            public bool Flat { get; } = flat;
        }

        public static bool TryBuild(
            PikeProgram.Inst[] insts,
            byte[] classOf,
            int classCount,
            byte[] reps,
            int save,
            int match,
            List<int>[] epsPred,
            List<ClassPred>[] classPred,
            bool flat,
            out Table table)
        {
            var rev = new RevBuilder(insts, classCount, reps, save, match, epsPred, classPred, flat);
            if (!rev.Explore(out var origin))
            {
                table = default;
                return false;
            }

            var rows = rev._rows.ToArray();
            var saveAt = rev._saveAt.ToArray();
            var skip = flat ? BuildReverseSkips(rows, classOf) : new SearchValues<byte>?[rows.Length];
            table = new Table(rows, saveAt, origin, skip, flat);
            return true;
        }

        private bool Explore(out int[] origin)
        {
            origin = new int[_flat ? 1 : 32];
            if (_flat)
            {
                origin[0] = CloseMatch(0, eol: false, eos: false, rightWord: false);
            }
            else
            {
                for (var kind = 0; kind < 4; kind++)
                {
                    var eos = kind == 0;
                    var eol = kind == 0 || kind == 1;
                    var rightWord = kind == 2;
                    for (var ctx = 0; ctx < 8; ctx++)
                    {
                        origin[(kind << 3) | ctx] = CloseMatch((byte)ctx, eol, eos, rightWord);
                    }
                }
            }

            if (_overflow)
            {
                return false;
            }

            var queue = new Queue<int>();
            var queued = new HashSet<int>();
            foreach (var id in origin)
            {
                if (id > 0 && queued.Add(id))
                {
                    queue.Enqueue(id);
                }
            }

            var ctxCount = _flat ? 1 : 8;
            while (queue.Count > 0)
            {
                var state = queue.Dequeue();
                var row = _rows[state];
                for (var cls = 0; cls < _classCount; cls++)
                {
                    var rep = _reps[cls];
                    var eol = rep == (byte)'\n';
                    var rightWord = IsWord(rep);
                    for (var dest = 0; dest < ctxCount; dest++)
                    {
                        var next = Step(state, rep, (byte)dest, eol, rightWord);
                        row[(cls * ctxCount) + dest] = next;
                        if (next > 0 && queued.Add(next))
                        {
                            queue.Enqueue(next);
                        }
                    }
                }

                if (_overflow)
                {
                    return false;
                }
            }

            return true;
        }

        private int CloseMatch(byte lookbehind, bool eol, bool eos, bool rightWord)
        {
            _seeds.Clear();
            _seeds.Add(_match);
            return Close(_seeds, lookbehind, eol, eos, rightWord);
        }

        private int Step(int state, byte rep, byte destCtx, bool eol, bool rightWord)
        {
            _seeds.Clear();
            foreach (var pc in _states[state - 1])
            {
                foreach (var pred in _classPred[pc])
                {
                    if (MaskHas(pred, rep))
                    {
                        AddUnique(_seeds, pred.Pc);
                    }
                }
            }

            if (_seeds.Count == 0)
            {
                return 0;
            }

            return Close(_seeds, destCtx, eol, eos: false, rightWord);
        }

        private int Close(List<int> seeds, byte lookbehind, bool eol, bool eos, bool rightWord)
        {
            var token = ++_gen;
            if (_gen == int.MaxValue)
            {
                Array.Clear(_stamp);
                _gen = 1;
                token = 1;
            }

            _into.Clear();
            _stack.Clear();
            for (var s = 0; s < seeds.Count; s++)
            {
                _stack.Add(seeds[s]);
            }

            for (var i = 0; i < _stack.Count; i++)
            {
                var pc = _stack[i];
                if ((uint)pc >= (uint)_stamp.Length || _stamp[pc] == token)
                {
                    continue;
                }

                _stamp[pc] = token;
                _into.Add(pc);
                if (pc == _save)
                {
                    continue;
                }

                foreach (var pred in _epsPred[pc])
                {
                    if (Holds(pred, lookbehind, eol, eos, rightWord))
                    {
                        _stack.Add(pred);
                    }
                }
            }

            if (_into.Count == 0)
            {
                return 0;
            }

            _into.Sort();
            var copy = new int[_into.Count];
            for (var i = 0; i < _into.Count; i++)
            {
                copy[i] = _into[i];
            }

            return Intern(copy);
        }

        private int Intern(int[] pcs)
        {
            if (pcs.Length > 32 || _states.Count >= MaxStates)
            {
                _overflow = true;
                return 0;
            }

            var key = new StateKey(pcs, 0);
            if (_ids.TryGetValue(key, out var id))
            {
                return id;
            }

            id = _states.Count + 1;
            _states.Add(pcs);
            _ids[key] = id;
            var width = _flat ? _classCount : _classCount * 8;
            _rows.Add(new int[width]);
            var saw = false;
            foreach (var pc in pcs)
            {
                if (pc == _save)
                {
                    saw = true;
                    break;
                }
            }

            _saveAt.Add(saw);
            return id;
        }

        private bool Holds(int pc, byte lookbehind, bool eol, bool eos, bool rightWord)
        {
            switch (_insts[pc].Op)
            {
                case PikeProgram.Op.Bol:
                    return (lookbehind & CtxStart) != 0 || (lookbehind & CtxNl) != 0;
                case PikeProgram.Op.Eol:
                    return eol;
                case PikeProgram.Op.Bos:
                    return (lookbehind & CtxStart) != 0;
                case PikeProgram.Op.Eos:
                case PikeProgram.Op.Eow:
                    return eos;
                case PikeProgram.Op.Word:
                    return ((lookbehind & CtxWord) != 0) != rightWord;
                case PikeProgram.Op.NotWord:
                    return ((lookbehind & CtxWord) != 0) == rightWord;
                default:
                    return true;
            }
        }

        private static void AddUnique(List<int> list, int pc)
        {
            foreach (var have in list)
            {
                if (have == pc)
                {
                    return;
                }
            }

            list.Add(pc);
        }

        private static SearchValues<byte>?[] BuildReverseSkips(int[][] rows, byte[] classOf)
        {
            var skips = new SearchValues<byte>?[rows.Length];
            for (var state = 1; state < rows.Length; state++)
            {
                var row = rows[state];
                if (row.Length == 0)
                {
                    continue;
                }

                var self = 0;
                var leaving = new List<byte>(4);
                for (var b = 0; b < 256; b++)
                {
                    if (row[classOf[b]] == state)
                    {
                        self++;
                    }
                    else
                    {
                        leaving.Add((byte)b);
                    }
                }

                if (self >= 192 && leaving.Count > 0 && leaving.Count <= 64)
                {
                    skips[state] = SearchValues.Create(leaving.ToArray());
                }
            }

            return skips;
        }
    }

    private const byte CtxStart = 1;
    private const byte CtxNl = 2;
    private const byte CtxWord = 4;
}
