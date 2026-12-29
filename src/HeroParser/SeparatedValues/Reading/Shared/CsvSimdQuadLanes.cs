using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace HeroParser.SeparatedValues.Reading.Shared;

/// <summary>Four 128-bit vectors treated as one 64-element chunk.</summary>
internal readonly struct Vector128Quad(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c, Vector128<byte> d)
{
    internal readonly Vector128<byte> A = a;
    internal readonly Vector128<byte> B = b;
    internal readonly Vector128<byte> C = c;
    internal readonly Vector128<byte> D = d;
}

/// <summary>
/// 128-bit SIMD with 64-element chunks, for the same reason as <see cref="Avx2PairLanes"/>. ARM64 gains more, because it
/// has no instruction that extracts a mask and can fold four vectors into one mask with little more work than one.
/// </summary>
/// <remarks>
/// The second argument of <see cref="Equals"/> is always a value from <see cref="Create"/>, so only its first vector is
/// read. The JIT then keeps one register for each such value instead of four.
/// </remarks>
internal readonly struct Vector128QuadLanes : ISimdLanes<Vector128Quad>
{
    public static int Count => 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128Quad Create(byte value)
    {
        var v = Vector128.Create(value);
        return new Vector128Quad(v, v, v, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128Quad LoadBytes(ref byte source) => new(
        Vector128.LoadUnsafe(ref source),
        Vector128.LoadUnsafe(ref source, 16),
        Vector128.LoadUnsafe(ref source, 32),
        Vector128.LoadUnsafe(ref source, 48));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128Quad LoadChars(ref short source) => new(
        Vector128Lanes.LoadChars(ref source),
        Vector128Lanes.LoadChars(ref Unsafe.Add(ref source, 16)),
        Vector128Lanes.LoadChars(ref Unsafe.Add(ref source, 32)),
        Vector128Lanes.LoadChars(ref Unsafe.Add(ref source, 48)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128Quad Equals(Vector128Quad left, Vector128Quad right) => new(
        Vector128.Equals(left.A, right.A),
        Vector128.Equals(left.B, right.A),
        Vector128.Equals(left.C, right.A),
        Vector128.Equals(left.D, right.A));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128Quad Or(Vector128Quad left, Vector128Quad right) =>
        new(left.A | right.A, left.B | right.B, left.C | right.C, left.D | right.D);

    /// <summary>The mask of a comparison result, whose bytes are all zeros or all ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Mask(Vector128Quad vector)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            var bits = Vector128.Create(0x8040201008040201).AsByte();
            var low = AdvSimd.Arm64.AddPairwise(vector.A & bits, vector.B & bits);
            var high = AdvSimd.Arm64.AddPairwise(vector.C & bits, vector.D & bits);
            var all = AdvSimd.Arm64.AddPairwise(low, high);
            return AdvSimd.Arm64.AddPairwise(all, all).AsUInt64().ToScalar();
        }

        return vector.A.ExtractMostSignificantBits()
            | ((ulong)vector.B.ExtractMostSignificantBits() << 16)
            | ((ulong)vector.C.ExtractMostSignificantBits() << 32)
            | ((ulong)vector.D.ExtractMostSignificantBits() << 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong MaskEither(Vector128Quad vector, Vector128Quad first, Vector128Quad second) =>
        Mask(Or(Equals(vector, first), Equals(vector, second)));
}
