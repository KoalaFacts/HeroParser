using System.Globalization;
using System.Runtime.CompilerServices;
using HeroParser.Internal;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>Formats values for the CSV writers, with a shortcut for dates in common fixed-width formats.</summary>
internal readonly struct CsvValueFormatter(CultureInfo culture)
{
    private const string ISO_DATE = "yyyy-MM-dd";

    /// <summary>
    /// Formats a value whose text has only digits, minus signs and points. A <see langword="false"/> result means
    /// "not handled here".
    /// </summary>
    /// <remarks>The culture must use "-" as its negative sign.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryFormatPlain<T>(T value, string? format, Span<char> destination, out int charsWritten)
        where T : ISpanFormattable
    {
        if (typeof(T) == typeof(int) || typeof(T) == typeof(long))
        {
            if (format is null)
                return value.TryFormat(destination, out charsWritten, default, culture);
        }
        else if (typeof(T) == typeof(decimal))
        {
            if (format is null)
                return new PlainDecimal(culture).TryFormat((decimal)(object)value, destination, out charsWritten);
        }
        else if ((typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateOnly)) && format is ISO_DATE)
        {
            return typeof(T) == typeof(DateTime)
                ? new FixedDateTimeFormat(ISO_DATE, culture).TryFormat((DateTime)(object)value, destination, out charsWritten)
                : new FixedDateTimeFormat(ISO_DATE, culture).TryFormat((DateOnly)(object)value, destination, out charsWritten);
        }

        charsWritten = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryFormat<T>(T value, string? format, Span<char> destination, out int charsWritten)
        where T : ISpanFormattable
    {
        // The casts through object do not box: the JIT removes them for these exact types.
        if (format is not null)
        {
            if (typeof(T) == typeof(DateTime) &&
                new FixedDateTimeFormat(format, culture).TryFormat((DateTime)(object)value, destination, out charsWritten))
            {
                return true;
            }

            if (typeof(T) == typeof(DateOnly) &&
                new FixedDateTimeFormat(format, culture).TryFormat((DateOnly)(object)value, destination, out charsWritten))
            {
                return true;
            }
        }

        if (typeof(T) == typeof(decimal) &&
            format is null &&
            new PlainDecimal(culture).TryFormat((decimal)(object)value, destination, out charsWritten))
        {
            return true;
        }

        return value.TryFormat(destination, out charsWritten, format, culture);
    }
}
