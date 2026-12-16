using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// Leftmost match of two disjoint ASCII classes, each repeated at least once.
/// Every match has exactly one boundary byte (first class, then second class).
/// A vector compare finds those boundaries; the span grows left through the first
/// class and right through the second. The default binary uses SSE2. AVX2 and
/// AVX-512 run only when the CPU supports them.
/// </summary>
internal sealed class ClassBoundaryProgram : ByteProgram
{
    private readonly ulong _a0, _a1, _a2, _a3;
    private readonly ulong _b0, _b1, _b2, _b3;
    private readonly int _min1, _max1, _min2, _max2;
    private readonly bool _includesNewline;
    private readonly bool _simd;
    private readonly bool _run;
    private readonly int _ranges1, _ranges2;
    private readonly byte _lo10, _hi10, _lo11, _hi11, _lo12, _hi12;
    private readonly byte _lo20, _hi20, _lo21, _hi21, _lo22, _hi22;

    public ClassBoundaryProgram(
        ulong a0, ulong a1, ulong a2, ulong a3, bool newline1, int min1, int max1,
        ulong b0, ulong b1, ulong b2, ulong b3, bool newline2, int min2, int max2)
    {
        _a0 = a0;
        _a1 = a1;
        _a2 = a2;
        _a3 = a3;
        _b0 = b0;
        _b1 = b1;
        _b2 = b2;
        _b3 = b3;
        _min1 = min1;
        _max1 = max1;
        _min2 = min2;
        _max2 = max2;
        _includesNewline = newline1 || newline2;
        var left = ClassFinder.Create(a0, a1, a2, a3);
        var right = ClassFinder.Create(b0, b1, b2, b3);
        var leftRanges = left.TryRanges(out _ranges1, out _lo10, out _hi10, out _lo11, out _hi11, out _lo12, out _hi12);
        var rightRanges = right.TryRanges(out _ranges2, out _lo20, out _hi20, out _lo21, out _hi21, out _lo22, out _hi22);
        _simd = leftRanges && rightRanges;
        // Unlimited greedy runs that cannot contain a newline: the boundary's line
        // is the match's line, so -c and plain text rows do not need the span.
        _run = _simd && min1 == 1 && max1 < 0 && min2 == 1 && max2 < 0 && !_includesNewline;
    }

    public override bool AsciiOnly => true;

    public override void Collect(ReadOnlySpan<byte> text, bool allowNewline, bool stopAtFirst, List<ByteMatch> hits)
    {
        var sink = new SpanSink(this, hits, allowNewline, stopAtFirst, _includesNewline && !allowNewline);
        Scan(text, ref sink);
    }

    /// <summary>Distinct matching lines, in order. The caller already excluded <c>-w</c>.</summary>
    public int CountLines(ReadOnlySpan<byte> text, bool allowNewline, int limit)
    {
        if (limit <= 0 || text.Length < 2)
        {
            return 0;
        }

        if (_run && SingleOpenRange)
        {
            return CountSingle(text, limit);
        }

        if (_run)
        {
            var sink = new LineSink(limit);
            Scan(text, ref sink);
            return sink.Lines;
        }

        var hits = new List<ByteMatch>();
        Collect(text, allowNewline, stopAtFirst: false, hits);
        var lines = 0;
        var lineStart = 0;
        foreach (var hit in hits)
        {
            if (hit.Index < lineStart)
            {
                continue;
            }

            lines++;
            if (lines >= limit)
            {
                break;
            }

            var rel = text[hit.Index..].IndexOf((byte)'\n');
            lineStart = rel < 0 ? text.Length : hit.Index + rel + 1;
        }

        return lines;
    }

    /// <summary>
    /// One raw text row per matching line. False when this pattern is not an
    /// unlimited run, so the caller collects spans and walks them forward.
    /// </summary>
    public bool TryWriteRaw(ReadOnlySpan<byte> text, bool allowNewline, RawSink raw, int limit)
    {
        if (!_run)
        {
            return false;
        }

        if (limit <= 0 || text.Length < 2)
        {
            return true;
        }

        _ = allowNewline;
        if (SingleOpenRange)
        {
            WriteSingle(text, raw, limit);
            return true;
        }

        var sink = new RowSink(this, raw, limit);
        Scan(text, ref sink);
        return true;
    }

