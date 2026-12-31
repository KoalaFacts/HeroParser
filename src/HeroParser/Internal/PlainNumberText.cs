using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HeroParser.Internal;

/// <summary>
/// Writes numbers as the framework does with the invariant culture and no format, eight digits at a time.
/// </summary>
/// <remarks>
/// A loop over the digits ends at a different place for almost every number, and the processor cannot predict that.
/// These methods write a fixed number of characters instead and return how many of them count, so the destination
/// needs room for <see cref="MAX_LENGTH"/> characters, whatever the value.
/// </remarks>
internal readonly partial struct PlainNumberText
{
    /// <summary>The most characters that any of these methods touches.</summary>
    internal const int MAX_LENGTH = 48;

    /// <summary>What a method returns for a value that it leaves to the framework.</summary>
    internal const int NOT_WRITTEN = 0;

    private const int CHUNK = 8;
    private const ulong CHUNK_VALUE = 100_000_000;
    private const int MAX_SCALE = 19;
    private const int SCALE_SHIFT = 16;

    private static readonly ulong[] powersOfTen =
    [
        1, 10, 100, 1_000, 10_000, 100_000, 1_000_000, 10_000_000, 100_000_000, 1_000_000_000, 10_000_000_000,
        100_000_000_000, 1_000_000_000_000, 10_000_000_000_000, 100_000_000_000_000, 1_000_000_000_000_000,
        10_000_000_000_000_000, 100_000_000_000_000_000, 1_000_000_000_000_000_000, 10_000_000_000_000_000_000
    ];

    /// <summary>
    /// The fields of a decimal. On Windows a caller can store them one by one and pass their address. Reading any two of
    /// them together would then wait until both are stored, which takes longer than writing the digits.
    /// </summary>
    private readonly record struct DecimalParts(uint Flags, uint High, ulong Digits);

    /// <summary>Writes an integer and returns its length.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Write(ref char destination, long value)
    {
        // The sign is always written, and overwritten by the first digit of a positive number.
        destination = '-';
        long sign = value >> 63;
        nint start = (nint)(-sign);
        ulong magnitude = (ulong)((value ^ sign) - sign);
        ref char first = ref Unsafe.Add(ref destination, start);
        if (magnitude < CHUNK_VALUE)
            return (int)start + WriteFirstChunk(ref first, (uint)magnitude);

        return sign == 0 ? WriteDigits(ref destination, magnitude) : WriteLongNegative(ref destination, magnitude);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WriteLongNegative(ref char destination, ulong magnitude)
        => 1 + WriteDigits(ref Unsafe.Add(ref destination, 1), magnitude);

    /// <summary>Writes a decimal and returns its length, or <see cref="NOT_WRITTEN"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Write(ref char destination, decimal value)
    {
        if (!BitConverter.IsLittleEndian)
            return NOT_WRITTEN;

        var (flags, high, digits) = Unsafe.BitCast<decimal, DecimalParts>(value);
        int start = (int)(flags >> 31);
        int scale = (int)((flags >> SCALE_SHIFT) & 0xFF);
        if (high != 0 || scale > MAX_SCALE || (start != 0 && digits == 0))
            return NOT_WRITTEN;

        destination = '-';
        destination = ref Unsafe.Add(ref destination, start);
        if (scale == 0)
            return start + WriteDigits(ref destination, digits);

        ulong power = powersOfTen[scale];
        ulong whole = (digits | power) >> 32 == 0 ? (uint)digits / (uint)power : digits / power;
        int length = whole < CHUNK_VALUE ? WriteFirstChunk(ref destination, (uint)whole) : WriteDigits(ref destination, whole);
        Unsafe.Add(ref destination, length) = '.';
        WriteFraction(ref Unsafe.Add(ref destination, length + 1), digits - (whole * power), scale);
        return start + length + 1 + scale;
    }

    /// <summary>Writes an integer without a sign and returns its length.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WriteDigits(ref char destination, ulong value)
    {
        if (value < CHUNK_VALUE)
            return WriteFirstChunk(ref destination, (uint)value);

        ulong high = value / CHUNK_VALUE;
        int length = high < CHUNK_VALUE
            ? WriteFirstChunk(ref destination, (uint)high)
            : WriteDigits(ref destination, high);
        WriteChunk(ref Unsafe.Add(ref destination, length), (uint)(value - (high * CHUNK_VALUE)), skip: 0);
        return length + CHUNK;
    }

    /// <summary>Writes a fraction of <paramref name="scale"/> digits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteFraction(ref char destination, ulong fraction, int scale)
    {
        while (scale > CHUNK)
        {
            scale -= CHUNK;
            ulong power = powersOfTen[scale];
            ulong first = fraction / power;
            WriteChunk(ref destination, (uint)first, skip: 0);
            fraction -= first * power;
            destination = ref Unsafe.Add(ref destination, CHUNK);
        }

        WriteChunk(ref destination, (uint)fraction, CHUNK - scale);
    }

    /// <summary>Writes a fraction other than zero and returns its length without the zeros at its end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteFractionWithoutZeros(ref char destination, ulong fraction, int scale)
    {
        if (scale > 2 * CHUNK)
        {
            ulong power = powersOfTen[scale - (2 * CHUNK)];
            ulong first = fraction / power;
            uint rest = (uint)((fraction - (first * power)) * powersOfTen[(3 * CHUNK) - scale]);
            fraction = first;
            if (rest != 0)
            {
                WriteFraction(ref destination, first, 2 * CHUNK);
                return (2 * CHUNK) + WriteChunkWithoutZeros(ref Unsafe.Add(ref destination, 2 * CHUNK), rest);
            }
        }
        else
        {
            fraction *= powersOfTen[(2 * CHUNK) - scale];
        }

        ulong high = fraction / CHUNK_VALUE;
        return WriteChunksWithoutZeros(ref destination, (uint)high, (uint)(fraction - (high * CHUNK_VALUE)));
    }
}
