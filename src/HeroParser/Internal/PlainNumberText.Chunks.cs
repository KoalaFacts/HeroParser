using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.Internal;

/// <content>Writes the eight digits of a value below 100,000,000. Each method touches eight characters.</content>
internal readonly partial struct PlainNumberText
{
    private const int LAST_DIGIT = 2 * (CHUNK - 1);

    // Read at offset n, it moves the bytes of a vector down by n.
    private static ReadOnlySpan<byte> MoveDown =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80
    ];

    /// <summary>Writes a value without the zeros before it and returns its length, which is at least one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteFirstChunk(ref char destination, uint value)
    {
        if (Ssse3.IsSupported)
        {
            var digits = ToCharacterDigits(value);
            // Two bits for each digit. The last digit counts even if it is zero.
            uint others = ~Vector128.Equals(digits, Vector128<ushort>.Zero).AsByte().ExtractMostSignificantBits() | (1u << LAST_DIGIT);
            int skippedBytes = BitOperations.TrailingZeroCount(others);
            Store(ref destination, digits, skippedBytes);
            return CHUNK - (skippedBytes >> 1);
        }

        ulong packed = ToDigits(value);
        int zeros = BitOperations.TrailingZeroCount(packed | (1ul << 56)) >> 3;
        Store(ref destination, packed >> (8 * zeros));
        return CHUNK - zeros;
    }

    /// <summary>Writes the digits after the first <paramref name="skip"/> ones, which must be zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteChunk(ref char destination, uint value, int skip)
    {
        if (Ssse3.IsSupported)
            Store(ref destination, ToCharacterDigits(value), 2 * skip);
        else
            Store(ref destination, ToDigits(value) >> (8 * skip));
    }

    /// <summary>Writes all digits and returns the number of digits up to the last one other than zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteChunkWithoutZeros(ref char destination, uint value)
    {
        if (Ssse3.IsSupported)
        {
            var digits = ToCharacterDigits(value);
            Store(ref destination, digits, 0);
            uint zeros = Vector128.Equals(digits, Vector128<ushort>.Zero).AsByte().ExtractMostSignificantBits();
            return (32 - BitOperations.LeadingZeroCount(~zeros & 0xFFFF)) >> 1;
        }

        ulong packed = ToDigits(value);
        Store(ref destination, packed);
        return CHUNK - (BitOperations.LeadingZeroCount(packed) >> 3);
    }

    /// <summary>Writes sixteen digits and returns the number of digits up to the last one other than zero.</summary>
    /// <remarks>Whether the second value is zero selects no path, because that differs from number to number.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteChunksWithoutZeros(ref char destination, uint first, uint second)
    {
        if (Ssse3.IsSupported)
        {
            var firstDigits = ToCharacterDigits(first);
            var secondDigits = ToCharacterDigits(second);
            Store(ref destination, firstDigits, 0);
            Store(ref Unsafe.Add(ref destination, CHUNK), secondDigits, 0);
            var digits = Sse2.PackUnsignedSaturate(firstDigits.AsInt16(), secondDigits.AsInt16());
            uint zeros = Vector128.Equals(digits, Vector128<byte>.Zero).ExtractMostSignificantBits();
            return 32 - BitOperations.LeadingZeroCount(~zeros & 0xFFFF);
        }

        ulong firstPacked = ToDigits(first);
        ulong secondPacked = ToDigits(second);
        Store(ref destination, firstPacked);
        Store(ref Unsafe.Add(ref destination, CHUNK), secondPacked);
        ulong last = secondPacked != 0 ? secondPacked : firstPacked;
        return (secondPacked != 0 ? 2 * CHUNK : CHUNK) - (BitOperations.LeadingZeroCount(last) >> 3);
    }

    /// <summary>The digits as 16-bit numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> ToCharacterDigits(uint value)
    {
        // Four copies of each half, divided by 1000, 100, 10 and 1. Each division is a multiplication and a shift.
        uint high = value / 10_000;
        ulong halves = (high | ((ulong)(value - (high * 10_000)) << 32)) << 2;
        var copies = Ssse3.Shuffle(Vector128.CreateScalarUnsafe(halves).AsByte(),
            Vector128.Create((byte)0, 1, 0, 1, 0, 1, 0, 1, 4, 5, 4, 5, 4, 5, 4, 5)).AsUInt16();
        var quotients = Sse2.MultiplyHigh(copies, Vector128.Create(8389, 5243, 13108, 32768, 8389, 5243, 13108, 32768));
        quotients = Sse2.MultiplyHigh(quotients, Vector128.Create(128, 2048, 8192, 32768, 128, 2048, 8192, 32768));
        // Each quotient less ten times the one before it is a digit.
        return quotients - (Vector128.ShiftLeft(quotients.AsUInt64(), 16).AsUInt16() * Vector128.Create((ushort)10));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ref char destination, Vector128<ushort> digits, int skippedBytes)
    {
        var control = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(MoveDown), (uint)skippedBytes);
        (Ssse3.Shuffle(digits.AsByte(), control).AsUInt16() + Vector128.Create((ushort)'0'))
            .StoreUnsafe(ref Unsafe.As<char, ushort>(ref destination));
    }

    /// <summary>The digits as bytes, the first one in the lowest byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ToDigits(uint value)
    {
        // Split into two fours, then four pairs, then eight digits. The factors divide by 100 and by 10.
        uint high = value / 10_000;
        ulong digits = high | ((ulong)(value - (high * 10_000)) << 32);
        ulong upper = ((digits * 10_486) >> 20) & 0x0000_007F_0000_007F;
        digits = upper | ((digits - (upper * 100)) << 16);
        upper = ((digits * 103) >> 10) & 0x000F_000F_000F_000F;
        return upper | ((digits - (upper * 10)) << 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ref char destination, ulong digits)
    {
        digits += 0x3030_3030_3030_3030;
        if (!BitConverter.IsLittleEndian)
            digits = BinaryPrimitives.ReverseEndianness(digits);
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(digits).AsByte())
            .StoreUnsafe(ref Unsafe.As<char, ushort>(ref destination));
    }
}