    private bool SingleOpenRange =>
        _ranges1 == 1 && _ranges2 == 1 && _lo10 > 0 && _hi10 < 255 && _lo20 > 0 && _hi20 < 255;

    private int CountSingle(ReadOnlySpan<byte> text, int limit)
    {
        var lines = 0;
        var lineStart = 0;
        var i = 0;
        if (text.Length >= 65 && Avx512BW.IsSupported)
        {
            i = CountSingle512(text, limit, ref lines, ref lineStart);
        }
        else if (text.Length >= 33 && Avx2.IsSupported)
        {
            i = CountSingle256(text, limit, ref lines, ref lineStart);
        }
        else if (text.Length >= 17 && Sse2.IsSupported)
        {
            i = CountSingle128(text, limit, ref lines, ref lineStart);
        }

        if (i < text.Length && lines < limit)
        {
            CountSingleScalar(text, i, limit, ref lines, ref lineStart);
        }

        return lines;
    }

    private void WriteSingle(ReadOnlySpan<byte> text, RawSink raw, int limit)
    {
        var lineStart = 0;
        var lineNo = 1;
        var i = 0;
        if (text.Length >= 65 && Avx512BW.IsSupported)
        {
            i = WriteSingle512(text, raw, limit, ref lineStart, ref lineNo);
        }
        else if (text.Length >= 33 && Avx2.IsSupported)
        {
            i = WriteSingle256(text, raw, limit, ref lineStart, ref lineNo);
        }
        else if (text.Length >= 17 && Sse2.IsSupported)
        {
            i = WriteSingle128(text, raw, limit, ref lineStart, ref lineNo);
        }

        if (i < text.Length && lineStart < text.Length && raw.Rows.Count < limit)
        {
            WriteSingleScalar(text, i, raw, limit, ref lineStart, ref lineNo);
        }
    }

    private unsafe int CountSingle512(ReadOnlySpan<byte> text, int limit, ref int lines, ref int lineStart)
    {
        if (!Avx512BW.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector512.Create((byte)0x80);
            var nl = Vector512.Create((byte)'\n');
            var lo1 = Vector512.Create((byte)((_lo10 - 1) ^ 0x80));
            var hi1 = Vector512.Create((byte)((_hi10 + 1) ^ 0x80));
            var lo2 = Vector512.Create((byte)((_lo20 - 1) ^ 0x80));
            var hi2 = Vector512.Create((byte)((_hi20 + 1) ^ 0x80));
            var last = text.Length - 65;
            while (i <= last)
            {
                if (i + 64 <= lineStart)
                {
                    i += 64;
                    continue;
                }

                var raw = Avx512F.LoadVector512(basePtr + i);
                var newlines = Avx512BW.CompareEqual(raw, nl).ExtractMostSignificantBits();
                var biased = Avx512F.Xor(raw, bias);
                var bits = Avx512F.And(Open512(biased, lo1, hi1), Open512(Avx512F.Xor(Avx512F.LoadVector512(basePtr + i + 1), bias), lo2, hi2)).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (!TakeLine(text, i, k, newlines, 64, limit, ref lines, ref lineStart))
                    {
                        return text.Length;
                    }
                }

                i += 64;
            }
        }

