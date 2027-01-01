using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Ngrep.Text;

/// <summary>
/// Width chosen for the byte prefilter on this process.
/// AVX-512 is used only when <see cref="Avx512BW.IsSupported"/> is true, so a
/// machine without it stays on AVX2, SSE / Vector128, or scalar.
/// </summary>
internal enum SimdIsa
{
    Scalar,
    Vector128,
    Avx2,
    Avx512,
}

/// <summary>
/// Multi-literal byte search. One needle compares its two rarest bytes at their offsets, four vectors at a
/// time. More needles use a Teddy nibble fingerprint of their first one to three bytes, with the needles in
/// eight buckets. Either way SIMD nominates positions and an exact compare accepts them. Case folding costs
/// one OR for a single needle and nothing for several, where both cases are in the tables.
/// </summary>
internal sealed class SimdLiteralScanner
{
    private const int Buckets = 8;
    private const int NotRun = -2;

    private readonly byte[][] _needles;
    private readonly bool _ignoreCase;
    private readonly bool _empty;
    private readonly int _minLength;
    private readonly bool[] _starts = new bool[256];

    private readonly byte[]? _one;
    private readonly int _rareAt;
    private readonly int _nextAt;

    private readonly int _fingerprint;
    private readonly Vector128<byte>[] _low = [];
    private readonly Vector128<byte>[] _high = [];
    private readonly byte[][][] _buckets = [];

    private SimdLiteralScanner(byte[][] needles, bool ignoreCase)
    {
        _ignoreCase = ignoreCase;
        _needles = needles;
        _empty = Array.Exists(needles, static needle => needle.Length == 0);
        if (_empty || needles.Length == 0)
        {
            return;
        }

        _minLength = needles.Min(static needle => needle.Length);
        foreach (var needle in needles)
        {
            _starts[needle[0]] = true;
            if (ignoreCase && char.IsAsciiLetter((char)needle[0]))
            {
                _starts[needle[0] ^ 0x20] = true;
            }
        }

        if (needles.Length == 1)
        {
            _one = needles[0];
            _rareAt = PickRare(_one, except: -1);
            _nextAt = _one.Length == 1 ? _rareAt : PickRare(_one, except: _rareAt);
            return;
        }

        _fingerprint = Math.Min(3, _minLength);
        _low = new Vector128<byte>[_fingerprint];
        _high = new Vector128<byte>[_fingerprint];
        _buckets = BuildBuckets();
    }

    public static SimdIsa Active =>
        Avx512BW.IsSupported ? SimdIsa.Avx512 :
        Avx2.IsSupported ? SimdIsa.Avx2 :
        Sse2.IsSupported || Vector128.IsHardwareAccelerated ? SimdIsa.Vector128 :
        SimdIsa.Scalar;

    public static bool Supports(SimdIsa isa) => isa switch
    {
        SimdIsa.Scalar => true,
        SimdIsa.Vector128 => Sse2.IsSupported || Vector128.IsHardwareAccelerated,
        SimdIsa.Avx2 => Avx2.IsSupported,
        SimdIsa.Avx512 => Avx512BW.IsSupported,
        _ => false,
    };

    public static SimdLiteralScanner Create(IReadOnlyList<byte[]> needles, bool ignoreCase)
    {
        var copy = new byte[needles.Count][];
        for (var i = 0; i < needles.Count; i++)
        {
            copy[i] = needles[i] ?? throw new ArgumentNullException(nameof(needles));
        }

        return new SimdLiteralScanner(copy, ignoreCase);
    }

    // Only exact, non-empty, line-local needles may skip the rest of a matching line.
    public bool IsAscii => Array.TrueForAll(_needles, static needle => System.Text.Ascii.IsValid(needle));

    public bool IsLineLocal => !_empty && _needles.Length != 0
        && Array.TrueForAll(_needles, static needle => needle.AsSpan().IndexOfAny((byte)'\n', (byte)'\r') < 0);

    public bool ContainsAny(ReadOnlySpan<byte> haystack) => IndexOfAny(haystack) >= 0;

    public int IndexOfAny(ReadOnlySpan<byte> haystack) =>
        !_ignoreCase && _one is [var single] ? haystack.IndexOf(single) : IndexOfAny(haystack, Active);

