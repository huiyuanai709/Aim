using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Ngrep.Text;

internal sealed partial class SimdLiteralScanner
{
    /// <summary>
    /// Two needles. Overlapping loads compare the first two or three bytes of
    /// both patterns on every block, and only a block that survives that filter
    /// is confirmed. A miss does not store a mask or call out of the loop.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe int SearchTwoAvx512(ReadOnlySpan<byte> haystack)
    {
        if (!Avx512BW.IsSupported)
        {
            return IndexOfAnyScalar(haystack, 0);
        }

        var n0 = _needles[0];
        var n1 = _needles[1];
        var three = _minLength >= 3;
        var fold = _ignoreCase && FingerprintFolds(n0, n1, three ? 3 : 2);
        const int width = 64;
        var limit = haystack.Length - _minLength - (width - 1);
        ref var origin = ref MemoryMarshal.GetReference(haystack);
        fixed (byte* basePtr = &origin)
        {
        var a0 = Vector512.Create(n0[0]);
        var a1 = Vector512.Create(n0[1]);
        var b0 = Vector512.Create(n1[0]);
        var b1 = Vector512.Create(n1[1]);
        var i = 0;
        if (limit < 0)
        {
            return IndexOfAnyScalar(haystack, 0);
        }

        // Leading bytes that almost never occur (a lowercase file, an uppercase
        // needle) are a single compare. A dense alphabet keeps the branchless filter.
        if (!fold && SparsePair(basePtr, haystack.Length, n0[0], n1[0]))
        {
            while (i <= limit)
            {
                var bits = 0ul;
                var at = i;
                for (; i <= limit; i += width)
                {
                    at = i;
                    var chunk = Avx512F.LoadVector512(basePtr + i);
                    bits = (ulong)Avx512BW.MoveMask(Avx512F.Or(
                        Avx512BW.CompareEqual(chunk, a0),
                        Avx512BW.CompareEqual(chunk, b0)));
                    if (bits != 0)
                    {
                        break;
                    }
                }

                if (bits == 0)
                {
                    break;
                }

                var found = ConfirmBits(haystack, at, bits, endsMatched: false);
                if (found >= 0)
                {
                    return found;
                }

                i = at + width;
            }

            return IndexOfAnyScalar(haystack, i);
        }

        if (!fold && !three)
            {
                while (i <= limit)
                {
                    var bits = 0ul;
                    var at = i;
                    for (; i <= limit; i += width)
                    {
                        at = i;
                        var c0 = Avx512F.LoadVector512(basePtr + i);
                        var c1 = Avx512F.LoadVector512(basePtr + i + 1);
                        var m0 = Avx512F.And(Avx512BW.CompareEqual(c0, a0), Avx512BW.CompareEqual(c1, a1));
                        var m1 = Avx512F.And(Avx512BW.CompareEqual(c0, b0), Avx512BW.CompareEqual(c1, b1));
                        bits = (ulong)Avx512BW.MoveMask(Avx512F.Or(m0, m1));
                        if (bits != 0)
                        {
                            break;
                        }
                    }

                    if (bits == 0)
                    {
                        break;
                    }

                    var found = ConfirmBits(haystack, at, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }

                    i = at + width;
                }
            }
            else if (!fold)
            {
                var a2 = Vector512.Create(n0[2]);
                var b2 = Vector512.Create(n1[2]);
                while (i <= limit)
                {
                    var bits = 0ul;
                    var at = i;
                    for (; i <= limit; i += width)
                    {
                        at = i;
                        var c0 = Avx512F.LoadVector512(basePtr + i);
                        var c1 = Avx512F.LoadVector512(basePtr + i + 1);
                        var c2 = Avx512F.LoadVector512(basePtr + i + 2);
                        var m0 = Avx512F.And(Avx512BW.CompareEqual(c0, a0), Avx512BW.CompareEqual(c1, a1));
                        m0 = Avx512F.And(m0, Avx512BW.CompareEqual(c2, a2));
                        var m1 = Avx512F.And(Avx512BW.CompareEqual(c0, b0), Avx512BW.CompareEqual(c1, b1));
                        m1 = Avx512F.And(m1, Avx512BW.CompareEqual(c2, b2));
                        bits = (ulong)Avx512BW.MoveMask(Avx512F.Or(m0, m1));
                        if (bits != 0)
                        {
                            break;
                        }
                    }

                    if (bits == 0)
                    {
                        break;
                    }

                    var found = ConfirmBits(haystack, at, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }

                    i = at + width;
                }
            }
            else if (!three)
            {
                var a0Alt = Vector512.Create((byte)(n0[0] ^ 0x20));
                var a1Alt = Vector512.Create((byte)(n0[1] ^ 0x20));
                var b0Alt = Vector512.Create((byte)(n1[0] ^ 0x20));
                var b1Alt = Vector512.Create((byte)(n1[1] ^ 0x20));
                var f0 = IsAsciiLetter(n0[0]);
                var f1 = IsAsciiLetter(n0[1]);
                var f2 = IsAsciiLetter(n1[0]);
                var f3 = IsAsciiLetter(n1[1]);
                for (; i <= limit; i += width)
                {
                    var c0 = Avx512F.LoadVector512(basePtr + i);
                    var c1 = Avx512F.LoadVector512(basePtr + i + 1);
                    var m0 = Avx512F.And(Eq512(c0, a0, a0Alt, f0), Eq512(c1, a1, a1Alt, f1));
                    var m1 = Avx512F.And(Eq512(c0, b0, b0Alt, f2), Eq512(c1, b1, b1Alt, f3));
                    var bits = (ulong)Avx512BW.MoveMask(Avx512F.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }
            else
            {
                var a2 = Vector512.Create(n0[2]);
                var b2 = Vector512.Create(n1[2]);
                var a0Alt = Vector512.Create((byte)(n0[0] ^ 0x20));
                var a1Alt = Vector512.Create((byte)(n0[1] ^ 0x20));
                var a2Alt = Vector512.Create((byte)(n0[2] ^ 0x20));
                var b0Alt = Vector512.Create((byte)(n1[0] ^ 0x20));
                var b1Alt = Vector512.Create((byte)(n1[1] ^ 0x20));
                var b2Alt = Vector512.Create((byte)(n1[2] ^ 0x20));
                var f0 = IsAsciiLetter(n0[0]);
                var f1 = IsAsciiLetter(n0[1]);
                var f4 = IsAsciiLetter(n0[2]);
                var f2 = IsAsciiLetter(n1[0]);
                var f3 = IsAsciiLetter(n1[1]);
                var f5 = IsAsciiLetter(n1[2]);
                for (; i <= limit; i += width)
                {
                    var c0 = Avx512F.LoadVector512(basePtr + i);
                    var c1 = Avx512F.LoadVector512(basePtr + i + 1);
                    var c2 = Avx512F.LoadVector512(basePtr + i + 2);
                    var m0 = Avx512F.And(Eq512(c0, a0, a0Alt, f0), Eq512(c1, a1, a1Alt, f1));
                    m0 = Avx512F.And(m0, Eq512(c2, a2, a2Alt, f4));
                    var m1 = Avx512F.And(Eq512(c0, b0, b0Alt, f2), Eq512(c1, b1, b1Alt, f3));
                    m1 = Avx512F.And(m1, Eq512(c2, b2, b2Alt, f5));
                    var bits = (ulong)Avx512BW.MoveMask(Avx512F.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }

            return IndexOfAnyScalar(haystack, i);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe int SearchTwoAvx2(ReadOnlySpan<byte> haystack)
    {
        if (!Avx2.IsSupported)
        {
            return IndexOfAnyScalar(haystack, 0);
        }

        var n0 = _needles[0];
        var n1 = _needles[1];
        var three = _minLength >= 3;
        var fold = _ignoreCase && FingerprintFolds(n0, n1, three ? 3 : 2);
        const int width = 32;
        var limit = haystack.Length - _minLength - (width - 1);
        ref var origin = ref MemoryMarshal.GetReference(haystack);
        fixed (byte* basePtr = &origin)
        {
        var a0 = Vector256.Create(n0[0]);
        var a1 = Vector256.Create(n0[1]);
        var b0 = Vector256.Create(n1[0]);
        var b1 = Vector256.Create(n1[1]);
        var i = 0;
        if (limit < 0)
        {
            return IndexOfAnyScalar(haystack, 0);
        }

        if (!fold && SparsePair(basePtr, haystack.Length, n0[0], n1[0]))
        {
            while (i <= limit)
            {
                uint bits = 0;
                var at = i;
                for (; i <= limit; i += width)
                {
                    at = i;
                    var chunk = Avx.LoadVector256(basePtr + i);
                    bits = (uint)Avx2.MoveMask(Avx2.Or(Avx2.CompareEqual(chunk, a0), Avx2.CompareEqual(chunk, b0)));
                    if (bits != 0)
                    {
                        break;
                    }
                }

                if (bits == 0)
                {
                    break;
                }

                var found = ConfirmBits(haystack, at, bits, endsMatched: false);
                if (found >= 0)
                {
                    return found;
                }

                i = at + width;
            }

            return IndexOfAnyScalar(haystack, i);
        }

        if (!fold && !three)
            {
                for (; i <= limit; i += width)
                {
                    var c0 = Avx.LoadVector256(basePtr + i);
                    var c1 = Avx.LoadVector256(basePtr + i + 1);
                    var m0 = Avx2.And(Avx2.CompareEqual(c0, a0), Avx2.CompareEqual(c1, a1));
                    var m1 = Avx2.And(Avx2.CompareEqual(c0, b0), Avx2.CompareEqual(c1, b1));
                    var bits = (uint)Avx2.MoveMask(Avx2.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }
            else if (!fold)
            {
                var a2 = Vector256.Create(n0[2]);
                var b2 = Vector256.Create(n1[2]);
                for (; i <= limit; i += width)
                {
                    var c0 = Avx.LoadVector256(basePtr + i);
                    var c1 = Avx.LoadVector256(basePtr + i + 1);
                    var c2 = Avx.LoadVector256(basePtr + i + 2);
                    var m0 = Avx2.And(Avx2.CompareEqual(c0, a0), Avx2.CompareEqual(c1, a1));
                    m0 = Avx2.And(m0, Avx2.CompareEqual(c2, a2));
                    var m1 = Avx2.And(Avx2.CompareEqual(c0, b0), Avx2.CompareEqual(c1, b1));
                    m1 = Avx2.And(m1, Avx2.CompareEqual(c2, b2));
                    var bits = (uint)Avx2.MoveMask(Avx2.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }
            else if (!three)
            {
                var a0Alt = Vector256.Create((byte)(n0[0] ^ 0x20));
                var a1Alt = Vector256.Create((byte)(n0[1] ^ 0x20));
                var b0Alt = Vector256.Create((byte)(n1[0] ^ 0x20));
                var b1Alt = Vector256.Create((byte)(n1[1] ^ 0x20));
                var f0 = IsAsciiLetter(n0[0]);
                var f1 = IsAsciiLetter(n0[1]);
                var f2 = IsAsciiLetter(n1[0]);
                var f3 = IsAsciiLetter(n1[1]);
                for (; i <= limit; i += width)
                {
                    var c0 = Avx.LoadVector256(basePtr + i);
                    var c1 = Avx.LoadVector256(basePtr + i + 1);
                    var m0 = Avx2.And(Eq256(c0, a0, a0Alt, f0), Eq256(c1, a1, a1Alt, f1));
                    var m1 = Avx2.And(Eq256(c0, b0, b0Alt, f2), Eq256(c1, b1, b1Alt, f3));
                    var bits = (uint)Avx2.MoveMask(Avx2.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }
            else
            {
                var a2 = Vector256.Create(n0[2]);
                var b2 = Vector256.Create(n1[2]);
                var a0Alt = Vector256.Create((byte)(n0[0] ^ 0x20));
                var a1Alt = Vector256.Create((byte)(n0[1] ^ 0x20));
                var a2Alt = Vector256.Create((byte)(n0[2] ^ 0x20));
                var b0Alt = Vector256.Create((byte)(n1[0] ^ 0x20));
                var b1Alt = Vector256.Create((byte)(n1[1] ^ 0x20));
                var b2Alt = Vector256.Create((byte)(n1[2] ^ 0x20));
                var f0 = IsAsciiLetter(n0[0]);
                var f1 = IsAsciiLetter(n0[1]);
                var f4 = IsAsciiLetter(n0[2]);
                var f2 = IsAsciiLetter(n1[0]);
                var f3 = IsAsciiLetter(n1[1]);
                var f5 = IsAsciiLetter(n1[2]);
                for (; i <= limit; i += width)
                {
                    var c0 = Avx.LoadVector256(basePtr + i);
                    var c1 = Avx.LoadVector256(basePtr + i + 1);
                    var c2 = Avx.LoadVector256(basePtr + i + 2);
                    var m0 = Avx2.And(Eq256(c0, a0, a0Alt, f0), Eq256(c1, a1, a1Alt, f1));
                    m0 = Avx2.And(m0, Eq256(c2, a2, a2Alt, f4));
                    var m1 = Avx2.And(Eq256(c0, b0, b0Alt, f2), Eq256(c1, b1, b1Alt, f3));
                    m1 = Avx2.And(m1, Eq256(c2, b2, b2Alt, f5));
                    var bits = (uint)Avx2.MoveMask(Avx2.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }

            return IndexOfAnyScalar(haystack, i);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe int SearchTwoSse(ReadOnlySpan<byte> haystack)
    {
        if (!Sse2.IsSupported)
        {
            return IndexOfAnyScalar(haystack, 0);
        }

        var n0 = _needles[0];
        var n1 = _needles[1];
        var three = _minLength >= 3;
        var fold = _ignoreCase && FingerprintFolds(n0, n1, three ? 3 : 2);
        const int width = 16;
        var limit = haystack.Length - _minLength - (width - 1);
        ref var origin = ref MemoryMarshal.GetReference(haystack);
        fixed (byte* basePtr = &origin)
        {
            var a0 = Vector128.Create(n0[0]);
            var a1 = Vector128.Create(n0[1]);
            var b0 = Vector128.Create(n1[0]);
            var b1 = Vector128.Create(n1[1]);
            var i = 0;
            if (limit < 0)
            {
                return IndexOfAnyScalar(haystack, 0);
            }

            if (!fold && !three)
            {
                for (; i <= limit; i += width)
                {
                    var c0 = Sse2.LoadVector128(basePtr + i);
                    var c1 = Sse2.LoadVector128(basePtr + i + 1);
                    var m0 = Sse2.And(Sse2.CompareEqual(c0, a0), Sse2.CompareEqual(c1, a1));
                    var m1 = Sse2.And(Sse2.CompareEqual(c0, b0), Sse2.CompareEqual(c1, b1));
                    var bits = (uint)Sse2.MoveMask(Sse2.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }
            else if (!fold)
            {
                var a2 = Vector128.Create(n0[2]);
                var b2 = Vector128.Create(n1[2]);
                var pair = limit - width;
                for (; i <= pair; i += width * 2)
                {
                    var firstBits = TwoPrefixMask(basePtr + i, a0, a1, a2, b0, b1, b2);
                    var secondBits = TwoPrefixMask(basePtr + i + width, a0, a1, a2, b0, b1, b2);
                    if ((firstBits | secondBits) == 0)
                    {
                        continue;
                    }

                    if (firstBits != 0)
                    {
                        var found = ConfirmBits(haystack, i, firstBits, endsMatched: false);
                        if (found >= 0)
                        {
                            return found;
                        }
                    }

                    if (secondBits != 0)
                    {
                        var found = ConfirmBits(haystack, i + width, secondBits, endsMatched: false);
                        if (found >= 0)
                        {
                            return found;
                        }
                    }
                }

                for (; i <= limit; i += width)
                {
                    var bits = TwoPrefixMask(basePtr + i, a0, a1, a2, b0, b1, b2);
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }
            else if (!three)
            {
                var a0Alt = Vector128.Create((byte)(n0[0] ^ 0x20));
                var a1Alt = Vector128.Create((byte)(n0[1] ^ 0x20));
                var b0Alt = Vector128.Create((byte)(n1[0] ^ 0x20));
                var b1Alt = Vector128.Create((byte)(n1[1] ^ 0x20));
                var f0 = IsAsciiLetter(n0[0]);
                var f1 = IsAsciiLetter(n0[1]);
                var f2 = IsAsciiLetter(n1[0]);
                var f3 = IsAsciiLetter(n1[1]);
                for (; i <= limit; i += width)
                {
                    var c0 = Sse2.LoadVector128(basePtr + i);
                    var c1 = Sse2.LoadVector128(basePtr + i + 1);
                    var m0 = Sse2.And(Eq128(c0, a0, a0Alt, f0), Eq128(c1, a1, a1Alt, f1));
                    var m1 = Sse2.And(Eq128(c0, b0, b0Alt, f2), Eq128(c1, b1, b1Alt, f3));
                    var bits = (uint)Sse2.MoveMask(Sse2.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }
            else
            {
                var a2 = Vector128.Create(n0[2]);
                var b2 = Vector128.Create(n1[2]);
                var a0Alt = Vector128.Create((byte)(n0[0] ^ 0x20));
                var a1Alt = Vector128.Create((byte)(n0[1] ^ 0x20));
                var a2Alt = Vector128.Create((byte)(n0[2] ^ 0x20));
                var b0Alt = Vector128.Create((byte)(n1[0] ^ 0x20));
                var b1Alt = Vector128.Create((byte)(n1[1] ^ 0x20));
                var b2Alt = Vector128.Create((byte)(n1[2] ^ 0x20));
                var f0 = IsAsciiLetter(n0[0]);
                var f1 = IsAsciiLetter(n0[1]);
                var f4 = IsAsciiLetter(n0[2]);
                var f2 = IsAsciiLetter(n1[0]);
                var f3 = IsAsciiLetter(n1[1]);
                var f5 = IsAsciiLetter(n1[2]);
                for (; i <= limit; i += width)
                {
                    var c0 = Sse2.LoadVector128(basePtr + i);
                    var c1 = Sse2.LoadVector128(basePtr + i + 1);
                    var c2 = Sse2.LoadVector128(basePtr + i + 2);
                    var m0 = Sse2.And(Eq128(c0, a0, a0Alt, f0), Eq128(c1, a1, a1Alt, f1));
                    m0 = Sse2.And(m0, Eq128(c2, a2, a2Alt, f4));
                    var m1 = Sse2.And(Eq128(c0, b0, b0Alt, f2), Eq128(c1, b1, b1Alt, f3));
                    m1 = Sse2.And(m1, Eq128(c2, b2, b2Alt, f5));
                    var bits = (uint)Sse2.MoveMask(Sse2.Or(m0, m1));
                    if (bits == 0)
                    {
                        continue;
                    }

                    var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                    if (found >= 0)
                    {
                        return found;
                    }
                }
            }

            return IndexOfAnyScalar(haystack, i);
        }
    }

    private int SearchTwoVector128(ReadOnlySpan<byte> haystack)
    {
        var n0 = _needles[0];
        var n1 = _needles[1];
        var three = _minLength >= 3;
        var fold = _ignoreCase && FingerprintFolds(n0, n1, three ? 3 : 2);
        const int width = 16;
        var limit = haystack.Length - _minLength - (width - 1);
        ref var origin = ref MemoryMarshal.GetReference(haystack);
        var a0 = Vector128.Create(n0[0]);
        var a1 = Vector128.Create(n0[1]);
        var b0 = Vector128.Create(n1[0]);
        var b1 = Vector128.Create(n1[1]);
        var i = 0;
        if (limit < 0)
        {
            return IndexOfAnyScalar(haystack, 0);
        }

        if (!fold && SparsePair(haystack, n0[0], n1[0]))
        {
            while (i <= limit)
            {
                var bits = 0u;
                var at = i;
                for (; i <= limit; i += width)
                {
                    at = i;
                    var chunk = Vector128.LoadUnsafe(ref origin, (nuint)i);
                    bits = Vector128.BitwiseOr(Vector128.Equals(chunk, a0), Vector128.Equals(chunk, b0)).ExtractMostSignificantBits();
                    if (bits != 0)
                    {
                        break;
                    }
                }

                if (bits == 0)
                {
                    break;
                }

                var found = ConfirmBits(haystack, at, bits, endsMatched: false);
                if (found >= 0)
                {
                    return found;
                }

                i = at + width;
            }

            return IndexOfAnyScalar(haystack, i);
        }

        if (!fold && !three)
        {
            for (; i <= limit; i += width)
            {
                var c0 = Vector128.LoadUnsafe(ref origin, (nuint)i);
                var c1 = Vector128.LoadUnsafe(ref origin, (nuint)(i + 1));
                var m0 = Vector128.BitwiseAnd(Vector128.Equals(c0, a0), Vector128.Equals(c1, a1));
                var m1 = Vector128.BitwiseAnd(Vector128.Equals(c0, b0), Vector128.Equals(c1, b1));
                var bits = Vector128.BitwiseOr(m0, m1).ExtractMostSignificantBits();
                if (bits == 0)
                {
                    continue;
                }

                var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                if (found >= 0)
                {
                    return found;
                }
            }
        }
        else if (!fold)
        {
            var a2 = Vector128.Create(n0[2]);
            var b2 = Vector128.Create(n1[2]);
            for (; i <= limit; i += width)
            {
                var c0 = Vector128.LoadUnsafe(ref origin, (nuint)i);
                var c1 = Vector128.LoadUnsafe(ref origin, (nuint)(i + 1));
                var c2 = Vector128.LoadUnsafe(ref origin, (nuint)(i + 2));
                var m0 = Vector128.BitwiseAnd(Vector128.Equals(c0, a0), Vector128.Equals(c1, a1));
                m0 = Vector128.BitwiseAnd(m0, Vector128.Equals(c2, a2));
                var m1 = Vector128.BitwiseAnd(Vector128.Equals(c0, b0), Vector128.Equals(c1, b1));
                m1 = Vector128.BitwiseAnd(m1, Vector128.Equals(c2, b2));
                var bits = Vector128.BitwiseOr(m0, m1).ExtractMostSignificantBits();
                if (bits == 0)
                {
                    continue;
                }

                var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                if (found >= 0)
                {
                    return found;
                }
            }
        }
        else if (!three)
        {
            var a0Alt = Vector128.Create((byte)(n0[0] ^ 0x20));
            var a1Alt = Vector128.Create((byte)(n0[1] ^ 0x20));
            var b0Alt = Vector128.Create((byte)(n1[0] ^ 0x20));
            var b1Alt = Vector128.Create((byte)(n1[1] ^ 0x20));
            var f0 = IsAsciiLetter(n0[0]);
            var f1 = IsAsciiLetter(n0[1]);
            var f2 = IsAsciiLetter(n1[0]);
            var f3 = IsAsciiLetter(n1[1]);
            for (; i <= limit; i += width)
            {
                var c0 = Vector128.LoadUnsafe(ref origin, (nuint)i);
                var c1 = Vector128.LoadUnsafe(ref origin, (nuint)(i + 1));
                var m0 = Vector128.BitwiseAnd(EqVec(c0, a0, a0Alt, f0), EqVec(c1, a1, a1Alt, f1));
                var m1 = Vector128.BitwiseAnd(EqVec(c0, b0, b0Alt, f2), EqVec(c1, b1, b1Alt, f3));
                var bits = Vector128.BitwiseOr(m0, m1).ExtractMostSignificantBits();
                if (bits == 0)
                {
                    continue;
                }

                var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                if (found >= 0)
                {
                    return found;
                }
            }
        }
        else
        {
            var a2 = Vector128.Create(n0[2]);
            var b2 = Vector128.Create(n1[2]);
            var a0Alt = Vector128.Create((byte)(n0[0] ^ 0x20));
            var a1Alt = Vector128.Create((byte)(n0[1] ^ 0x20));
            var a2Alt = Vector128.Create((byte)(n0[2] ^ 0x20));
            var b0Alt = Vector128.Create((byte)(n1[0] ^ 0x20));
            var b1Alt = Vector128.Create((byte)(n1[1] ^ 0x20));
            var b2Alt = Vector128.Create((byte)(n1[2] ^ 0x20));
            var f0 = IsAsciiLetter(n0[0]);
            var f1 = IsAsciiLetter(n0[1]);
            var f4 = IsAsciiLetter(n0[2]);
            var f2 = IsAsciiLetter(n1[0]);
            var f3 = IsAsciiLetter(n1[1]);
            var f5 = IsAsciiLetter(n1[2]);
            for (; i <= limit; i += width)
            {
                var c0 = Vector128.LoadUnsafe(ref origin, (nuint)i);
                var c1 = Vector128.LoadUnsafe(ref origin, (nuint)(i + 1));
                var c2 = Vector128.LoadUnsafe(ref origin, (nuint)(i + 2));
                var m0 = Vector128.BitwiseAnd(EqVec(c0, a0, a0Alt, f0), EqVec(c1, a1, a1Alt, f1));
                m0 = Vector128.BitwiseAnd(m0, EqVec(c2, a2, a2Alt, f4));
                var m1 = Vector128.BitwiseAnd(EqVec(c0, b0, b0Alt, f2), EqVec(c1, b1, b1Alt, f3));
                m1 = Vector128.BitwiseAnd(m1, EqVec(c2, b2, b2Alt, f5));
                var bits = Vector128.BitwiseOr(m0, m1).ExtractMostSignificantBits();
                if (bits == 0)
                {
                    continue;
                }

                var found = ConfirmBits(haystack, i, bits, endsMatched: false);
                if (found >= 0)
                {
                    return found;
                }
            }
        }

        return IndexOfAnyScalar(haystack, i);
    }

    private static unsafe bool SparsePair(byte* data, int length, byte x, byte y) =>
        SparsePair(new ReadOnlySpan<byte>(data, length), x, y);

    private static bool SparsePair(ReadOnlySpan<byte> data, byte x, byte y)
    {
        var n = data.Length < 256 ? data.Length : 256;
        var hits = 0;
        for (var i = 0; i < n; i++)
        {
            var value = data[i];
            if (value != x && value != y)
            {
                continue;
            }

            if (++hits > 1)
            {
                return false;
            }
        }

        return true;
    }

    private static bool FingerprintFolds(byte[] left, byte[] right, int fp)
    {
        for (var i = 0; i < fp; i++)
        {
            if (IsAsciiLetter(left[i]) || IsAsciiLetter(right[i]))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Eq512(Vector512<byte> chunk, Vector512<byte> expected, Vector512<byte> alt, bool fold)
    {
        if (!fold)
        {
            return Avx512BW.CompareEqual(chunk, expected);
        }

        // One compare: b | 0x20 collapses both cases of an ASCII letter, and nothing else.
        _ = alt;
        var bit = Vector512.Create((byte)0x20);
        return Avx512BW.CompareEqual(Avx512F.Or(chunk, bit), Avx512F.Or(expected, bit));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Eq256(Vector256<byte> chunk, Vector256<byte> expected, Vector256<byte> alt, bool fold)
    {
        if (!fold)
        {
            return Avx2.CompareEqual(chunk, expected);
        }

        _ = alt;
        var bit = Vector256.Create((byte)0x20);
        return Avx2.CompareEqual(Avx2.Or(chunk, bit), Avx2.Or(expected, bit));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe uint TwoPrefixMask(
        byte* at,
        Vector128<byte> a0,
        Vector128<byte> a1,
        Vector128<byte> a2,
        Vector128<byte> b0,
        Vector128<byte> b1,
        Vector128<byte> b2)
    {
        var c0 = Sse2.LoadVector128(at);
        var c1 = Sse2.LoadVector128(at + 1);
        var c2 = Sse2.LoadVector128(at + 2);
        var m0 = Sse2.And(Sse2.CompareEqual(c0, a0), Sse2.CompareEqual(c1, a1));
        m0 = Sse2.And(m0, Sse2.CompareEqual(c2, a2));
        var m1 = Sse2.And(Sse2.CompareEqual(c0, b0), Sse2.CompareEqual(c1, b1));
        m1 = Sse2.And(m1, Sse2.CompareEqual(c2, b2));
        return (uint)Sse2.MoveMask(Sse2.Or(m0, m1));
    }

    private static Vector128<byte> Eq128(Vector128<byte> chunk, Vector128<byte> expected, Vector128<byte> alt, bool fold)
    {
        if (!fold)
        {
            return Sse2.CompareEqual(chunk, expected);
        }

        _ = alt;
        var bit = Vector128.Create((byte)0x20);
        return Sse2.CompareEqual(Sse2.Or(chunk, bit), Sse2.Or(expected, bit));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> EqVec(Vector128<byte> chunk, Vector128<byte> expected, Vector128<byte> alt, bool fold)
    {
        if (!fold)
        {
            return Vector128.Equals(chunk, expected);
        }

        _ = alt;
        var bit = Vector128.Create((byte)0x20);
        return Vector128.Equals(Vector128.BitwiseOr(chunk, bit), Vector128.BitwiseOr(expected, bit));
    }
}