        return i;
    }

    private unsafe int CountSingle256(ReadOnlySpan<byte> text, int limit, ref int lines, ref int lineStart)
    {
        if (!Avx2.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector256.Create((byte)0x80);
            var nl = Vector256.Create((byte)'\n');
            var lo1 = Vector256.Create((byte)((_lo10 - 1) ^ 0x80));
            var hi1 = Vector256.Create((byte)((_hi10 + 1) ^ 0x80));
            var lo2 = Vector256.Create((byte)((_lo20 - 1) ^ 0x80));
            var hi2 = Vector256.Create((byte)((_hi20 + 1) ^ 0x80));
            var last = text.Length - 33;
            while (i <= last)
            {
                if (i + 32 <= lineStart)
                {
                    i += 32;
                    continue;
                }

                var raw = Avx.LoadVector256(basePtr + i);
                var newlines = (ulong)Avx2.CompareEqual(raw, nl).ExtractMostSignificantBits();
                var bits = Avx2.And(
                    Open256(Avx2.Xor(raw, bias), lo1, hi1),
                    Open256(Avx2.Xor(Avx.LoadVector256(basePtr + i + 1), bias), lo2, hi2)).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (!TakeLine(text, i, k, newlines, 32, limit, ref lines, ref lineStart))
                    {
                        return text.Length;
                    }
                }

                i += 32;
            }
        }

        return i;
    }

    private unsafe int CountSingle128(ReadOnlySpan<byte> text, int limit, ref int lines, ref int lineStart)
    {
        if (!Sse2.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector128.Create((byte)0x80);
            var nl = Vector128.Create((byte)'\n');
            var lo1 = Vector128.Create((byte)((_lo10 - 1) ^ 0x80));
            var hi1 = Vector128.Create((byte)((_hi10 + 1) ^ 0x80));
            var lo2 = Vector128.Create((byte)((_lo20 - 1) ^ 0x80));
            var hi2 = Vector128.Create((byte)((_hi20 + 1) ^ 0x80));
            var last = text.Length - 17;
            while (i <= last)
            {
                if (i + 16 <= lineStart)
                {
                    i += 16;
                    continue;
                }

                var raw = Sse2.LoadVector128(basePtr + i);
                var newlines = (ulong)Sse2.CompareEqual(raw, nl).ExtractMostSignificantBits();
                var bits = (uint)Sse2.And(
                    Open128(Sse2.Xor(raw, bias), lo1, hi1),
                    Open128(Sse2.Xor(Sse2.LoadVector128(basePtr + i + 1), bias), lo2, hi2)).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (!TakeLine(text, i, k, newlines, 16, limit, ref lines, ref lineStart))
                    {
                        return text.Length;
                    }
                }

                i += 16;
            }
        }

        return i;
    }

    private void CountSingleScalar(ReadOnlySpan<byte> text, int i, int limit, ref int lines, ref int lineStart)
    {
        var last = text.Length - 1;
        while (i < last && lines < limit)
        {
            if (i < lineStart)
            {
                i = lineStart;
                if (i >= last)
                {
                    return;
                }
            }

            if (!InRange(text[i], _lo10, _hi10) || !InRange(text[i + 1], _lo20, _hi20))
            {
                i++;
                continue;
            }

            lines++;
            if (lines >= limit)
            {
                lineStart = text.Length;
                return;
            }

            var rel = text[i..].IndexOf((byte)'\n');
            lineStart = rel < 0 ? text.Length : i + rel + 1;
            i = lineStart;
        }
    }

    private unsafe int WriteSingle512(ReadOnlySpan<byte> text, RawSink raw, int limit, ref int lineStart, ref int lineNo)
    {
        if (!Avx512BW.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector512.Create((byte)0x80);
            var last = text.Length - 65;
            while (i <= last)
            {
                if (i + 64 <= lineStart)
                {
                    i += 64;
                    continue;
                }

                var left = ClassFinder.Range512(Avx512F.Xor(Avx512F.LoadVector512(basePtr + i), bias), _lo10, _hi10);
                var right = ClassFinder.Range512(Avx512F.Xor(Avx512F.LoadVector512(basePtr + i + 1), bias), _lo20, _hi20);
                var bits = Avx512F.And(left, right).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (k < lineStart)
                    {
                        continue;
                    }

                    if (!EmitRow(text, k, raw, limit, ref lineStart, ref lineNo))
                    {
                        return text.Length;
                    }
                }

                i += 64;
            }
        }

        return i;
    }

    private unsafe int WriteSingle256(ReadOnlySpan<byte> text, RawSink raw, int limit, ref int lineStart, ref int lineNo)
    {
        if (!Avx2.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector256.Create((byte)0x80);
            var last = text.Length - 33;
            while (i <= last)
            {
                if (i + 32 <= lineStart)
                {
                    i += 32;
                    continue;
                }

                var left = ClassFinder.Range256(Avx2.Xor(Avx.LoadVector256(basePtr + i), bias), _lo10, _hi10);
                var right = ClassFinder.Range256(Avx2.Xor(Avx.LoadVector256(basePtr + i + 1), bias), _lo20, _hi20);
                var bits = Avx2.And(left, right).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (k < lineStart)
                    {
                        continue;
                    }

                    if (!EmitRow(text, k, raw, limit, ref lineStart, ref lineNo))
                    {
                        return text.Length;
                    }
                }

                i += 32;
            }
        }

        return i;
    }

    private unsafe int WriteSingle128(ReadOnlySpan<byte> text, RawSink raw, int limit, ref int lineStart, ref int lineNo)
    {
        if (!Sse2.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector128.Create((byte)0x80);
            var last = text.Length - 17;
            while (i <= last)
            {
                if (i + 16 <= lineStart)
                {
                    i += 16;
                    continue;
                }

                var left = ClassFinder.Range128(Sse2.Xor(Sse2.LoadVector128(basePtr + i), bias), _lo10, _hi10);
                var right = ClassFinder.Range128(Sse2.Xor(Sse2.LoadVector128(basePtr + i + 1), bias), _lo20, _hi20);
                var bits = Sse2.And(left, right).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (k < lineStart)
                    {
                        continue;
                    }

                    if (!EmitRow(text, k, raw, limit, ref lineStart, ref lineNo))
                    {
                        return text.Length;
                    }
                }

                i += 16;
            }
        }

        return i;
    }

    private void WriteSingleScalar(ReadOnlySpan<byte> text, int i, RawSink raw, int limit, ref int lineStart, ref int lineNo)
    {
        var last = text.Length - 1;
        while (i < last && lineStart < text.Length && raw.Rows.Count < limit)
        {
            if (i < lineStart)
            {
                i = lineStart;
                if (i >= last)
                {
                    return;
                }
            }

            if (!InRange(text[i], _lo10, _hi10) || !InRange(text[i + 1], _lo20, _hi20))
            {
                i++;
                continue;
            }

            if (!EmitRow(text, i, raw, limit, ref lineStart, ref lineNo))
            {
                return;
            }

            i = lineStart;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool InRange(byte value, byte lo, byte hi) => (uint)(value - lo) <= (uint)(hi - lo);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TakeLine(ReadOnlySpan<byte> text, int origin, int boundary, ulong newlines, int width, int limit, ref int lines, ref int lineStart)
    {
        if (boundary < lineStart)
        {
            return true;
        }

        lines++;
        if (lines >= limit)
        {
            lineStart = text.Length;
            return false;
        }

        var rest = newlines >> (boundary - origin);
        if (rest != 0)
        {
            lineStart = boundary + BitOperations.TrailingZeroCount(rest) + 1;
            return true;
        }

        var from = origin + width;
        if (from >= text.Length)
        {
            lineStart = text.Length;
            return true;
        }

        var rel = text[from..].IndexOf((byte)'\n');
        lineStart = rel < 0 ? text.Length : from + rel + 1;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Open512(Vector512<byte> biased, Vector512<byte> lo, Vector512<byte> hi) =>
        Avx512F.And(
            Avx512BW.CompareGreaterThan(biased.AsSByte(), lo.AsSByte()).AsByte(),
            Avx512BW.CompareGreaterThan(hi.AsSByte(), biased.AsSByte()).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Open256(Vector256<byte> biased, Vector256<byte> lo, Vector256<byte> hi) =>
        Avx2.And(
            Avx2.CompareGreaterThan(biased.AsSByte(), lo.AsSByte()).AsByte(),
            Avx2.CompareGreaterThan(hi.AsSByte(), biased.AsSByte()).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Open128(Vector128<byte> biased, Vector128<byte> lo, Vector128<byte> hi) =>
        Sse2.And(
            Sse2.CompareGreaterThan(biased.AsSByte(), lo.AsSByte()).AsByte(),
            Sse2.CompareGreaterThan(hi.AsSByte(), biased.AsSByte()).AsByte());

    private bool EmitRow(ReadOnlySpan<byte> text, int boundary, RawSink raw, int limit, ref int lineStart, ref int lineNo)
    {
        var start = boundary;
        while (start > 0 && InRange(text[start - 1], _lo10, _hi10))
        {
            start--;
        }

        if (start < lineStart)
        {
            return true;
        }

        while (true)
        {
            var gap = text[lineStart..start].IndexOf((byte)'\n');
            if (gap < 0)
            {
                break;
            }

            lineStart += gap + 1;
            lineNo++;
        }

        if (raw.Rows.Count >= limit)
        {
            lineStart = text.Length;
            return false;
        }

        var rel = text[lineStart..].IndexOf((byte)'\n');
        var end = rel < 0 ? text.Length : lineStart + rel;
        var textEnd = end;
        if (textEnd > lineStart && text[textEnd - 1] == (byte)'\r')
        {
            textEnd--;
        }

        raw.Add(text[lineStart..textEnd], lineNo, start - lineStart + 1, lineStart);
        if (rel < 0)
        {
            lineStart = text.Length;
            return false;
        }

        lineStart = end + 1;
        lineNo++;
        return true;
    }

    private void Scan<T>(ReadOnlySpan<byte> text, ref T sink) where T : ISink
    {
        if (text.Length < 2)
        {
            return;
        }

        var i = 0;
        if (_simd && text.Length >= 65 && Avx512BW.IsSupported)
        {
            i = Sweep512(text, ref sink);
        }
        else if (_simd && text.Length >= 33 && Avx2.IsSupported)
        {
            i = Sweep256(text, ref sink);
        }
        else if (_simd && text.Length >= 17 && Sse2.IsSupported)
        {
            i = Sweep128(text, ref sink);
        }

        if (i < text.Length)
        {
            SweepScalar(text, i, ref sink);
        }
    }

    private unsafe int Sweep512<T>(ReadOnlySpan<byte> text, ref T sink) where T : ISink
    {
        if (!Avx512BW.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector512.Create((byte)0x80);
            var last = text.Length - 65;
            while (i <= last)
            {
                if (i + 64 <= sink.SkipTo)
                {
                    i += 64;
                    continue;
                }

                var left = Mask512(Avx512F.Xor(Avx512F.LoadVector512(basePtr + i), bias), first: true);
                var right = Mask512(Avx512F.Xor(Avx512F.LoadVector512(basePtr + i + 1), bias), first: false);
                var bits = Avx512F.And(left, right).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (!sink.On(text, k))
                    {
                        return text.Length;
                    }
                }

                i += 64;
            }
        }

        return i;
    }

    private unsafe int Sweep256<T>(ReadOnlySpan<byte> text, ref T sink) where T : ISink
    {
        if (!Avx2.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector256.Create((byte)0x80);
            var last = text.Length - 33;
            while (i <= last)
            {
                if (i + 32 <= sink.SkipTo)
                {
                    i += 32;
                    continue;
                }

                var left = Mask256(Avx2.Xor(Avx.LoadVector256(basePtr + i), bias), first: true);
                var right = Mask256(Avx2.Xor(Avx.LoadVector256(basePtr + i + 1), bias), first: false);
                var bits = Avx2.And(left, right).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (!sink.On(text, k))
                    {
                        return text.Length;
                    }
                }

                i += 32;
            }
        }

        return i;
    }

    private unsafe int Sweep128<T>(ReadOnlySpan<byte> text, ref T sink) where T : ISink
    {
        if (!Sse2.IsSupported)
        {
            return 0;
        }

        ref var origin = ref MemoryMarshal.GetReference(text);
        var i = 0;
        fixed (byte* basePtr = &origin)
        {
            var bias = Vector128.Create((byte)0x80);
            var last = text.Length - 17;
            while (i <= last)
            {
                if (i + 16 <= sink.SkipTo)
                {
                    i += 16;
                    continue;
                }

                var left = Mask128(Sse2.Xor(Sse2.LoadVector128(basePtr + i), bias), first: true);
                var right = Mask128(Sse2.Xor(Sse2.LoadVector128(basePtr + i + 1), bias), first: false);
                var bits = Sse2.And(left, right).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var k = i + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (!sink.On(text, k))
                    {
                        return text.Length;
                    }
                }

                i += 16;
            }
        }

        return i;
    }

    private void SweepScalar<T>(ReadOnlySpan<byte> text, int i, ref T sink) where T : ISink
    {
        var last = text.Length - 1;
        while (i < last)
        {
            var skip = sink.SkipTo;
            if (i < skip)
            {
                i = skip;
                if (i >= last)
                {
                    return;
                }
            }

            if (!In1(text[i]) || !In2(text[i + 1]))
            {
                i++;
                continue;
            }

            if (!sink.On(text, i))
            {
                return;
            }

            var next = sink.SkipTo;
            i = next > i ? next : i + 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector512<byte> Mask512(Vector512<byte> biased, bool first)
    {
        var ranges = first ? _ranges1 : _ranges2;
        var lo0 = first ? _lo10 : _lo20;
        var hi0 = first ? _hi10 : _hi20;
        var mask = ClassFinder.Range512(biased, lo0, hi0);
        if (ranges > 1)
        {
            mask = Avx512F.Or(mask, ClassFinder.Range512(biased, first ? _lo11 : _lo21, first ? _hi11 : _hi21));
        }

        if (ranges > 2)
        {
            mask = Avx512F.Or(mask, ClassFinder.Range512(biased, first ? _lo12 : _lo22, first ? _hi12 : _hi22));
        }

        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector256<byte> Mask256(Vector256<byte> biased, bool first)
    {
        var ranges = first ? _ranges1 : _ranges2;
        var lo0 = first ? _lo10 : _lo20;
        var hi0 = first ? _hi10 : _hi20;
        var mask = ClassFinder.Range256(biased, lo0, hi0);
        if (ranges > 1)
        {
            mask = Avx2.Or(mask, ClassFinder.Range256(biased, first ? _lo11 : _lo21, first ? _hi11 : _hi21));
        }

        if (ranges > 2)
        {
            mask = Avx2.Or(mask, ClassFinder.Range256(biased, first ? _lo12 : _lo22, first ? _hi12 : _hi22));
        }

        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<byte> Mask128(Vector128<byte> biased, bool first)
    {
        var ranges = first ? _ranges1 : _ranges2;
        var lo0 = first ? _lo10 : _lo20;
        var hi0 = first ? _hi10 : _hi20;
        var mask = ClassFinder.Range128(biased, lo0, hi0);
        if (ranges > 1)
        {
            mask = Sse2.Or(mask, ClassFinder.Range128(biased, first ? _lo11 : _lo21, first ? _hi11 : _hi21));
        }

        if (ranges > 2)
        {
            mask = Sse2.Or(mask, ClassFinder.Range128(biased, first ? _lo12 : _lo22, first ? _hi12 : _hi22));
        }

        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool In1(byte value)
    {
        if (_ranges1 == 0)
        {
            return ByteAutomaton.MaskHas(_a0, _a1, _a2, _a3, value);
        }

        if ((uint)(value - _lo10) <= (uint)(_hi10 - _lo10))
        {
            return true;
        }

        if (_ranges1 > 1 && (uint)(value - _lo11) <= (uint)(_hi11 - _lo11))
        {
            return true;
        }

        return _ranges1 > 2 && (uint)(value - _lo12) <= (uint)(_hi12 - _lo12);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool In2(byte value)
    {
        if (_ranges2 == 0)
        {
            return ByteAutomaton.MaskHas(_b0, _b1, _b2, _b3, value);
        }

        if ((uint)(value - _lo20) <= (uint)(_hi20 - _lo20))
        {
            return true;
        }

        if (_ranges2 > 1 && (uint)(value - _lo21) <= (uint)(_hi21 - _lo21))
        {
            return true;
        }

        return _ranges2 > 2 && (uint)(value - _lo22) <= (uint)(_hi22 - _lo22);
    }

    /// <summary>
    /// <paramref name="k"/> is the last byte of the first class. The match starts
    /// at most <c>max</c> bytes before it and ends after the greedy second run.
    /// </summary>
    private bool TrySpan(ReadOnlySpan<byte> text, int k, int resume, out int start, out int end)
    {
        start = k;
        end = 0;
        var got1 = 1;
        var cap1 = _max1 < 0 ? int.MaxValue : _max1;
        while (got1 < cap1 && start > 0 && In1(text[start - 1]))
        {
            start--;
            got1++;
        }

        if (got1 < _min1 || start < resume)
        {
            return false;
        }

        end = k + 2;
        var got2 = 1;
        var cap2 = _max2 < 0 ? int.MaxValue : _max2;
        while (got2 < cap2 && end < text.Length && In2(text[end]))
        {
            end++;
            got2++;
        }

        return got2 >= _min2;
    }

    private interface ISink
    {
        int SkipTo { get; }

        bool On(ReadOnlySpan<byte> text, int boundary);
    }

    private struct SpanSink : ISink
    {
        private readonly ClassBoundaryProgram _program;
        private readonly List<ByteMatch> _hits;
        private readonly bool _dropNewline;
        private readonly bool _stopAtFirst;
        private int _resume;

        public SpanSink(ClassBoundaryProgram program, List<ByteMatch> hits, bool allowNewline, bool stopAtFirst, bool dropNewline)
        {
            _program = program;
            _hits = hits;
            _dropNewline = dropNewline;
            _stopAtFirst = stopAtFirst;
            _ = allowNewline;
        }

        public int SkipTo => _resume;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool On(ReadOnlySpan<byte> text, int boundary)
        {
            if (boundary < _resume)
            {
                return true;
            }

            if (!_program.TrySpan(text, boundary, _resume, out var start, out var end))
            {
                return true;
            }

            if (_dropNewline && text[start..end].IndexOf((byte)'\n') >= 0)
            {
                _resume = end;
                return true;
            }

            _hits.Add(new ByteMatch(start, end - start));
            _resume = end;
            return !_stopAtFirst;
        }
    }

    /// <summary>
    /// Unlimited runs only. The boundary sits on the same line as the match start,
    /// because neither class contains a newline.
    /// </summary>
    private struct LineSink : ISink
    {
        private readonly int _limit;
        private int _lineStart;

        public LineSink(int limit) => _limit = limit;

        public int Lines { get; private set; }

        public int SkipTo => _lineStart;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool On(ReadOnlySpan<byte> text, int boundary)
        {
            if (boundary < _lineStart)
            {
                return true;
            }

            Lines++;
            if (Lines >= _limit)
            {
                _lineStart = text.Length;
                return false;
            }

            var rel = text[boundary..].IndexOf((byte)'\n');
            _lineStart = rel < 0 ? text.Length : boundary + rel + 1;
            return true;
        }
    }

    private struct RowSink : ISink
    {
        private readonly ClassBoundaryProgram _program;
        private readonly RawSink _raw;
        private readonly int _limit;
        private int _lineStart;
        private int _lineNo;

        public RowSink(ClassBoundaryProgram program, RawSink raw, int limit)
        {
            _program = program;
            _raw = raw;
            _limit = limit;
            _lineNo = 1;
        }

        public int SkipTo => _lineStart;

        public bool On(ReadOnlySpan<byte> text, int boundary)
        {
            if (boundary < _lineStart)
            {
                return true;
            }

            var start = boundary;
            while (start > 0 && _program.In1(text[start - 1]))
            {
                start--;
            }

            if (start < _lineStart)
            {
                return true;
            }

            while (true)
            {
                var gap = text[_lineStart..start].IndexOf((byte)'\n');
                if (gap < 0)
                {
                    break;
                }

                _lineStart += gap + 1;
                _lineNo++;
            }

            if (_raw.Rows.Count >= _limit)
            {
                _lineStart = text.Length;
                return false;
            }

            var rel = text[_lineStart..].IndexOf((byte)'\n');
            var end = rel < 0 ? text.Length : _lineStart + rel;
            var textEnd = end;
            if (textEnd > _lineStart && text[textEnd - 1] == (byte)'\r')
            {
                textEnd--;
            }

            _raw.Add(text[_lineStart..textEnd], _lineNo, start - _lineStart + 1, _lineStart);
            if (rel < 0)
            {
                _lineStart = text.Length;
                return false;
            }

            _lineStart = end + 1;
            _lineNo++;
            return true;
        }
    }
}
