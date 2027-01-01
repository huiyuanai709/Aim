using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Ngrep.Text;

/// <summary>The vector operations the scans use, so that each scan is written once for every width.</summary>
internal interface IWide<TVector>
    where TVector : struct
{
    static abstract int Width { get; }

    static abstract bool CanLookup { get; }

    static abstract unsafe TVector Load(byte* from);

    static abstract unsafe void Store(TVector value, byte* to);

    static abstract TVector Splat(byte value);

    /// <summary>The 16-byte table repeated in every 128-bit lane.</summary>
    static abstract TVector Table(Vector128<byte> table);

    /// <summary>Indexes each lane's table. Every index is below 16.</summary>
    static abstract TVector Lookup(TVector table, TVector indexes);

    /// <summary>Shifts 16-bit elements. The caller masks the bits that come from the neighbouring byte.</summary>
    static abstract TVector ShiftRight4(TVector value);

    static abstract TVector And(TVector left, TVector right);

    static abstract TVector Or(TVector left, TVector right);

    static abstract TVector Equal(TVector left, TVector right);

    static abstract ulong Bits(TVector mask);

    static abstract ulong NonZeroBits(TVector value);
}

internal readonly struct Wide128 : IWide<Vector128<byte>>
{
    public static int Width => 16;

    public static bool CanLookup => Ssse3.IsSupported || System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported;

    public static unsafe Vector128<byte> Load(byte* from) => Vector128.Load(from);

    public static unsafe void Store(Vector128<byte> value, byte* to) => value.Store(to);

    public static Vector128<byte> Splat(byte value) => Vector128.Create(value);

    public static Vector128<byte> Table(Vector128<byte> table) => table;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Lookup(Vector128<byte> table, Vector128<byte> indexes) =>
        Ssse3.IsSupported ? Ssse3.Shuffle(table, indexes) : Vector128.Shuffle(table, indexes);

    public static Vector128<byte> ShiftRight4(Vector128<byte> value) => (value.AsUInt16() >>> 4).AsByte();

    public static Vector128<byte> And(Vector128<byte> left, Vector128<byte> right) => left & right;

    public static Vector128<byte> Or(Vector128<byte> left, Vector128<byte> right) => left | right;

    public static Vector128<byte> Equal(Vector128<byte> left, Vector128<byte> right) => Vector128.Equals(left, right);

    public static ulong Bits(Vector128<byte> mask) => mask.ExtractMostSignificantBits();

    public static ulong NonZeroBits(Vector128<byte> value) => (~Vector128.Equals(value, Vector128<byte>.Zero)).ExtractMostSignificantBits();
}

internal readonly struct Wide256 : IWide<Vector256<byte>>
{
    public static int Width => 32;

    public static bool CanLookup => true;

    public static unsafe Vector256<byte> Load(byte* from) => Vector256.Load(from);

    public static unsafe void Store(Vector256<byte> value, byte* to) => value.Store(to);

    public static Vector256<byte> Splat(byte value) => Vector256.Create(value);

    public static Vector256<byte> Table(Vector128<byte> table) => Vector256.Create(table, table);

    public static Vector256<byte> Lookup(Vector256<byte> table, Vector256<byte> indexes) => Avx2.Shuffle(table, indexes);

    public static Vector256<byte> ShiftRight4(Vector256<byte> value) => (value.AsUInt16() >>> 4).AsByte();

    public static Vector256<byte> And(Vector256<byte> left, Vector256<byte> right) => left & right;

    public static Vector256<byte> Or(Vector256<byte> left, Vector256<byte> right) => left | right;

    public static Vector256<byte> Equal(Vector256<byte> left, Vector256<byte> right) => Vector256.Equals(left, right);

    public static ulong Bits(Vector256<byte> mask) => mask.ExtractMostSignificantBits();

    public static ulong NonZeroBits(Vector256<byte> value) => (~Vector256.Equals(value, Vector256<byte>.Zero)).ExtractMostSignificantBits();
}

internal readonly struct Wide512 : IWide<Vector512<byte>>
{
    public static int Width => 64;

    public static bool CanLookup => true;

    public static unsafe Vector512<byte> Load(byte* from) => Vector512.Load(from);

    public static unsafe void Store(Vector512<byte> value, byte* to) => value.Store(to);

    public static Vector512<byte> Splat(byte value) => Vector512.Create(value);

    public static Vector512<byte> Table(Vector128<byte> table)
    {
        var half = Vector256.Create(table, table);
        return Vector512.Create(half, half);
    }

    public static Vector512<byte> Lookup(Vector512<byte> table, Vector512<byte> indexes) => Avx512BW.Shuffle(table, indexes);

    public static Vector512<byte> ShiftRight4(Vector512<byte> value) => (value.AsUInt16() >>> 4).AsByte();

    public static Vector512<byte> And(Vector512<byte> left, Vector512<byte> right) => left & right;

    public static Vector512<byte> Or(Vector512<byte> left, Vector512<byte> right) => left | right;

    public static Vector512<byte> Equal(Vector512<byte> left, Vector512<byte> right) => Vector512.Equals(left, right);

    public static ulong Bits(Vector512<byte> mask) => mask.ExtractMostSignificantBits();

    public static ulong NonZeroBits(Vector512<byte> value) => (~Vector512.Equals(value, Vector512<byte>.Zero)).ExtractMostSignificantBits();
}