    public int IndexOfAny(ReadOnlySpan<byte> haystack, SimdIsa isa)
    {
        if (_empty)
        {
            return 0;
        }

        if (_needles.Length == 0 || haystack.Length < _minLength)
        {
            return -1;
        }

        // A haystack shorter than one vector goes to the next narrower one.
        var found = NotRun;
        if (isa == SimdIsa.Avx512 && Avx512BW.IsSupported)
        {
            found = Scan<Wide512, Vector512<byte>>(haystack);
        }

        if (found == NotRun && isa >= SimdIsa.Avx2 && Avx2.IsSupported)
        {
            found = Scan<Wide256, Vector256<byte>>(haystack);
        }

        if (found == NotRun && isa >= SimdIsa.Vector128 && Vector128.IsHardwareAccelerated)
        {
            found = Scan<Wide128, Vector128<byte>>(haystack);
        }

        return found == NotRun ? IndexOfAnyScalar(haystack) : found;
    }

    private int Scan<TWide, TVector>(ReadOnlySpan<byte> haystack)
        where TWide : struct, IWide<TVector>
        where TVector : struct =>
        _one != null ? ScanOne<TWide, TVector>(haystack, _one) : ScanMany<TWide, TVector>(haystack);

    private unsafe int ScanOne<TWide, TVector>(ReadOnlySpan<byte> haystack, byte[] needle)
        where TWide : struct, IWide<TVector>
        where TVector : struct
    {
        var width = TWide.Width;
        var end = haystack.Length - width - Math.Max(_rareAt, _nextAt);
        if (end < 0)
        {
            return NotRun;
        }

        var rareFold = TWide.Splat(FoldBit(needle[_rareAt]));
        var nextFold = TWide.Splat(FoldBit(needle[_nextAt]));
        var rare = TWide.Splat((byte)(needle[_rareAt] | FoldBit(needle[_rareAt])));
        var next = TWide.Splat((byte)(needle[_nextAt] | FoldBit(needle[_nextAt])));
        fixed (byte* text = haystack)
        {
            var rareText = text + _rareAt;
            var nextText = text + _nextAt;
            var i = 0;
            for (; i <= end - (3 * width); i += 4 * width)
            {
                var m0 = Pair<TWide, TVector>(rareText + i, nextText + i, rareFold, nextFold, rare, next);
                var m1 = Pair<TWide, TVector>(rareText + i + width, nextText + i + width, rareFold, nextFold, rare, next);
                var m2 = Pair<TWide, TVector>(rareText + i + (2 * width), nextText + i + (2 * width), rareFold, nextFold, rare, next);
                var m3 = Pair<TWide, TVector>(rareText + i + (3 * width), nextText + i + (3 * width), rareFold, nextFold, rare, next);
                if (TWide.Bits(TWide.Or(TWide.Or(m0, m1), TWide.Or(m2, m3))) == 0)
                {
                    continue;
                }

                var at = Confirm(haystack, needle, i, TWide.Bits(m0));
                at = at >= 0 ? at : Confirm(haystack, needle, i + width, TWide.Bits(m1));
                at = at >= 0 ? at : Confirm(haystack, needle, i + (2 * width), TWide.Bits(m2));
                at = at >= 0 ? at : Confirm(haystack, needle, i + (3 * width), TWide.Bits(m3));
                if (at >= 0)
                {
                    return at;
                }
            }

            for (; i < end + width; i += width)
            {
                // The last vector ends at the end of the text and overlaps the one before it.
                var load = Math.Min(i, end);
                var bits = TWide.Bits(Pair<TWide, TVector>(rareText + load, nextText + load, rareFold, nextFold, rare, next));
                var at = Confirm(haystack, needle, load, bits >> (i - load) << (i - load));
                if (at >= 0)
                {
                    return at;
                }
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe TVector Pair<TWide, TVector>(byte* rareText, byte* nextText, TVector rareFold, TVector nextFold, TVector rare, TVector next)
        where TWide : struct, IWide<TVector>
        where TVector : struct =>
        TWide.And(
            TWide.Equal(TWide.Or(TWide.Load(rareText), rareFold), rare),
            TWide.Equal(TWide.Or(TWide.Load(nextText), nextFold), next));

    private int Confirm(ReadOnlySpan<byte> haystack, byte[] needle, int origin, ulong bits)
    {
        for (; bits != 0; bits &= bits - 1)
        {
            var at = origin + BitOperations.TrailingZeroCount(bits);
            if (MatchesAt(haystack, at, needle))
            {
                return at;
            }
        }

        return -1;
    }

    private unsafe int ScanMany<TWide, TVector>(ReadOnlySpan<byte> haystack)
        where TWide : struct, IWide<TVector>
        where TVector : struct
    {
        var width = TWide.Width;
        var end = haystack.Length - width - (_fingerprint - 1);
        if (end < 0 || !TWide.CanLookup)
        {
            return NotRun;
        }

        var second = _fingerprint > 1;
        var third = _fingerprint > 2;
        var low0 = TWide.Table(_low[0]);
        var high0 = TWide.Table(_high[0]);
        var low1 = second ? TWide.Table(_low[1]) : default;
        var high1 = second ? TWide.Table(_high[1]) : default;
        var low2 = third ? TWide.Table(_low[2]) : default;
        var high2 = third ? TWide.Table(_high[2]) : default;
        var nibble = TWide.Splat(0x0F);
        fixed (byte* text = haystack)
        {
            for (var i = 0; i < end + width; i += width)
            {
                // The last vector ends at the end of the text and overlaps the one before it.
                var load = Math.Min(i, end);
                var found = Fingerprint<TWide, TVector>(text + load, low0, high0, nibble);
                if (second)
                {
                    found = TWide.And(found, Fingerprint<TWide, TVector>(text + load + 1, low1, high1, nibble));
                }

                if (third)
                {
                    found = TWide.And(found, Fingerprint<TWide, TVector>(text + load + 2, low2, high2, nibble));
                }

                var bits = TWide.NonZeroBits(found) >> (i - load) << (i - load);
                if (bits == 0)
                {
                    continue;
                }

                var at = ConfirmBuckets<TWide, TVector>(haystack, load, bits, found);
                if (at >= 0)
                {
                    return at;
                }
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe TVector Fingerprint<TWide, TVector>(byte* text, TVector low, TVector high, TVector nibble)
        where TWide : struct, IWide<TVector>
        where TVector : struct
    {
        var chunk = TWide.Load(text);
        return TWide.And(TWide.Lookup(low, TWide.And(chunk, nibble)), TWide.Lookup(high, TWide.And(TWide.ShiftRight4(chunk), nibble)));
    }

    private unsafe int ConfirmBuckets<TWide, TVector>(ReadOnlySpan<byte> haystack, int origin, ulong bits, TVector found)
        where TWide : struct, IWide<TVector>
        where TVector : struct
    {
        var masks = stackalloc byte[64];
        TWide.Store(found, masks);
        for (; bits != 0; bits &= bits - 1)
        {
            var bit = BitOperations.TrailingZeroCount(bits);
            for (var mask = (uint)masks[bit]; mask != 0; mask &= mask - 1)
            {
                foreach (var needle in _buckets[BitOperations.TrailingZeroCount(mask)])
                {
                    if (MatchesAt(haystack, origin + bit, needle))
                    {
                        return origin + bit;
                    }
                }
            }
        }

        return -1;
    }

    private int IndexOfAnyScalar(ReadOnlySpan<byte> haystack)
    {
        for (var i = 0; i <= haystack.Length - _minLength; i++)
        {
            if (!_starts[haystack[i]])
            {
                continue;
            }

            foreach (var needle in _needles)
            {
                if (MatchesAt(haystack, i, needle))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// Needles that share a fingerprint share a bucket, so a hit on it confirms one bucket. Sorting puts
    /// them next to each other.
    /// </summary>
    private byte[][][] BuildBuckets()
    {
        var order = (byte[][])_needles.Clone();
        Array.Sort(order, (left, right) =>
        {
            for (var i = 0; i < _fingerprint; i++)
            {
                var compared = (left[i] | FoldBit(left[i])).CompareTo(right[i] | FoldBit(right[i]));
                if (compared != 0)
                {
                    return compared;
                }
            }

            return 0;
        });

        var buckets = new byte[Math.Min(Buckets, order.Length)][][];
        Span<byte> low = stackalloc byte[16 * 3];
        Span<byte> high = stackalloc byte[16 * 3];
        low.Clear();
        high.Clear();
        for (var bucket = 0; bucket < buckets.Length; bucket++)
        {
            var from = bucket * order.Length / buckets.Length;
            var to = (bucket + 1) * order.Length / buckets.Length;
            buckets[bucket] = order[from..to];
            foreach (var needle in buckets[bucket])
            {
                for (var i = 0; i < _fingerprint; i++)
                {
                    var value = needle[i];
                    low[(16 * i) + (value & 0x0F)] |= (byte)(1 << bucket);
                    high[(16 * i) + (value >> 4)] |= (byte)(1 << bucket);
                    high[(16 * i) + ((value ^ FoldBit(value)) >> 4)] |= (byte)(1 << bucket);
                }
            }
        }

        for (var i = 0; i < _fingerprint; i++)
        {
            _low[i] = Vector128.Create<byte>(low.Slice(16 * i, 16));
            _high[i] = Vector128.Create<byte>(high.Slice(16 * i, 16));
        }

        return buckets;
    }

    /// <summary>The bit that separates the two cases of a letter, or 0 when <paramref name="value"/> does not fold.</summary>
    private byte FoldBit(byte value) => _ignoreCase && char.IsAsciiLetter((char)value) ? (byte)0x20 : (byte)0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesAt(ReadOnlySpan<byte> haystack, int at, byte[] needle)
    {
        if ((uint)at + (uint)needle.Length > (uint)haystack.Length)
        {
            return false;
        }

        if (!_ignoreCase)
        {
            return haystack.Slice(at, needle.Length).SequenceEqual(needle);
        }

        for (var i = 0; i < needle.Length; i++)
        {
            if (!AsciiEqual(haystack[at + i], needle[i]))
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool AsciiEqual(byte left, byte right) =>
        left == right || ((left ^ right) == 0x20 && char.IsAsciiLetter((char)left));

    private int PickRare(byte[] needle, int except)
    {
        var best = -1;
        var bestRank = int.MaxValue;
        for (var i = 0; i < needle.Length; i++)
        {
            // A second copy of the first byte rejects less than another byte does.
            var rank = Rank(needle[i]) + (except >= 0 && needle[i] == needle[except] ? 20 : 0);
            if (i != except && rank < bestRank)
            {
                bestRank = rank;
                best = i;
            }
        }

        return best;
    }

    private int Rank(byte value)
    {
        // Rough English / source frequency. Lower is rarer and a better filter.
        var upper = value is >= (byte)'A' and <= (byte)'Z';
        var rank = (char)(upper ? value | 0x20 : value) switch
        {
            'e' or 't' or 'a' or 'o' or 'i' or 'n' or 's' or ' ' => 40,
            'r' or 'h' or 'l' or 'd' or 'c' or 'u' or 'm' => 30,
            '_' or '.' or '/' or '\\' or '(' or ')' or '"' or '\'' => 24,
            'b' or 'f' or 'g' or 'k' or 'p' or 'v' or 'w' or 'y' => 16,
            >= '0' and <= '9' => 18,
            'j' or 'q' or 'x' or 'z' => 3,
            _ => value < 32 ? 1 : 4,
        };
        return upper && !_ignoreCase ? (rank / 4) + 2 : rank;
    }
}

/// <summary>Memchr-style scan for UTF-16 newlines. Line numbers stay on the decoded string.</summary>
internal static class SimdNewline
{
    public static void Append(ReadOnlySpan<char> text, List<int> starts) =>
        Append(text, starts, Pick(text.Length));

    internal static void Append(ReadOnlySpan<char> text, List<int> starts, SimdIsa isa)
    {
        if (text.IsEmpty)
        {
            return;
        }

        if (isa == SimdIsa.Avx512 && Avx512BW.IsSupported && text.Length >= 32)
        {
            AppendAvx512(text, starts);
            return;
        }

        if (isa == SimdIsa.Avx2 && Avx2.IsSupported && text.Length >= 16)
        {
            AppendAvx2(text, starts);
            return;
        }

        if (isa == SimdIsa.Vector128 && (Sse2.IsSupported || Vector128.IsHardwareAccelerated) && text.Length >= 8)
        {
            Append128(text, starts);
            return;
        }

        AppendScalar(text, 0, starts);
    }

    private static SimdIsa Pick(int length)
    {
        if (Avx512BW.IsSupported && length >= 32)
        {
            return SimdIsa.Avx512;
        }

        if (Avx2.IsSupported && length >= 16)
        {
            return SimdIsa.Avx2;
        }

        if ((Sse2.IsSupported || Vector128.IsHardwareAccelerated) && length >= 8)
        {
            return SimdIsa.Vector128;
        }

        return SimdIsa.Scalar;
    }

    private static unsafe void AppendAvx512(ReadOnlySpan<char> text, List<int> starts)
    {
        if (!Avx512BW.IsSupported)
        {
            AppendScalar(text, 0, starts);
            return;
        }

        ref var origin = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(text));
        fixed (ushort* basePtr = &origin)
        {
            var nl = Vector512.Create((ushort)'\n');
            var i = 0;
            var last = text.Length - 32;
            for (; i <= last; i += 32)
            {
                var chunk = Avx512F.LoadVector512(basePtr + i);
                var bits = Avx512BW.CompareEqual(chunk, nl).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var bit = BitOperations.TrailingZeroCount(bits);
                    starts.Add(i + bit + 1);
                    bits &= bits - 1;
                }
            }

            AppendScalar(text, i, starts);
        }
    }

    private static unsafe void AppendAvx2(ReadOnlySpan<char> text, List<int> starts)
    {
        if (!Avx2.IsSupported)
        {
            AppendScalar(text, 0, starts);
            return;
        }

        ref var origin = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(text));
        fixed (ushort* basePtr = &origin)
        {
            var nl = Vector256.Create((ushort)'\n');
            var i = 0;
            var last = text.Length - 16;
            for (; i <= last; i += 16)
            {
                var chunk = Avx.LoadVector256(basePtr + i);
                var bits = (uint)Avx2.CompareEqual(chunk, nl).ExtractMostSignificantBits();
                while (bits != 0)
                {
                    var bit = BitOperations.TrailingZeroCount(bits);
                    starts.Add(i + bit + 1);
                    bits &= bits - 1;
                }
            }

            AppendScalar(text, i, starts);
        }
    }

    private static void Append128(ReadOnlySpan<char> text, List<int> starts)
    {
        if (Sse2.IsSupported)
        {
            AppendSse2(text, starts);
            return;
        }

        ref var origin = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(text));
        var nl = Vector128.Create((ushort)'\n');
        var i = 0;
        var last = text.Length - 8;
        for (; i <= last; i += 8)
        {
            var chunk = Vector128.LoadUnsafe(ref origin, (nuint)i);
            var bits = Vector128.Equals(chunk, nl).ExtractMostSignificantBits();
            while (bits != 0)
            {
                var bit = BitOperations.TrailingZeroCount(bits);
                starts.Add(i + bit + 1);
                bits &= bits - 1;
            }
        }

        AppendScalar(text, i, starts);
    }

    private static unsafe void AppendSse2(ReadOnlySpan<char> text, List<int> starts)
    {
        if (!Sse2.IsSupported)
        {
            AppendScalar(text, 0, starts);
            return;
        }

        ref var origin = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(text));
        fixed (ushort* basePtr = &origin)
        {
            var nl = Vector128.Create((ushort)'\n');
            var i = 0;
            var last = text.Length - 8;
            for (; i <= last; i += 8)
            {
                var chunk = Sse2.LoadVector128(basePtr + i);
                var eq = Sse2.CompareEqual(chunk, nl);
                var bits = (uint)Sse2.MoveMask(eq.AsByte());
                while (bits != 0)
                {
                    var bit = BitOperations.TrailingZeroCount(bits);
                    if ((bit & 1) == 0)
                    {
                        starts.Add(i + (bit >> 1) + 1);
                    }

                    bits &= bits - 1;
                }
            }

            AppendScalar(text, i, starts);
        }
    }

    private static void AppendScalar(ReadOnlySpan<char> text, int start, List<int> starts)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }
    }
}
