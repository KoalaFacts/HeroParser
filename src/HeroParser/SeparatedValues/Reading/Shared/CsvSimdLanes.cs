using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.SeparatedValues.Reading.Shared;

// ---------------------------------------------------------------------------------------------
// SIMD width adapters. Static abstract members on a struct type parameter compile to direct
// intrinsic calls, so ScanCore is written once and specialised per width by the JIT.
// ---------------------------------------------------------------------------------------------

internal interface ISimdLanes<TVec> where TVec : struct
{
    /// <summary>Elements per chunk: bytes for UTF-8, chars for UTF-16 (two half vectors packed).</summary>
    static abstract int Count { get; }
    static abstract TVec Create(byte value);
    static abstract TVec LoadBytes(ref byte source);
    /// <summary>
    /// Loads <see cref="Count"/> chars as two 16-bit vectors and packs them to one byte vector
    /// with unsigned saturation: chars >= 0x0100 saturate to 0xFF (AVX-512) or 0xFF/0x00 (AVX2);
    /// neither can equal an ASCII special (&lt; 0x80). AVX2's pack interleaves 64-bit lanes, so
    /// one permute restores source order; AVX-512 uses <c>vpmovuswb</c> in source order directly.
    /// </summary>
    static abstract TVec LoadChars(ref short source);
    static abstract TVec Equals(TVec left, TVec right);
    static abstract TVec Or(TVec left, TVec right);
    static abstract ulong Mask(TVec vector);
    /// <summary>Mask of the elements of <paramref name="vector"/> equal to <paramref name="first"/> or <paramref name="second"/>.</summary>
    static abstract ulong MaskEither(TVec vector, TVec first, TVec second);
}

