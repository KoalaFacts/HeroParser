using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.Internal;

/// <content>
/// Reads a field inside a buffer from the 16 bytes that end with it, so its length selects a mask and not a path.
/// </content>
internal readonly partial struct PlainDigits
{
    /// <summary>The bytes that must be readable before a field for the methods that take a buffer and a start.</summary>
    internal const int LOOK_BEHIND = 2 * WIDTH;

    /// <summary>What <see cref="ReadPacked"/> returns for text that it doesn't read. Every number is less.</summary>
    internal const ulong NOT_PACKED = ulong.MaxValue;

    /// <summary>The place of the scale in a packed number. 16 digits need the 54 bits below.</summary>
    internal const int SCALE_PLACE = 54;

    /// <summary>The place of the sign in a packed number.</summary>
    internal const int SIGN_PLACE = 58;

    private const int WIDTH = 16;
    private const int LAST = WIDTH - 1;
    private const ulong WIDTH_VALUE = 10_000_000_000_000_000;

    private const int POINT_LESS_ZERO = '.' - '0' + 256;
    private const int NO_POINT = 1 << WIDTH;

    // Read at offset n: ones for the last n of 16 bytes.
    private static ReadOnlySpan<byte> LastBytes =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF
    ];

    // Row n moves the bytes before byte n over it. The last row leaves everything in place.
    private static ReadOnlySpan<byte> WithoutByte =>
    [
        0x80, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    ];

    private static bool HasVectors
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Sse41.IsSupported || AdvSimd.Arm64.IsSupported;
    }

    /// <summary>
    /// <see cref="ReadInteger(ref byte, int)"/> for a field that starts at least <see cref="LOOK_BEHIND"/> bytes into
    /// <paramref name="buffer"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ReadInteger(ref byte buffer, int start, int length)
    {
        ref byte source = ref Unsafe.Add(ref buffer, (nint)(uint)start);
        if ((uint)(length - 1) >= WIDTH || !HasVectors)
            return ReadLongInteger(ref source, length);

        long sign = 0;
        if (source == (byte)'-')
        {
            sign = -1;
            length--;
            source = ref Unsafe.Add(ref source, 1);
            if (length == 0)
                return NOT_AN_INTEGER;
        }

        if (!TryConvert(LoadDigits(ref source, length), out ulong magnitude))
            return NOT_AN_INTEGER;
        return ((long)magnitude ^ sign) - sign;
    }

    /// <summary>
    /// Reads a number of up to 16 characters into one register: the digits, then the scale at <see cref="SCALE_PLACE"/>
    /// and the sign at <see cref="SIGN_PLACE"/>. Returns <see cref="NOT_PACKED"/> for longer numbers, a negative zero and
    /// everything that isn't a number. The field must start at least <see cref="LOOK_BEHIND"/> bytes into
    /// <paramref name="buffer"/>.
    /// </summary>
    /// <remarks>Results that go through memory took as long as the digits themselves on some processors.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ReadPacked(ref byte buffer, int start, int length)
    {
        if ((uint)(length - 1) >= WIDTH || !HasVectors)
            return NOT_PACKED;

        ref byte source = ref Unsafe.Add(ref buffer, (nint)(uint)start);
        ulong sign = 0;
        if (source == (byte)'-')
        {
            sign = 1ul << SIGN_PLACE;
            source = ref Unsafe.Add(ref source, 1);
            length--;
        }

        if (!TryReadOneRegister(ref source, length, out ulong digits, out int scale) || (digits == 0 && sign != 0))
            return NOT_PACKED;
        return digits | sign | ((ulong)(uint)scale << SCALE_PLACE);
    }

    /// <summary>
    /// Reads a number for a field that starts at least <see cref="LOOK_BEHIND"/> bytes into <paramref name="buffer"/>.
    /// <see langword="false"/> means "not handled here", never "invalid".
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryRead(ref byte buffer, int start, int length, out ulong digits, out int scale, out bool negative)
    {
        ref byte source = ref Unsafe.Add(ref buffer, (nint)(uint)start);
        if ((uint)(length - 1) >= WIDTH || !HasVectors)
        {
            // Locals of their own: those that a call writes to stay in memory, also on the usual path.
            bool read = TryReadLongNumber(ref source, length, out ulong longDigits, out int longScale, out bool longNegative);
            digits = longDigits;
            scale = longScale;
            negative = longNegative;
            return read;
        }

        negative = source == (byte)'-';
        if (negative)
        {
            source = ref Unsafe.Add(ref source, 1);
            length--;
        }

        return TryReadOneRegister(ref source, length, out digits, out scale);
    }

    /// <summary>Reads up to 16 characters without a sign.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadOneRegister(ref byte source, int length, out ulong digits, out int scale)
    {
        if (AdvSimd.Arm64.IsSupported && length <= CHUNK)
        {
            // Moving values between general and vector registers takes longer there than eight digits in one register.
            digits = 0;
            scale = 0;
            return length > 0 && TryReadShort(
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.Subtract(ref Unsafe.Add(ref source, (nint)(uint)length), CHUNK)) &
                    (ulong.MaxValue << (64 - (8 * length))),
                length, out digits, out scale);
        }

        var characters = LoadDigits(ref source, length);
        int point = FindFirst(Vector128.Equals(characters, Vector128.Create((byte)POINT_LESS_ZERO)));
        characters = RemoveByte(characters, point);
        scale = point != WIDTH ? LAST - point : 0;
        return TryConvert(characters, out digits) && length > (point != WIDTH ? 1 : 0);
    }

    /// <summary>The same as <see cref="ReadInteger(ref byte, int, int)"/> for 17 to 19 digits, and without vectors.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadLongInteger(ref byte source, int length)
    {
        int sign = length > 0 && source == (byte)'-' ? 1 : 0;
        int count = length - sign;
        if (count is <= WIDTH or > MAX_DIGITS || !HasVectors)
            return ReadInteger(ref source, length);

        source = ref Unsafe.Add(ref source, sign);
        if (!TryConvert(LoadDigits(ref source, count - WIDTH), out ulong high) ||
            !TryConvert(LoadDigits(ref Unsafe.Add(ref source, count - WIDTH), WIDTH), out ulong low))
        {
            return NOT_AN_INTEGER;
        }

        ulong magnitude = (high * WIDTH_VALUE) + low;
        if (magnitude > long.MaxValue)
            return NOT_AN_INTEGER;
        return sign != 0 ? -(long)magnitude : (long)magnitude;
    }

    /// <summary>Reads a number of up to 19 digits in more than 16 characters, and any number without vectors.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadLongNumber(ref byte source, int length, out ulong digits, out int scale, out bool negative)
    {
        negative = length > 0 && source == (byte)'-';
        int count = length - (negative ? 1 : 0);
        if (count is <= WIDTH or > MAX_DIGITS + 1 || !HasVectors)
            return TryRead(ref source, length, out digits, out scale, out negative);

        source = ref Unsafe.Add(ref source, length - count);
        var high = LoadDigits(ref source, count - WIDTH);
        var low = LoadDigits(ref Unsafe.Add(ref source, count - WIDTH), WIDTH);
        var pointCharacter = Vector128.Create((byte)POINT_LESS_ZERO);
        uint points = Vector128.Equals(high, pointCharacter).ExtractMostSignificantBits() |
            (Vector128.Equals(low, pointCharacter).ExtractMostSignificantBits() << WIDTH);
        scale = 0;
        if (points != 0)
        {
            int point = BitOperations.TrailingZeroCount(points);
            scale = LOOK_BEHIND - 1 - point;
            if (point >= WIDTH)
            {
                // The last character before the low half moves into it.
                low = RemoveByte(low, point - WIDTH) | LastByteFirst(high);
                point = LAST;
            }

            high = RemoveByte(high, point);
        }

        if (!TryConvert(high, out ulong highValue) || !TryConvert(low, out digits) || highValue >= 1_000)
        {
            digits = 0;
            return false;
        }

        digits += highValue * WIDTH_VALUE;
        return true;
    }

    /// <summary>The index of the first byte that is set in a comparison result, or 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindFirst(Vector128<byte> matches)
    {
        if (AdvSimd.IsSupported)
        {
            // Four bits for each byte.
            var bits = AdvSimd.ShiftRightLogicalNarrowingLower(matches.AsUInt16(), 4);
            return BitOperations.TrailingZeroCount(bits.AsUInt64().ToScalar()) >> 2;
        }

        return BitOperations.TrailingZeroCount(matches.ExtractMostSignificantBits() | NO_POINT);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> RemoveByte(Vector128<byte> characters, int index)
    {
        var order = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(WithoutByte), (uint)(index * WIDTH));
        return AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(characters, order) : Ssse3.Shuffle(characters, order);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LastByteFirst(Vector128<byte> characters)
        => AdvSimd.IsSupported
            ? AdvSimd.ExtractVector128(characters, Vector128<byte>.Zero, LAST)
            : Sse2.ShiftRightLogical128BitLane(characters, LAST);

    /// <summary>The last characters of a field less '0', after zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadDigits(ref byte source, int length)
    {
        var chars = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref Unsafe.Add(ref source, (nint)(uint)length), WIDTH));
        return (chars - Vector128.Create((byte)'0')) &
            Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(LastBytes), (uint)length);
    }

    /// <summary>The value of 16 digits, unless one of them isn't a digit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConvert(Vector128<byte> digits, out ulong value)
    {
        value = 0;
        if (AdvSimd.Arm64.IsSupported)
            return TryConvertWithAdvSimd(digits, out value);

        if (Sse2.SubtractSaturate(digits, Vector128.Create((byte)9)) != Vector128<byte>.Zero)
            return false;

        // Neighbouring digits become pairs, pairs become fours and fours become eights.
        var pairs = Ssse3.MultiplyAddAdjacent(digits, Vector128.Create((short)0x010A).AsSByte());
        var fours = Sse2.MultiplyAddAdjacent(pairs, Vector128.Create(0x0001_0064).AsInt16());
        var eights = Sse2.MultiplyAddAdjacent(
            Sse41.PackUnsignedSaturate(fours, fours).AsInt16(), Vector128.Create(0x0001_2710).AsInt16());
        ulong halves = eights.AsUInt64().ToScalar();
        value = ((uint)halves * CHUNK_VALUE) + (halves >> 32);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConvertWithAdvSimd(Vector128<byte> digits, out ulong value)
    {
        value = 0;
        if (AdvSimd.Arm64.MaxAcross(digits).ToScalar() > 9)
            return false;

        // The low byte of each pair of digits becomes their value; only those bytes are kept.
        var sums = AdvSimd.ShiftRightLogicalAdd(
            AdvSimd.Multiply(digits, Vector128.Create((byte)10)).AsUInt16(), digits.AsUInt16(), 8).AsByte();
        var pairs = AdvSimd.Arm64.UnzipEven(sums, sums).GetLower();
        var products = AdvSimd.MultiplyWideningLower(pairs, Vector64.Create((ushort)0x0164).AsByte());
        var fours = AdvSimd.Arm64.AddPairwise(products, products).GetLower();
        var parts = AdvSimd.MultiplyWideningLower(fours, Vector64.Create(0x0001_2710u).AsUInt16());
        ulong halves = AdvSimd.Arm64.AddPairwise(parts, parts).AsUInt64().ToScalar();
        value = ((uint)halves * CHUNK_VALUE) + (halves >> 32);
        return true;
    }
}
