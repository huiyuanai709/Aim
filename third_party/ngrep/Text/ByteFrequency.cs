namespace Ngrep.Text;

/// <summary>
/// How common each byte is in source code, in parts per thousand, rounded up for bytes that occur at all.
/// The scans only use it to choose what to look for, so a different text costs speed and not correctness.
/// </summary>
internal static class ByteFrequency
{
    private static ReadOnlySpan<byte> Table =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 9, 23, 0, 0, 9, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        250, 1, 9, 1, 1, 1, 1, 3, 9, 9, 1, 1, 7, 3, 12, 7,
        5, 3, 2, 2, 1, 1, 1, 1, 1, 1, 5, 5, 6, 5, 6, 1,
        1, 6, 2, 7, 3, 4, 3, 2, 1, 5, 1, 2, 3, 3, 3, 3,
        3, 1, 4, 7, 6, 1, 2, 2, 1, 1, 1, 2, 1, 2, 1, 4,
        1, 38, 8, 20, 18, 64, 8, 9, 7, 37, 1, 3, 23, 14, 40, 34,
        14, 1, 37, 33, 49, 17, 6, 3, 5, 10, 1, 4, 1, 4, 1, 0,
    ];

    public static int PerMille(byte value) => value < 128 ? Table[value] : 0;

    /// <summary>The share of text bytes in the class, capped at all of them.</summary>
    public static int PerMille(ulong m0, ulong m1)
    {
        var sum = 0;
        for (var value = 0; value < 128; value++)
        {
            if (((value < 64 ? m0 : m1) >> (value & 63) & 1) != 0)
            {
                sum += Table[value];
            }
        }

        return Math.Min(sum, 1000);
    }
}
