using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Ngrep.Text;

/// <summary>
/// Finds positions where up to three bytes at fixed offsets belong to given ASCII classes, such as the
/// digit and its neighbours in <c>[a-z]{3}[0-9][a-z]{2}</c>. Each class is two nibble lookups: the low
/// nibble gives the high nibbles it is a member with, one bit each, and the high nibble picks its bit.
/// </summary>
internal sealed class SimdClassWindow
{
    private const int MaxParts = 3;

    /// <summary>A window denser than this stops the scan too often to pay for restarting it.</summary>
    private const double MaxDensity = 1.0 / 24;

    private readonly Part[] _parts;
    private readonly int _span;

    private SimdClassWindow(Part[] parts)
    {
        _parts = parts;
        _span = parts.Max(static part => part.Offset) + 1;
    }

    /// <summary>
    /// Picks the most selective positions. <paramref name="classes"/> holds the possible bytes at each
    /// offset from the start of any match. Null when they are too common to be worth a scan.
    /// </summary>
    public static SimdClassWindow? TryCreate(IReadOnlyList<(ulong M0, ulong M1, ulong M2, ulong M3)> classes)
    {
        var parts = new List<Part>(classes.Count);
        for (var offset = 0; offset < classes.Count; offset++)
        {
            var (m0, m1, m2, m3) = classes[offset];
            if ((m2 | m3) == 0)
            {
                parts.Add(new Part(offset, m0, m1));
            }
        }

        parts.Sort(static (left, right) => left.PerMille != right.PerMille
            ? left.PerMille.CompareTo(right.PerMille)
            : left.Offset.CompareTo(right.Offset));
        var chosen = parts.Take(MaxParts).Where(static part => part.PerMille < 800).ToArray();
        var density = chosen.Aggregate(1.0, static (product, part) => product * Math.Max(part.PerMille, 1) / 1000);
        return chosen.Length == 0 || density > MaxDensity ? null : new SimdClassWindow(chosen);
    }

    /// <summary>First position at or after <paramref name="from"/> where every class matches, or -1.</summary>
    public int IndexOf(ReadOnlySpan<byte> text, int from)
    {
        var rest = text[from..];
        var found = -2;
        if (Avx512BW.IsSupported)
        {
            found = Scan<Wide512, Vector512<byte>>(rest);
        }

        if (found == -2 && Avx2.IsSupported)
        {
            found = Scan<Wide256, Vector256<byte>>(rest);
        }

        if (found == -2 && Wide128.CanLookup)
        {
            found = Scan<Wide128, Vector128<byte>>(rest);
        }

        if (found == -2)
        {
            found = ScanScalar(rest);
        }

        return found < 0 ? -1 : from + found;
    }

    private int ScanScalar(ReadOnlySpan<byte> text)
    {
        for (var at = 0; at <= text.Length - _span; at++)
        {
            var all = true;
            foreach (var part in _parts)
            {
                all &= part.Contains(text[at + part.Offset]);
            }

            if (all)
            {
                return at;
            }
        }

        return -1;
    }

    /// <summary>-2 when the text is shorter than one vector.</summary>
    private unsafe int Scan<TWide, TVector>(ReadOnlySpan<byte> text)
        where TWide : struct, IWide<TVector>
        where TVector : struct
    {
        var width = TWide.Width;
        var end = text.Length - width - (_span - 1);
        if (end < 0)
        {
            return -2;
        }

        var second = _parts.Length > 1;
        var third = _parts.Length > 2;
        var offset0 = _parts[0].Offset;
        var offset1 = second ? _parts[1].Offset : 0;
        var offset2 = third ? _parts[2].Offset : 0;
        var table0 = TWide.Table(_parts[0].Low);
        var table1 = second ? TWide.Table(_parts[1].Low) : default;
        var table2 = third ? TWide.Table(_parts[2].Low) : default;
        var highBit = TWide.Table(Vector128.Create(1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0));
        var nibble = TWide.Splat(0x0F);
        var zero = TWide.Splat(0);
        var all = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
        fixed (byte* start = text)
        {
            for (var i = 0; i < end + width; i += width)
            {
                // The last vector ends at the end of the text and overlaps the one before it.
                var load = Math.Min(i, end);
                var misses = TWide.Equal(Members<TWide, TVector>(start + load + offset0, table0, highBit, nibble), zero);
                if (second)
                {
                    misses = TWide.Or(misses, TWide.Equal(Members<TWide, TVector>(start + load + offset1, table1, highBit, nibble), zero));
                }

                if (third)
                {
                    misses = TWide.Or(misses, TWide.Equal(Members<TWide, TVector>(start + load + offset2, table2, highBit, nibble), zero));
                }

                var bits = (TWide.Bits(misses) ^ all) >> (i - load);
                if (bits != 0)
                {
                    return i + BitOperations.TrailingZeroCount(bits);
                }
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe TVector Members<TWide, TVector>(byte* text, TVector low, TVector highBit, TVector nibble)
        where TWide : struct, IWide<TVector>
        where TVector : struct
    {
        var chunk = TWide.Load(text);
        return TWide.And(TWide.Lookup(low, TWide.And(chunk, nibble)), TWide.Lookup(highBit, TWide.And(TWide.ShiftRight4(chunk), nibble)));
    }

    private readonly struct Part
    {
        private readonly ulong _m0;
        private readonly ulong _m1;

        public Part(int offset, ulong m0, ulong m1)
        {
            Offset = offset;
            _m0 = m0;
            _m1 = m1;
            PerMille = ByteFrequency.PerMille(m0, m1);
            Span<byte> low = stackalloc byte[16];
            low.Clear();
            for (var value = 0; value < 128; value++)
            {
                if (Contains((byte)value))
                {
                    low[value & 0x0F] |= (byte)(1 << (value >> 4));
                }
            }

            Low = Vector128.Create<byte>(low);
        }

        public int Offset { get; }

        public int PerMille { get; }

        public Vector128<byte> Low { get; }

        public bool Contains(byte value) => value < 128 && ((value < 64 ? _m0 : _m1) >> (value & 63) & 1) != 0;
    }
}
