using System.Buffers.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HeroParser.JsonLines.Reading.Binders;

public ref partial struct JsonlLineCursor
{
    // Any number with this many digits fits in a ulong.
    private const int MAX_EXACT_DIGITS = 19;

    // An integer up to 2^53 and a power of ten up to 10^22 are exact doubles, so one division rounds correctly.
    private const ulong MAX_EXACT_DOUBLE = 1UL << 53;
    private const ulong MAX_EXACT_SINGLE = 1UL << 24;

    private static ReadOnlySpan<double> DoublePowers =>
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19
    ];

    private static ReadOnlySpan<float> SinglePowers => [1e0f, 1e1f, 1e2f, 1e3f, 1e4f, 1e5f, 1e6f, 1e7f, 1e8f, 1e9f, 1e10f];

    /// <summary>Reads an integer of any built-in size.</summary>
    /// <typeparam name="TInteger">The integer type.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was an integer that fits.</returns>
    public bool TryReadInteger<TInteger>(out TInteger value)
        where TInteger : struct, IBinaryInteger<TInteger>, IMinMaxValue<TInteger>
    {
        value = default;
        SkipWhitespace();
        int i = position;
        bool negative = (uint)i < (uint)line.Length && line[i] == (byte)'-';
        if (negative)
            i++;

        int start = i;
        ulong magnitude = 0;
        if (TryLoadEight(i, out ulong text))
        {
            magnitude = ReadDigits(text, out int count);
            i += count;
        }
        if (i == start || i - start == sizeof(ulong))
        {
            // The line is too short for the load above, or the number is longer.
            while ((uint)i < (uint)line.Length && IsDigit(line[i]))
            {
                magnitude = (magnitude * 10) + (ulong)(line[i] - '0');
                i++;
            }
        }

        int digits = i - start;
        if (digits is 0 or > MAX_EXACT_DIGITS || (digits > 1 && line[start] == (byte)'0') || IsFractionOrExponent(i))
            return false;

        if (negative)
        {
            // The lowest value itself is left to the caller's fallback.
            if (TInteger.MinValue == TInteger.Zero || magnitude > ulong.CreateTruncating(TInteger.MaxValue))
                return false;
            value = TInteger.Zero - TInteger.CreateTruncating(magnitude);
        }
        else
        {
            if (magnitude > ulong.CreateTruncating(TInteger.MaxValue))
                return false;
            value = TInteger.CreateTruncating(magnitude);
        }
        position = i;
        return true;
    }

    /// <summary>Reads a decimal, keeping its scale.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was a number that fits.</returns>
    public bool TryReadDecimal(out decimal value)
    {
        value = default;
        if (!TryReadNumberBytes(out ReadOnlySpan<byte> bytes, out NumberShape shape))
            return false;

        if (shape.IsExact && shape.Mantissa != 0)
        {
            value = new decimal((int)shape.Mantissa, (int)(shape.Mantissa >> 32), 0, shape.IsNegative, (byte)shape.Scale);
            return true;
        }
        return Utf8Parser.TryParse(bytes, out value, out int consumed, shape.HasExponent ? 'e' : default)
            && consumed == bytes.Length;
    }

    /// <summary>Reads a double.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was a number.</returns>
    public bool TryReadDouble(out double value)
    {
        value = default;
        if (!TryReadNumberBytes(out ReadOnlySpan<byte> bytes, out NumberShape shape))
            return false;

        if (shape.IsExact && shape.Mantissa <= MAX_EXACT_DOUBLE)
        {
            value = shape.Mantissa / DoublePowers[shape.Scale];
            if (shape.IsNegative)
                value = -value;
            return true;
        }
        return Utf8Parser.TryParse(bytes, out value, out int consumed, shape.HasExponent ? 'e' : default)
            && consumed == bytes.Length;
    }

    /// <summary>Reads a float.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was a number.</returns>
    public bool TryReadSingle(out float value)
    {
        value = default;
        if (!TryReadNumberBytes(out ReadOnlySpan<byte> bytes, out NumberShape shape))
            return false;

        if (shape.IsExact && shape.Mantissa <= MAX_EXACT_SINGLE && shape.Scale < SinglePowers.Length)
        {
            value = shape.Mantissa / SinglePowers[shape.Scale];
            if (shape.IsNegative)
                value = -value;
            return true;
        }
        return Utf8Parser.TryParse(bytes, out value, out int consumed, shape.HasExponent ? 'e' : default)
            && consumed == bytes.Length;
    }

    /// <summary>Reads an ISO 8601 date and time.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was a date that <see cref="Utf8JsonReader.GetDateTime"/> accepts.</returns>
    public bool TryReadDateTime(out DateTime value)
    {
        value = default;
        if (!TryReadStringBytes(out ReadOnlySpan<byte> bytes, out bool hasEscapes, out bool isAscii) || hasEscapes || !isAscii)
            return false;

        // yyyy-MM-ddTHH:mm:ss, optionally with Z. Other forms take the general path.
        if (bytes.Length is 19 or 20 && bytes[4] == (byte)'-' && bytes[7] == (byte)'-' && bytes[10] == (byte)'T'
            && bytes[13] == (byte)':' && bytes[16] == (byte)':' && (bytes.Length == 19 || bytes[19] == (byte)'Z'))
        {
            uint year = (TwoDigits(bytes, 0) * 100) + TwoDigits(bytes, 2);
            uint month = TwoDigits(bytes, 5);
            uint day = TwoDigits(bytes, 8);
            uint hour = TwoDigits(bytes, 11);
            uint minute = TwoDigits(bytes, 14);
            uint second = TwoDigits(bytes, 17);
            if (year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && hour < 24 && minute < 60 && second < 60
                && (day <= 28 || day <= (uint)DateTime.DaysInMonth((int)year, (int)month)))
            {
                value = new DateTime((int)year, (int)month, (int)day, (int)hour, (int)minute, (int)second,
                    bytes.Length == 20 ? DateTimeKind.Utc : DateTimeKind.Unspecified);
                return true;
            }
            return false;
        }
        return TryCreateStringReader(bytes, out Utf8JsonReader reader) && reader.TryGetDateTime(out value);
    }

    /// <summary>Reads an ISO 8601 date and time with an offset.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was a date that <see cref="Utf8JsonReader.GetDateTimeOffset"/> accepts.</returns>
    public bool TryReadDateTimeOffset(out DateTimeOffset value)
    {
        value = default;
        return TryReadStringBytes(out ReadOnlySpan<byte> bytes, out bool hasEscapes, out bool isAscii) && !hasEscapes && isAscii
            && TryCreateStringReader(bytes, out Utf8JsonReader reader) && reader.TryGetDateTimeOffset(out value);
    }

    /// <summary>Reads a GUID in the hyphenated format.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was such a GUID.</returns>
    public bool TryReadGuid(out Guid value)
    {
        value = default;
        return TryReadStringBytes(out ReadOnlySpan<byte> bytes, out bool hasEscapes, out bool isAscii) && !hasEscapes && isAscii
            && bytes.Length == 36 && Utf8Parser.TryParse(bytes, out value, out int consumed, 'D') && consumed == 36;
    }

    /// <summary>Reads a date in the form the serializer writes.</summary>
    internal bool TryReadDateOnly(out DateOnly value)
    {
        value = default;
        if (!TryReadPlainText(out ReadOnlySpan<byte> bytes) || bytes.Length != 10 || bytes[4] != (byte)'-' || bytes[7] != (byte)'-')
            return false;
        uint year = (TwoDigits(bytes, 0) * 100) + TwoDigits(bytes, 2);
        uint month = TwoDigits(bytes, 5);
        uint day = TwoDigits(bytes, 8);
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > (uint)DateTime.DaysInMonth((int)year, (int)month))
            return false;
        value = new DateOnly((int)year, (int)month, (int)day);
        return true;
    }

    /// <summary>Reads a time of day in the forms the serializer writes.</summary>
    internal bool TryReadTimeOnly(out TimeOnly value)
    {
        value = default;
        if (!TryReadPlainText(out ReadOnlySpan<byte> bytes) || bytes.Length is not (8 or 16) || !IsDigit(bytes[0]) || bytes[2] != (byte)':' || bytes[5] != (byte)':'
            || !TryParseTime(bytes, out TimeSpan time) || time.Ticks > TimeOnly.MaxValue.Ticks)
        {
            return false;
        }
        value = new TimeOnly(time.Ticks);
        return true;
    }

    /// <summary>Reads a time interval in the constant format.</summary>
    internal bool TryReadTimeSpan(out TimeSpan value)
    {
        value = default;
        return TryReadPlainText(out ReadOnlySpan<byte> bytes) && bytes.Length is >= 8 and <= 26 && TryParseTime(bytes, out value);
    }

    private static bool TryParseTime(ReadOnlySpan<byte> bytes, out TimeSpan value)
    {
        value = default;
        return (IsDigit(bytes[0]) || bytes[0] == (byte)'-')
            && Utf8Parser.TryParse(bytes, out value, out int consumed, 'c') && consumed == bytes.Length;
    }

    private static bool TryCreateStringReader(ReadOnlySpan<byte> bytes, out Utf8JsonReader reader)
    {
        reader = new Utf8JsonReader(IncludeQuotes(bytes));
        return reader.Read();
    }

    /// <summary>Returns a value below 100, or a larger number when either byte is not a digit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint TwoDigits(ReadOnlySpan<byte> bytes, int index)
    {
        uint tens = (uint)(bytes[index] - '0');
        uint ones = (uint)(bytes[index + 1] - '0');
        return tens > 9 || ones > 9 ? 1_000_000 : (tens * 10) + ones;
    }

    /// <summary>Loads the next eight bytes, the first one lowest. After the end of the line come zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool TryLoadEight(int index, out ulong bytes)
    {
        int rest = line.Length - index;
        if (!BitConverter.IsLittleEndian || line.Length < sizeof(ulong) || rest <= 0)
        {
            bytes = 0;
            return false;
        }

        ref byte first = ref MemoryMarshal.GetReference(line);
        bytes = rest >= sizeof(ulong)
            ? Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, index))
            : Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, line.Length - sizeof(ulong))) >> ((sizeof(ulong) - rest) * 8);
        return true;
    }

    /// <summary>Reads the digits at the start of eight bytes without a loop, whose end would be hard to predict.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadDigits(ulong text, out int count)
    {
        // Digits turn into 0 to 9. The highest bit marks all other bytes, reliably up to the first of them.
        ulong digits = text ^ 0x3030303030303030;
        ulong others = ((digits + 0x7676767676767676) | digits) & 0x8080808080808080;
        count = BitOperations.TrailingZeroCount(others) >> 3;
        if (count == 0)
            return 0;

        // Zeros in front make it a number of eight digits. Each step joins neighbors into pairs.
        digits <<= 64 - (count * 8);
        digits = (digits * 10) + (digits >> 8);
        digits = ((digits & 0x00FF00FF00FF00FF) * 100) + ((digits >> 16) & 0x00FF00FF00FF00FF);
        return (((digits & 0x0000FFFF0000FFFF) * 10_000) + ((digits >> 32) & 0x0000FFFF)) & uint.MaxValue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool IsFractionOrExponent(int index)
        => (uint)index < (uint)line.Length && line[index] is (byte)'.' or (byte)'e' or (byte)'E';

    /// <summary>Reads a number that follows the JSON grammar.</summary>
    private bool TryReadNumberBytes(out ReadOnlySpan<byte> bytes, out NumberShape shape)
    {
        bytes = default;
        shape = default;
        SkipWhitespace();
        ReadOnlySpan<byte> rest = line[position..];
        int i = 0;
        bool negative = !rest.IsEmpty && rest[0] == (byte)'-';
        if (negative)
            i++;

        int integerStart = i;
        ulong mantissa = 0;
        while ((uint)i < (uint)rest.Length && IsDigit(rest[i]))
            mantissa = (mantissa * 10) + (ulong)(rest[i++] - '0');
        int digits = i - integerStart;
        if (digits == 0 || (digits > 1 && rest[integerStart] == (byte)'0'))
            return false;

        int scale = 0;
        if ((uint)i < (uint)rest.Length && rest[i] == (byte)'.')
        {
            int fractionStart = ++i;
            while ((uint)i < (uint)rest.Length && IsDigit(rest[i]))
                mantissa = (mantissa * 10) + (ulong)(rest[i++] - '0');
            scale = i - fractionStart;
            if (scale == 0)
                return false;
            digits += scale;
        }

        bool hasExponent = false;
        if ((uint)i < (uint)rest.Length && (rest[i] | 0x20) == 'e')
        {
            hasExponent = true;
            i++;
            if ((uint)i < (uint)rest.Length && rest[i] is (byte)'+' or (byte)'-')
                i++;
            int exponentStart = i;
            while ((uint)i < (uint)rest.Length && IsDigit(rest[i]))
                i++;
            if (i == exponentStart)
                return false;
        }

        bytes = rest[..i];
        shape = new NumberShape(mantissa, scale, negative, hasExponent, !hasExponent && digits <= MAX_EXACT_DIGITS);
        position += i;
        return true;
    }

    /// <summary>The digits of a number. <c>IsExact</c> means that the mantissa and scale describe it completely.</summary>
    private readonly record struct NumberShape(ulong Mantissa, int Scale, bool IsNegative, bool HasExponent, bool IsExact);
}