internal readonly struct Avx512Lanes : ISimdLanes<Vector512<byte>>
{
    public static int Count => 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<byte> Create(byte value) => Vector512.Create(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<byte> LoadBytes(ref byte source) => Vector512.LoadUnsafe(ref source);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<byte> LoadChars(ref short source)
    {
        var packed = Avx512BW.PackUnsignedSaturate(Vector512.LoadUnsafe(ref source), Vector512.LoadUnsafe(ref Unsafe.Add(ref source, 32)));
        return Avx512F.PermuteVar8x64(packed.AsInt64(), Vector512.Create(0L, 2, 4, 6, 1, 3, 5, 7)).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<byte> Equals(Vector512<byte> left, Vector512<byte> right) => Vector512.Equals(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<byte> Or(Vector512<byte> left, Vector512<byte> right) => left | right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Mask(Vector512<byte> vector) => vector.ExtractMostSignificantBits();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong MaskEither(Vector512<byte> vector, Vector512<byte> first, Vector512<byte> second) =>
        // Comparisons yield mask registers here; combining them as vectors would convert back and forth.
        Mask(Equals(vector, first)) | Mask(Equals(vector, second));
}

internal readonly struct Avx2Lanes : ISimdLanes<Vector256<byte>>
{
    public static int Count => 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Create(byte value) => Vector256.Create(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> LoadBytes(ref byte source) => Vector256.LoadUnsafe(ref source);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> LoadChars(ref short source)
    {
        var lo = Vector256.LoadUnsafe(ref source);
        var hi = Vector256.LoadUnsafe(ref Unsafe.Add(ref source, 16));
        return Avx2.Permute4x64(Avx2.PackUnsignedSaturate(lo, hi).AsInt64(), 0b11_01_10_00).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Equals(Vector256<byte> left, Vector256<byte> right) => Vector256.Equals(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Or(Vector256<byte> left, Vector256<byte> right) => left | right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Mask(Vector256<byte> vector) => vector.ExtractMostSignificantBits();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong MaskEither(Vector256<byte> vector, Vector256<byte> first, Vector256<byte> second) =>
        Mask(Or(Equals(vector, first), Equals(vector, second)));
}

/// <summary>Two 256-bit vectors treated as one 64-element chunk on AVX2 hardware.</summary>
internal readonly struct Vector256Pair(Vector256<byte> lo, Vector256<byte> hi)
{
    internal readonly Vector256<byte> Lo = lo;
    internal readonly Vector256<byte> Hi = hi;
}

/// <summary>
/// AVX2 with 64-element chunks, used for the quoted policy: every per-chunk cost (mask extraction,
/// dispatch, CLMUL) is paid once per 64 elements, as on AVX-512, instead of twice. Not used for the
/// unquoted policy, whose 4-chunk block spills registers with pairs; see <see cref="CsvRowBatchScanner"/>.
/// </summary>
internal readonly struct Avx2PairLanes : ISimdLanes<Vector256Pair>
{
    public static int Count => 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256Pair Create(byte value)
    {
        var v = Vector256.Create(value);
        return new Vector256Pair(v, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256Pair LoadBytes(ref byte source) =>
        new(Vector256.LoadUnsafe(ref source), Vector256.LoadUnsafe(ref Unsafe.Add(ref source, 32)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256Pair LoadChars(ref short source) =>
        new(Avx2Lanes.LoadChars(ref source), Avx2Lanes.LoadChars(ref Unsafe.Add(ref source, 32)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256Pair Equals(Vector256Pair left, Vector256Pair right) =>
        new(Vector256.Equals(left.Lo, right.Lo), Vector256.Equals(left.Hi, right.Hi));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256Pair Or(Vector256Pair left, Vector256Pair right) =>
        new(left.Lo | right.Lo, left.Hi | right.Hi);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Mask(Vector256Pair vector) =>
        vector.Lo.ExtractMostSignificantBits() | ((ulong)vector.Hi.ExtractMostSignificantBits() << 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong MaskEither(Vector256Pair vector, Vector256Pair first, Vector256Pair second) =>
        Mask(Or(Equals(vector, first), Equals(vector, second)));
}

/// <summary>
/// Portable 128-bit SIMD lanes (16 elements per chunk), accelerating ARM64 AdvSimd, SSE2-only x64,
/// WebAssembly SIMD128, and any other target where <see cref="Vector128.IsHardwareAccelerated"/> is true.
/// </summary>
internal readonly struct Vector128Lanes : ISimdLanes<Vector128<byte>>
{
    public static int Count => 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Create(byte value) => Vector128.Create(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> LoadBytes(ref byte source) => Vector128.LoadUnsafe(ref source);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> LoadChars(ref short source)
    {
        if (Sse2.IsSupported)
        {
            var lo = Vector128.LoadUnsafe(ref source);
            var hi = Vector128.LoadUnsafe(ref Unsafe.Add(ref source, 8));
            return Sse2.PackUnsignedSaturate(lo, hi);
        }

        if (AdvSimd.IsSupported)
        {
            var lo = Vector128.LoadUnsafe(ref Unsafe.As<short, ushort>(ref source));
            var hi = Vector128.LoadUnsafe(ref Unsafe.Add(ref Unsafe.As<short, ushort>(ref source), 8));
            return AdvSimd.ExtractNarrowingSaturateUpper(
                AdvSimd.ExtractNarrowingSaturateLower(lo), hi);
        }

        var loU = Vector128.LoadUnsafe(ref Unsafe.As<short, ushort>(ref source));
        var hiU = Vector128.LoadUnsafe(ref Unsafe.Add(ref Unsafe.As<short, ushort>(ref source), 8));
        var max = Vector128.Create((ushort)0x00FF);
        return Vector128.Narrow(Vector128.Min(loU, max), Vector128.Min(hiU, max));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Equals(Vector128<byte> left, Vector128<byte> right) => Vector128.Equals(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Or(Vector128<byte> left, Vector128<byte> right) => left | right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Mask(Vector128<byte> vector) => vector.ExtractMostSignificantBits();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong MaskEither(Vector128<byte> vector, Vector128<byte> first, Vector128<byte> second) =>
        Mask(Or(Equals(vector, first), Equals(vector, second)));
}
