using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HeroParser.Internal;

/// <summary>
/// Reads and writes decimals that have only digits, an optional leading minus and an optional decimal point, such as
/// <c>-1234.50</c>, without the general number parser and formatter.
/// </summary>
/// <remarks>
/// A <see langword="false"/> result means "not handled here", never "invalid": callers must fall back to the framework,
/// which then decides. A <see langword="true"/> result equals what the framework would have produced for the same
/// provider with <see cref="NumberStyles.Number"/> or without a format, including the number of decimal places.
/// </remarks>
internal readonly ref struct PlainDecimal(IFormatProvider? provider)
{
    // Any value of 19 digits fits in 64 bits.
    private const int MAX_LENGTH = 19;
    private const int SCALE_SHIFT = 16;

    // An array, because .NET 8 can allocate on each use of a span over constants that are not bytes.
    private static readonly ulong[] powersOfTen =
    [
        0, 10, 100, 1_000, 10_000, 100_000, 1_000_000, 10_000_000, 100_000_000, 1_000_000_000, 10_000_000_000,
        100_000_000_000, 1_000_000_000_000, 10_000_000_000_000, 100_000_000_000_000, 1_000_000_000_000_000,
        10_000_000_000_000_000, 100_000_000_000_000_000, 1_000_000_000_000_000_000, 10_000_000_000_000_000_000
    ];

    private readonly NumberFormatInfo info = NumberFormatInfo.GetInstance(provider);

    /// <summary>Parses UTF-8 or UTF-16 text.</summary>
    internal bool TryParse<TChar>(ReadOnlySpan<TChar> text, out decimal result)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        result = default;
        if (typeof(TChar) == typeof(byte) && info.NegativeSign is "-" && info.NumberDecimalSeparator is "." &&
            PlainDigits.TryRead(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TChar, byte>(ref MemoryMarshal.GetReference(text)), text.Length), out ulong plainDigits, out int plainScale, out bool plainNegative))
        {
            // The framework decides about the sign of zero.
            result = Create(plainDigits, plainNegative, plainScale);
            return plainDigits != 0 || !plainNegative;
        }

        bool negative = !text.IsEmpty && uint.CreateTruncating(text[0]) == '-';
        if (negative)
        {
            if (info.NegativeSign is not "-")
                return false;
            text = text[1..];
        }

        if (text.IsEmpty || text.Length > MAX_LENGTH)
            return false;

        ulong digits = 0;
        int pointIndex = -1;
        for (int i = 0; i < text.Length; i++)
        {
            uint character = uint.CreateTruncating(text[i]);
            uint digit = character - '0';
            if (digit <= 9)
            {
                digits = digits * 10 + digit;
            }
            else if (character == '.' && pointIndex < 0 && info.NumberDecimalSeparator is ".")
            {
                pointIndex = i;
            }
            else
            {
                return false;
            }
        }

        // A point without digits is invalid, and the framework decides about the sign of zero.
        if (digits == 0 && (negative || (pointIndex == 0 && text.Length == 1)))
            return false;

        int scale = pointIndex < 0 ? 0 : text.Length - pointIndex - 1;
        result = Create(digits, negative, scale);
        return true;
    }

    /// <summary>
    /// Parses UTF-8 text with the invariant culture, for a field that starts at least
    /// <see cref="PlainDigits.LOOK_BEHIND"/> bytes into <paramref name="buffer"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadInvariant(ref byte buffer, int start, int length, out decimal result)
    {
        ulong number = ReadPacked(ref buffer, start, length);
        if (number == PlainDigits.NOT_PACKED)
        {
            bool read = TryReadOther(ref buffer, start, length, out decimal other);
            result = other;
            return read;
        }

        // Built here from registers. A decimal that a call returns goes through memory, and not in one piece everywhere.
        result = new decimal(
            (int)number, (int)(number >> 32) & ((1 << (PlainDigits.SCALE_PLACE - 32)) - 1), 0,
            number >> PlainDigits.SIGN_PLACE != 0, (byte)((number >> PlainDigits.SCALE_PLACE) & 0xF));
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong ReadPacked(ref byte buffer, int start, int length) => PlainDigits.ReadPacked(ref buffer, start, length);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadOther(ref byte buffer, int start, int length, out decimal result)
    {
        if (!PlainDigits.TryRead(ref buffer, start, length, out ulong digits, out int scale, out bool negative) || (digits == 0 && negative))
        {
            result = default;
            return false;
        }

        result = Create(digits, negative, scale);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static decimal Create(ulong digits, bool negative, int scale)
    {
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated)
            return new decimal((int)digits, (int)(digits >> 32), 0, negative, (byte)scale);

        // The four words of a decimal in one register. The constructor stores them one by one, and copying the
        // result as a whole then waits for those stores, which took longer than reading the digits.
        ulong flags = ((uint)scale << SCALE_SHIFT) | (negative ? 0x8000_0000u : 0u);
        return Unsafe.BitCast<Vector128<ulong>, decimal>(Vector128.Create(flags, digits));
    }

    /// <summary>Writes a value as the framework does without a format.</summary>
    internal bool TryFormat(decimal value, Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;
        Span<int> bits = stackalloc int[4];
        _ = decimal.GetBits(value, bits);
        int scale = (bits[3] >> SCALE_SHIFT) & 0xFF;
        int digits = CountDigits((uint)bits[0] | ((ulong)(uint)bits[1] << 32));
        int length = scale == 0 ? digits : Math.Max(digits, scale + 1) + 1;
        if (bits[3] < 0)
            length++;

        if (length > destination.Length || !TryFormatAtEnd(value, destination[..length], out _))
            return false;

        charsWritten = length;
        return true;
    }

    private static int CountDigits(ulong value)
    {
        // 1233 / 4096 is just above log10(2), so this is the number of digits or one less.
        int estimate = ((BitOperations.Log2(value | 1) + 1) * 1233) >> 12;
        return value >= powersOfTen[estimate] ? estimate + 1 : estimate;
    }

    /// <summary>
    /// Writes a value as the framework does without a format, at the end of <paramref name="destination"/>.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="destination">The characters to write into. The value does not touch those before its start.</param>
    /// <param name="start">The index of the first character of the value.</param>
    internal bool TryFormatAtEnd(decimal value, Span<char> destination, out int start)
    {
        start = destination.Length;
        Span<int> bits = stackalloc int[4];
        _ = decimal.GetBits(value, bits);
        ulong digits = (uint)bits[0] | ((ulong)(uint)bits[1] << 32);
        bool negative = bits[3] < 0;
        int scale = (bits[3] >> SCALE_SHIFT) & 0xFF;
        if (bits[2] != 0 ||
            (negative && (digits == 0 || info.NegativeSign is not "-")) ||
            (scale > 0 && info.NumberDecimalSeparator is not "."))
        {
            return false;
        }

        int position = destination.Length;
        if (scale > 0)
        {
            // The value needs a digit before the point: 5 with two decimal places is 0.05.
            if (position < scale + 2)
                return false;

            digits = WriteDigits(digits, destination.Slice(position - scale, scale));
            position -= scale + 1;
            destination[position] = '.';
        }

        do
        {
            if (position == 0)
                return false;
            ulong rest = digits / 10;
            destination[--position] = (char)('0' + (uint)(digits - rest * 10));
            digits = rest;
        }
        while (digits != 0);

        if (negative)
        {
            if (position == 0)
                return false;
            destination[--position] = '-';
        }

        start = position;
        return true;
    }

    // Fills the span with the lowest digits and returns the rest.
    private static ulong WriteDigits(ulong digits, Span<char> destination)
    {
        for (int i = destination.Length - 1; i >= 0; i--)
        {
            ulong rest = digits / 10;
            destination[i] = (char)('0' + (uint)(digits - rest * 10));
            digits = rest;
        }

        return digits;
    }
}
