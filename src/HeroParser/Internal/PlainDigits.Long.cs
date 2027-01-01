using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.Internal;

/// <content>Reads 17 to 20 characters from two vectors, which go through most steps together.</content>
internal readonly partial struct PlainDigits
{
    /// <summary>Reads up to 19 digits and an optional point, without a sign.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadTwoRegisters(ref byte source, int length, out ulong digits, out int scale)
    {
        var high = LoadDigits(ref source, length - WIDTH);
        var low = Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (nint)(uint)(length - WIDTH))) - Vector128.Create((byte)'0');
        bool valid = AdvSimd.Arm64.IsSupported
            ? TryConvertWithAdvSimd(high, low, out ulong highValue, out ulong lowValue, out scale)
            : TryConvertWithSse(high, low, out highValue, out lowValue, out scale);
        digits = lowValue + (highValue * WIDTH_VALUE);
        return valid && highValue < 1_000;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConvertWithSse(
        Vector128<byte> high, Vector128<byte> low, out ulong highValue, out ulong lowValue, out int scale)
    {
        highValue = 0;
        lowValue = 0;
        scale = 0;
        var pointCharacter = Vector128.Create((byte)POINT_LESS_ZERO);
        uint points = Vector128.Equals(high, pointCharacter).ExtractMostSignificantBits() |
            (Vector128.Equals(low, pointCharacter).ExtractMostSignificantBits() << WIDTH);
        if (points != 0)
        {
            int point = BitOperations.TrailingZeroCount(points);
            scale = LOOK_BEHIND - 1 - point;
            if (point >= WIDTH)
            {
                // The last character before the low half moves into it.
                low = RemoveByte(low, point - WIDTH) | Sse2.ShiftRightLogical128BitLane(high, LAST);
                point = LAST;
            }

            high = RemoveByte(high, point);
        }

        if (Sse2.SubtractSaturate(Sse2.Max(high, low), Vector128.Create((byte)9)) != Vector128<byte>.Zero)
            return false;

        var fours = Sse41.PackUnsignedSaturate(ToFours(high), ToFours(low)).AsInt16();
        var eights = Sse2.MultiplyAddAdjacent(fours, Vector128.Create(0x0001_2710).AsInt16()).AsUInt64();
        highValue = JoinEights(eights.ToScalar());
        lowValue = JoinEights(eights.GetElement(1));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ToFours(Vector128<byte> digits)
        => Sse2.MultiplyAddAdjacent(
            Ssse3.MultiplyAddAdjacent(digits, Vector128.Create((short)0x010A).AsSByte()),
            Vector128.Create(0x0001_0064).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConvertWithAdvSimd(
        Vector128<byte> high, Vector128<byte> low, out ulong highValue, out ulong lowValue, out int scale)
    {
        highValue = 0;
        lowValue = 0;

        // The place of the first point in both vectors, or -1.
        var places = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
        var lowPlaces = places | Vector128.Create((byte)WIDTH);
        var pointCharacter = Vector128.Create((byte)POINT_LESS_ZERO);
        var matches = AdvSimd.Min(
            AdvSimd.OrNot(places, Vector128.Equals(high, pointCharacter)),
            AdvSimd.OrNot(lowPlaces, Vector128.Equals(low, pointCharacter)));
        var point = AdvSimd.Arm64.MinAcross(matches);
        int place = point.AsSByte().ToScalar();
        scale = place >= 0 ? LOOK_BEHIND - 1 - place : 0;

        // Everything up to the point moves over it. The place before the first one gives a zero.
        var last = AdvSimd.DuplicateSelectedScalarToVector128(point, 0).AsSByte();
        var both = (high, low);
        high = AdvSimd.Arm64.VectorTableLookup(both, places + Vector128.GreaterThanOrEqual(last, places.AsSByte()).AsByte());
        low = AdvSimd.Arm64.VectorTableLookup(both, lowPlaces + Vector128.GreaterThanOrEqual(last, lowPlaces.AsSByte()).AsByte());
        if (AdvSimd.Arm64.MaxAcross(AdvSimd.Max(high, low)).ToScalar() > 9)
            return false;

        var pairs = AdvSimd.Arm64.UnzipEven(ToPairs(high), ToPairs(low));
        var pairFactors = Vector128.Create((ushort)0x0164).AsByte();
        var fours = AdvSimd.Arm64.AddPairwise(
            AdvSimd.MultiplyWideningLower(pairs.GetLower(), pairFactors.GetLower()),
            AdvSimd.MultiplyWideningUpper(pairs, pairFactors));
        var fourFactors = Vector128.Create(0x0001_2710u).AsUInt16();
        var eights = AdvSimd.Arm64.AddPairwise(
            AdvSimd.MultiplyWideningLower(fours.GetLower(), fourFactors.GetLower()),
            AdvSimd.MultiplyWideningUpper(fours, fourFactors)).AsUInt64();
        highValue = JoinEights(eights.ToScalar());
        lowValue = JoinEights(eights.GetElement(1));
        return true;
    }

    /// <summary>The value of two neighbouring digits in the low byte of each pair of bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ToPairs(Vector128<byte> digits)
        => AdvSimd.ShiftRightLogicalAdd(
            AdvSimd.Multiply(digits, Vector128.Create((byte)10)).AsUInt16(), digits.AsUInt16(), 8).AsByte();

    /// <summary>The value of two numbers of eight digits, the first one in the lower half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong JoinEights(ulong eights) => ((uint)eights * CHUNK_VALUE) + (eights >> 32);
}
