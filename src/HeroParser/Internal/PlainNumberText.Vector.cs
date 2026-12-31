using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.Internal;

/// <content>Writes all digits of a number at once and makes room for the point among them.</content>
internal readonly partial struct PlainNumberText
{
    private const int WIDTH = 2 * CHUNK;

    // Row n puts sixteen digits, the last one first, in their order and leaves place n free.
    private static ReadOnlySpan<byte> WithPoint =>
    [
        0x80, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 0x80, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 0x80, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 0x80, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 0x80, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 0x80, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 0x80, 9, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 0x80, 8, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 8, 0x80, 7, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 8, 7, 0x80, 6, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 0x80, 5, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 0x80, 4, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 0x80, 3, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 0x80, 2, 1,
        15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 0x80, 1
    ];

    private static bool HasVectors
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Ssse3.IsSupported || AdvSimd.Arm64.IsSupported;
    }

    /// <summary>
    /// Writes seventeen digits with a point after the first <paramref name="wholeLength"/> ones, and returns the length
    /// without the zeros at the end. A digit after the point must be other than zero.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteSeventeenDigits(ref char destination, ulong digits, int wholeLength)
    {
        ulong high = digits / CHUNK_VALUE;
        ulong low = digits - (high * CHUNK_VALUE);
        uint first = (uint)high / (uint)CHUNK_VALUE;
        var reversed = ToReversedDigits(Vector128.Create(low, (uint)high - (first * (uint)CHUNK_VALUE)));

        destination = (char)('0' + first);
        var order = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(WithPoint), (uint)((wholeLength - 1) * WIDTH));
        var text = (AdvSimd.Arm64.IsSupported
            ? AdvSimd.Arm64.VectorTableLookup(reversed, order)
            : Ssse3.Shuffle(reversed, order)) + Vector128.Create((byte)'0');
        ref ushort rest = ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref destination, 1));
        Vector128.WidenLower(text).StoreUnsafe(ref rest);
        Vector128.WidenUpper(text).StoreUnsafe(ref rest, CHUNK);
        Unsafe.Add(ref destination, WIDTH + 1) = (char)('0' + reversed.ToScalar());
        Unsafe.Add(ref destination, wholeLength) = '.';
        return WIDTH + 2 - CountFirstZeros(reversed);
    }

    /// <summary>The number of zero bytes before the first other one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountFirstZeros(Vector128<byte> digits)
    {
        var zeros = Vector128.Equals(digits, Vector128<byte>.Zero);
        if (AdvSimd.IsSupported)
        {
            // Four bits for each byte.
            var bits = AdvSimd.ShiftRightLogicalNarrowingLower(zeros.AsUInt16(), 4);
            return BitOperations.TrailingZeroCount(~bits.AsUInt64().ToScalar()) >> 2;
        }

        return BitOperations.TrailingZeroCount(~zeros.ExtractMostSignificantBits());
    }

    /// <summary>The digits of two values below 100,000,000, each with its last digit in its lowest byte.</summary>
    /// <remarks>
    /// Splits eights into fours, fours into pairs and pairs into digits. Each step puts the quotient above the
    /// remainder: value + (quotient * (place - divisor)).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ToReversedDigits(Vector128<ulong> eights)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            var narrow = AdvSimd.ExtractNarrowingLower(eights);
            var upperFours = AdvSimd.MultiplyWideningLower(narrow, Vector64.Create(0xD1B71759u)) >> 45;
            var fours = AdvSimd.MultiplyWideningLowerAndAdd(
                eights, AdvSimd.ExtractNarrowingLower(upperFours), Vector64.Create(uint.MaxValue - 9_999)).AsInt16();
            var upperPairs = AdvSimd.ShiftRightLogical(
                AdvSimd.MultiplyDoublingSaturateHigh(fours, Vector128.Create((short)5243)).AsUInt16(), 4);
            var pairs = AdvSimd.MultiplyAdd(
                fours.AsUInt32(), upperPairs.AsUInt32(), Vector128.Create((1u << 16) - 100)).AsInt16();
            var upperDigits = AdvSimd.MultiplyDoublingSaturateHigh(pairs, Vector128.Create((short)(103 << 5)));
            return AdvSimd.MultiplyAdd(pairs, upperDigits, Vector128.Create((short)((1 << 8) - 10))).AsByte();
        }
        else
        {
            var upperFours = Sse2.ShiftRightLogical(
                Sse2.Multiply(eights.AsUInt32(), Vector128.Create(0xD1B71759ul).AsUInt32()), 45);
            var fours = eights + Sse2.Multiply(upperFours.AsUInt32(), Vector128.Create((1ul << 32) - 10_000).AsUInt32());
            var upperPairs = Sse2.ShiftRightLogical(
                Sse2.MultiplyHigh(fours.AsUInt16(), Vector128.Create((ushort)5243)), 3);
            // The product with 2^16 - 100, from a shift and a multiplication of 16 bits.
            var pairs = fours.AsUInt16() - (upperPairs * Vector128.Create((ushort)100)) +
                Sse2.ShiftLeftLogical(upperPairs.AsUInt32(), 16).AsUInt16();
            var upperDigits = Sse2.MultiplyHigh(pairs, Vector128.Create((ushort)6554));
            return (pairs + (upperDigits * Vector128.Create((ushort)((1 << 8) - 10)))).AsByte();
        }
    }
}
