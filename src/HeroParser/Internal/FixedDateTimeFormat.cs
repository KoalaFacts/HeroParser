using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace HeroParser.Internal;

/// <summary>
/// Reads and writes dates whose custom format has only fixed-width numeric parts, such as
/// <c>yyyy-MM-dd</c> or <c>dd/MM/yyyy HH:mm:ss</c>, without the general date parser.
/// </summary>
/// <remarks>
/// A <see langword="false"/> result means "not handled here", never "invalid": callers must fall back to
/// the framework parser or formatter, which then decides. A <see langword="true"/> result equals what the
/// framework would have produced for the same format, provider, and <see cref="DateTimeStyles.None"/>.
/// </remarks>
internal readonly ref struct FixedDateTimeFormat(ReadOnlySpan<char> format, IFormatProvider? provider)
{
    private const int DATE_PARTS = YEAR | MONTH | DAY;
    private const int YEAR = 1;
    private const int MONTH = 2;
    private const int DAY = 4;
    private const int HOUR = 8;
    private const int MINUTE = 16;
    private const int SECOND = 32;
    internal const string ISO_DATE = "yyyy-MM-dd";

    private readonly ReadOnlySpan<char> format = format;
    private readonly DateTimeFormatInfo info = DateTimeFormatInfo.GetInstance(provider);

    /// <summary>Parses UTF-8 or UTF-16 text that has exactly the shape of the format.</summary>
    internal bool TryParse<TChar>(ReadOnlySpan<TChar> text, out DateTime result)
        where TChar : unmanaged, IBinaryInteger<TChar>
        => TryParse(text, DATE_PARTS | HOUR | MINUTE | SECOND, out result);

    /// <summary>Parses text whose format has no time part.</summary>
    internal bool TryParse<TChar>(ReadOnlySpan<TChar> text, out DateOnly result)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        bool parsed = TryParse(text, DATE_PARTS, out DateTime date);
        result = DateOnly.FromDateTime(date);
        return parsed;
    }

    private bool TryParse<TChar>(ReadOnlySpan<TChar> text, int allowedParts, out DateTime result)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        result = default;
        // Every supported part is as wide as its specifier, so matching text is as long as the format.
        // One-character formats are standard formats.
        if (text.Length != format.Length || format.Length < 2 || info.Calendar is not GregorianCalendar)
            return false;

        if (format is ISO_DATE)
            return TryParseIsoDate(text, out result);

        int year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0;
        int seen = 0;
        for (int i = 0; i < format.Length;)
        {
            char specifier = format[i];
            int part = PartOf(specifier);
            if (part == 0)
            {
                if (!IsLiteral(specifier) || uint.CreateTruncating(text[i]) != specifier)
                    return false;
                i++;
                continue;
            }

            int width = RunLength(i);
            if ((part & allowedParts & ~seen) == 0 || width != (part == YEAR ? 4 : 2))
                return false;
            seen |= part;

            int value = 0;
            for (int end = i + width; i < end; i++)
            {
                uint digit = uint.CreateTruncating(text[i]) - '0';
                if (digit > 9)
                    return false;
                value = value * 10 + (int)digit;
            }

            switch (part)
            {
                case YEAR: year = value; break;
                case MONTH: month = value; break;
                case DAY: day = value; break;
                case HOUR: hour = value; break;
                case MINUTE: minute = value; break;
                default: second = value; break;
            }
        }

        if ((seen & DATE_PARTS) != DATE_PARTS ||
            year == 0 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) ||
            hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        result = new DateTime(year, month, day, hour, minute, second);
        return true;
    }

    /// <summary>
    /// Reads a date such as <c>2026-12-31</c> from two registers, or returns the default value when the text is
    /// anything else, or the first day of the calendar.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static DateTime ReadIsoDate(ref byte source, int length)
    {
        if (length != ISO_DATE.Length || !BitConverter.IsLittleEndian)
            return default;

        // The digits less '0' and the dashes less '-' in the places of yyyy-MM- and dd.
        ulong first = Unsafe.ReadUnaligned<ulong>(ref source) ^ 0x2D30_302D_3030_3030;
        uint last = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref source, sizeof(ulong))) ^ 0x3030u;
        ulong invalid = (first | (first + 0x7F76_767F_7676_7676)) & 0x8080_8080_8080_8080;
        if ((invalid | ((last | (last + 0x7676)) & 0x8080)) != 0)
            return default;

        // Neighbouring digits become pairs.
        first = (first * 10) + (first >> 8);
        int year = (int)(((first & 0x7F) * 100) + ((first >> 16) & 0x7F));
        int month = (int)(first >> 40) & 0x7F;
        int day = (int)(((last & 0xF) * 10) + (last >> 8));
        if (year == 0 || (uint)(month - 1) > 11 || day == 0 || (day > 28 && day > DateTime.DaysInMonth(year, month)))
            return default;

        return new DateTime(year, month, day);
    }

    // By far the most common format, so it skips the walk over the format. The caller checks the length.
    private static bool TryParseIsoDate<TChar>(ReadOnlySpan<TChar> text, out DateTime result)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        result = default;
        uint invalid = (uint.CreateTruncating(text[7]) ^ '-') | (uint.CreateTruncating(text[4]) ^ '-');
        uint day = Digit(text[8], ref invalid) * 10 + Digit(text[9], ref invalid);
        uint month = Digit(text[5], ref invalid) * 10 + Digit(text[6], ref invalid);
        uint year = Digit(text[0], ref invalid) * 1000 + Digit(text[1], ref invalid) * 100 +
            Digit(text[2], ref invalid) * 10 + Digit(text[3], ref invalid);
        if (invalid != 0 || year == 0 || month - 1 > 11 || day == 0 ||
            (day > 28 && day > DateTime.DaysInMonth((int)year, (int)month)))
        {
            return false;
        }

        result = new DateTime((int)year, (int)month, (int)day);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Digit<TChar>(TChar value, ref uint invalid)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        uint digit = uint.CreateTruncating(value) - '0';
        invalid |= digit > 9 ? 1u : 0u;
        return digit;
    }

    /// <summary>Writes a date and time in the format.</summary>
    internal bool TryFormat(DateTime value, Span<char> destination, out int charsWritten)
        => TryFormat(value, DATE_PARTS | HOUR | MINUTE | SECOND, destination, out charsWritten);

    /// <summary>Writes a date in the format, if the format has no time part.</summary>
    internal bool TryFormat(DateOnly value, Span<char> destination, out int charsWritten)
        => TryFormat(value.ToDateTime(TimeOnly.MinValue), DATE_PARTS, destination, out charsWritten);

    private bool TryFormat(DateTime value, int allowedParts, Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;
        if (destination.Length < format.Length || format.Length < 2 || info.Calendar is not GregorianCalendar)
            return false;

        value.Deconstruct(out DateOnly date, out _);
        var (year, month, day) = date;
        if (format is ISO_DATE)
        {
            // By far the most common format, so it skips the walk over the format.
            WriteTwoDigits(day, destination[8..]);
            destination[7] = '-';
            WriteTwoDigits(month, destination[5..]);
            destination[4] = '-';
            WriteTwoDigits(year % 100, destination[2..]);
            WriteTwoDigits(year / 100, destination);
            charsWritten = ISO_DATE.Length;
            return true;
        }

        for (int i = 0; i < format.Length;)
        {
            char specifier = format[i];
            int part = PartOf(specifier);
            if (part == 0)
            {
                if (!IsLiteral(specifier))
                    return false;
                destination[i++] = specifier;
                continue;
            }

            int width = RunLength(i);
            if ((part & allowedParts) == 0 || width != (part == YEAR ? 4 : 2))
                return false;

            if (part == YEAR)
            {
                WriteTwoDigits(year / 100, destination[i..]);
                WriteTwoDigits(year % 100, destination[(i + 2)..]);
            }
            else
            {
                WriteTwoDigits(part switch
                {
                    MONTH => month,
                    DAY => day,
                    HOUR => value.Hour,
                    MINUTE => value.Minute,
                    _ => value.Second
                }, destination[i..]);
            }
            i += width;
        }

        charsWritten = format.Length;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteTwoDigits(int value, Span<char> destination)
    {
        uint tens = (uint)value / 10;
        destination[1] = (char)('0' + (uint)value - tens * 10);
        destination[0] = (char)('0' + tens);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PartOf(char specifier) => specifier switch
    {
        'y' => YEAR,
        'M' => MONTH,
        'd' => DAY,
        'H' => HOUR,
        'm' => MINUTE,
        's' => SECOND,
        _ => 0
    };

    // '/' and ':' stand for the culture's separators.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsLiteral(char specifier) => specifier switch
    {
        '-' or '.' or ' ' or 'T' => true,
        '/' => info.DateSeparator == "/",
        ':' => info.TimeSeparator == ":",
        _ => false
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RunLength(int start)
    {
        int end = start + 1;
        while (end < format.Length && format[end] == format[start])
            end++;
        return end - start;
    }
}
