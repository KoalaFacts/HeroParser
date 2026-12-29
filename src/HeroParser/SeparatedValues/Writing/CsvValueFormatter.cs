using System.Globalization;
using System.Runtime.CompilerServices;
using HeroParser.Internal;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>Formats values for the CSV writers, with a shortcut for dates in common fixed-width formats.</summary>
internal readonly struct CsvValueFormatter(CultureInfo culture)
{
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

        return value.TryFormat(destination, out charsWritten, format, culture);
    }
}
