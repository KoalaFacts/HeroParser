using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.Internal;

/// <summary>
/// Reads numbers written with only digits, an optional leading minus and an optional decimal point. Their value is
/// the digits divided by ten to the power of the scale.
/// </summary>
/// <remarks>
/// Reads eight digits at a time from registers. A loop over the characters ends at a different place for almost every
/// field, and the processor cannot predict that.
/// </remarks>
internal readonly partial struct PlainDigits
{
    /// <summary>What <see cref="ReadInteger(ref byte, int)"/> returns for text that it leaves to the framework.</summary>
    internal const long NOT_AN_INTEGER = long.MinValue;

    private const int CHUNK = 8;
    private const ulong CHUNK_VALUE = 100_000_000;
    private const int MAX_DIGITS = 19;
    private const ulong MAX_EXACT_DOUBLE = 1ul << 53;
    private const int MAX_EXACT_DOUBLE_SCALE = 15;
    private const uint MAX_EXACT_SINGLE = 1u << 24;
    private const int MAX_EXACT_SINGLE_SCALE = 10;

    private static readonly double[] powersOfTen =
        [1, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15];

    // The first 128 bits of 5^-scale, high half first, for scales 0 to 19 (Eisel and Lemire's table).
    private static readonly ulong[] negativePowersOfFive =
    [
        0x8000000000000000, 0x0000000000000000,
        0xCCCCCCCCCCCCCCCC, 0xCCCCCCCCCCCCCCCD,
        0xA3D70A3D70A3D70A, 0x3D70A3D70A3D70A4,
        0x83126E978D4FDF3B, 0x645A1CAC083126EA,
        0xD1B71758E219652B, 0xD3C36113404EA4A9,
        0xA7C5AC471B478423, 0x0FCF80DC33721D54,
        0x8637BD05AF6C69B5, 0xA63F9A49C2C1B110,
        0xD6BF94D5E57A42BC, 0x3D32907604691B4D,
        0xABCC77118461CEFC, 0xFDC20D2B36BA7C3E,
        0x89705F4136B4A597, 0x31680A88F8953031,
        0xDBE6FECEBDEDD5BE, 0xB573440E5A884D1C,
        0xAFEBFF0BCB24AAFE, 0xF78F69A51539D749,
        0x8CBCCC096F5088CB, 0xF93F87B7442E45D4,
        0xE12E13424BB40E13, 0x2865A5F206B06FBA,
        0xB424DC35095CD80F, 0x538484C19EF38C95,
        0x901D7CF73AB0ACD9, 0x0F9D37014BF60A11,
        0xE69594BEC44DE15B, 0x4C2EBE687989A9B4,
        0xB877AA3236A4B449, 0x09BEFEB9FAD487C3,
        0x9392EE8E921D5D07, 0x3AFF322E62439FD0,
        0xEC1E4A7DB69561A5, 0x2B31E9E3D06C32E6
    ];

    /// <summary>Reads up to 16 digits without sign or point.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadInteger(ref byte source, int length, out ulong value)
    {
        value = 0;
        if (!BitConverter.IsLittleEndian || length is 0 or > 2 * CHUNK)
            return false;

        if (length <= CHUNK)
            return TryConvert(Load(ref source, length), length, out value);

        if (!TryConvert(Load(ref source, length - CHUNK), length - CHUNK, out ulong high) ||
            !TryConvert(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, length - CHUNK)), CHUNK, out value))
        {
            return false;
        }

        value += high * CHUNK_VALUE;
        return true;
    }

    /// <summary>
    /// Reads a minus and up to 16 digits, or returns <see cref="NOT_AN_INTEGER"/> when the text is anything else.
    /// </summary>
    /// <remarks>
    /// A call of its own with everything in registers: inlined for every column, the code and the stack frame of a
    /// generated binder grew so much that they took longer than the digits.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static long ReadInteger(ref byte source, int length)
    {
        bool negative = length > 0 && source == (byte)'-';
        if (negative)
        {
            source = ref Unsafe.Add(ref source, 1);
            length--;
        }

        if (!TryReadInteger(ref source, length, out ulong magnitude))
            return NOT_AN_INTEGER;
        return negative ? -(long)magnitude : (long)magnitude;
    }

    /// <summary>Reads a number as a double, or returns NaN when the text is anything else.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static double ReadDouble(ref byte source, int length)
        => TryRead(ref source, length, out ulong digits, out int scale, out bool negative) &&
            TryToDouble(digits, scale, negative, out double value) ? value : double.NaN;

    /// <summary>
    /// Reads a number as a double, or returns NaN when the text is anything else, for a field that starts at least
    /// <see cref="LOOK_BEHIND"/> bytes into <paramref name="buffer"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static double ReadDouble(ref byte buffer, int start, int length)
    {
        ulong number = ReadPacked(ref buffer, start, length);
        ulong digits = number & ((1ul << SCALE_PLACE) - 1);
        if (digits > MAX_EXACT_DOUBLE) // also when the number isn't packed
            return ReadLongDouble(ref Unsafe.Add(ref buffer, (nint)(uint)start), length);

        // Both are exact, so the division rounds once and gives the nearest value.
        double value = digits / powersOfTen[(int)(number >> SCALE_PLACE) & 0xF];
        return number >> SIGN_PLACE != 0 ? -value : value;
    }

    /// <summary>
    /// <see cref="ReadDouble(ref byte, int)"/> that also uses vectors, for a field after <see cref="LOOK_BEHIND"/> bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double ReadLongDouble(ref byte source, int length)
    {
        bool negative = length > 0 && source == (byte)'-';
        int count = length - (negative ? 1 : 0);
        if (count is <= WIDTH or > MAX_DIGITS + 1 || !HasVectors)
            return ReadDouble(ref source, length);

        return TryReadTwoRegisters(ref Unsafe.Add(ref source, length - count), count, out ulong digits, out int scale) &&
            TryToDouble(digits, scale, negative, out double value) ? value : double.NaN;
    }

    /// <summary>
    /// Reads a number with at most 19 digits. <see langword="false"/> means "not handled here", never "invalid".
    /// </summary>
    /// <remarks>The parts are separate because reading a struct as a whole waits for the stores of its fields.</remarks>
    internal static bool TryRead(ReadOnlySpan<byte> text, out ulong digits, out int scale, out bool negative)
        => TryRead(ref MemoryMarshal.GetReference(text), text.Length, out digits, out scale, out negative);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRead(ref byte source, int length, out ulong digits, out int scale, out bool negative)
    {
        digits = 0;
        scale = 0;
        negative = length > 0 && source == (byte)'-';
        if (negative)
        {
            source = ref Unsafe.Add(ref source, 1);
            length--;
        }

        if (!BitConverter.IsLittleEndian || length <= 0)
            return false;

        return length <= CHUNK
            ? TryReadShort(Load(ref source, length), length, out digits, out scale)
            : TryReadLong(ref source, length, out digits, out scale);
    }

    /// <summary>Reads a number of one to eight characters, loaded as <see cref="Load"/> does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadShort(ulong chars, int length, out ulong digits, out int scale)
    {
        digits = 0;
        scale = 0;
        ulong points = chars ^ 0x2E2E2E2E2E2E2E2E;
        points = (points - 0x0101010101010101) & ~points & 0x8080808080808080;
        if (points != 0)
        {
            if (--length == 0)
                return false;

            // Move the digits before the point over it.
            int shift = BitOperations.TrailingZeroCount(points) & ~7;
            ulong before = (1ul << shift) - 1;
            chars = (chars & ~before & ~(0xFFul << shift)) | ((chars & before) << 8);
            scale = CHUNK - 1 - (shift >> 3);
        }

        return TryConvert(chars, length, out digits);
    }

    private static bool TryReadLong(ref byte source, int length, out ulong digits, out int scale)
    {
        scale = 0;
        int point = MemoryMarshal.CreateReadOnlySpan(ref source, length).IndexOf((byte)'.');
        if (point < 0)
            return TryReadInteger(ref source, length, out digits);

        digits = 0;
        scale = length - point - 1;
        ulong whole = 0;
        if (scale + point > MAX_DIGITS ||
            (point > 0 && !TryReadInteger(ref source, point, out whole)) ||
            !TryReadInteger(ref Unsafe.Add(ref source, point + 1), scale, out ulong fraction))
        {
            return false;
        }

        digits = fraction + (whole * PowerOfTen(scale));
        return true;
    }

    /// <summary>The nearest double. The framework decides about the sign of zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryToDouble(ulong digits, int scale, bool negative, out double value)
    {
        if (digits <= MAX_EXACT_DOUBLE && scale <= MAX_EXACT_DOUBLE_SCALE)
        {
            // Both are exact, so the division rounds once and gives the nearest value.
            value = digits / powersOfTen[scale];
            if (negative)
                value = -value;
            return digits != 0 || !negative;
        }

        value = digits == 0 ? 0 : RoundToDouble(digits, scale);
        if (negative)
            value = -value;
        return digits != 0;
    }

    /// <summary>The nearest single when it can be told from one division.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryToSingle(ulong digits, int scale, bool negative, out float value)
    {
        value = 0;
        if (digits > MAX_EXACT_SINGLE || scale > MAX_EXACT_SINGLE_SCALE || (digits == 0 && negative))
            return false;

        value = digits / (float)powersOfTen[scale];
        if (negative)
            value = -value;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PowerOfTen(int exponent)
        => exponent <= MAX_EXACT_DOUBLE_SCALE ? (ulong)powersOfTen[exponent] : (ulong)powersOfTen[MAX_EXACT_DOUBLE_SCALE] * (ulong)powersOfTen[exponent - MAX_EXACT_DOUBLE_SCALE];

    /// <summary>Loads one to eight characters, the last one in the highest byte and zeros below the first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load(ref byte source, int length)
    {
        ulong chars;
        if (length >= 4)
        {
            chars = Unsafe.ReadUnaligned<uint>(ref source) |
                ((ulong)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, length - 4)) << (8 * (length - 4)));
        }
        else
        {
            int middle = length >> 1;
            chars = source | ((ulong)Unsafe.Add(ref source, middle) << (8 * middle)) |
                ((ulong)Unsafe.Add(ref source, length - 1) << (8 * (length - 1)));
        }

        return chars << (64 - (8 * length));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConvert(ulong chars, int length, out ulong value)
    {
        ulong digits = (chars ^ 0x3030303030303030) & (ulong.MaxValue << (64 - (8 * length)));
        value = 0;
        if (((digits | (digits + 0x7676767676767676)) & 0x8080808080808080) != 0)
            return false;

        // Neighbouring digits become pairs, pairs become fours and fours become the value.
        digits = (digits * 10) + (digits >> 8);
        value = (((digits & 0x000000FF000000FF) * 0x000F424000000064) +
            (((digits >> 16) & 0x000000FF000000FF) * 0x0000271000000001)) >> 32;
        return true;
    }

    /// <summary>
    /// Lemire's "Number parsing at a gigabyte per second" for the scales above, where the 128-bit product always
    /// decides the rounding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double RoundToDouble(ulong digits, int scale)
    {
        int leadingZeros = BitOperations.LeadingZeroCount(digits);
        digits <<= leadingZeros;
        ulong high = MultiplyHigh(digits, negativePowersOfFive[2 * scale]);
        if ((high & 0x1FF) == 0x1FF)
            high = AddSmallerProduct(high, digits, scale);

        int upperBit = (int)(high >> 63);
        int shift = upperBit + 64 - 52 - 3;
        ulong mantissa = high >> shift;
        int exponent = ((217706 * -scale) >> 16) + 63 + upperBit - leadingZeros + 1023;
        if (scale <= 4 && (mantissa & 3) == 1 && mantissa << shift == high && IsExact(digits, scale))
            mantissa &= ~1ul; // exactly between two values: round to even

        mantissa = (mantissa + (mantissa & 1)) >> 1;
        if (mantissa >= 2ul << 52)
        {
            mantissa = 1ul << 52;
            exponent++;
        }

        return BitConverter.UInt64BitsToDouble((mantissa & ~(1ul << 52)) | ((ulong)exponent << 52));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong AddSmallerProduct(ulong high, ulong digits, int scale)
    {
        ulong low = digits * negativePowersOfFive[2 * scale];
        ulong carry = MultiplyHigh(digits, negativePowersOfFive[(2 * scale) + 1]);
        return low + carry < low ? high + 1 : high;
    }

    /// <summary>Whether the upper half of the product with a table entry lost nothing, for scales up to 4.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsExact(ulong digits, int scale)
        => scale != 0 ? digits % ((ulong)powersOfTen[scale] >> scale) == 0 : (digits & 1) == 0;

    /// <summary>The upper half of a product. <see cref="Math.BigMul(ulong, ulong, out ulong)"/> can put the lower half in memory.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong MultiplyHigh(ulong left, ulong right)
    {
        if (ArmBase.Arm64.IsSupported)
            return ArmBase.Arm64.MultiplyHigh(left, right);
        return Bmi2.X64.IsSupported ? Bmi2.X64.MultiplyNoFlags(left, right) : Math.BigMul(left, right, out _);
    }
}
