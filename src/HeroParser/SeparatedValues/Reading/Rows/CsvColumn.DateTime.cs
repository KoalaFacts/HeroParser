using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Rows;

public readonly ref partial struct CsvColumn<T> where T : unmanaged, IEquatable<T>
{
    /// <summary>Attempts to parse the column as a <see cref="DateTime"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseDateTime(out DateTime result)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDateTime(CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return DateTime.TryParse(GetCharSpan(), CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateTime"/> using the provided culture and styles.
    /// </summary>
    public bool TryParseDateTime(out DateTime result, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDateTime(provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return DateTime.TryParse(GetCharSpan(), provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateTime"/> using an exact format string, culture, and styles.
    /// </summary>
    public bool TryParseDateTime(out DateTime result, string format, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDateTimeExact(format, provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return (styles == DateTimeStyles.None && new FixedDateTimeFormat(format, provider).TryParse(GetCharSpan(), out result)) ||
                DateTime.TryParseExact(GetCharSpan(), format, provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateTime"/> using an exact format with invariant culture.
    /// </summary>
    public bool TryParseDateTime(out DateTime result, string format)
        => TryParseDateTime(out result, format, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>Attempts to parse the column as a <see cref="DateTimeOffset"/> using invariant culture.</summary>
    public bool TryParseDateTimeOffset(out DateTimeOffset result)
        => TryParseDateTimeOffset(out result, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateTimeOffset"/> using the provided culture and styles.
    /// </summary>
    public bool TryParseDateTimeOffset(out DateTimeOffset result, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDateTimeOffset(provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return DateTimeOffset.TryParse(GetCharSpan(), provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateTimeOffset"/> using exact format, culture, and styles.
    /// </summary>
    public bool TryParseDateTimeOffset(out DateTimeOffset result, string format, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDateTimeOffsetExact(format, provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return DateTimeOffset.TryParseExact(GetCharSpan(), format, provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateTimeOffset"/> using exact format with invariant culture.
    /// </summary>
    public bool TryParseDateTimeOffset(out DateTimeOffset result, string format)
        => TryParseDateTimeOffset(out result, format, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>Attempts to parse the column as a <see cref="DateOnly"/> using invariant culture.</summary>
    public bool TryParseDateOnly(out DateOnly result)
        => TryParseDateOnly(out result, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>Attempts to parse the column as a <see cref="DateOnly"/> using the provided culture and styles.</summary>
    public bool TryParseDateOnly(out DateOnly result, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDateOnly(provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return DateOnly.TryParse(GetCharSpan(), provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateOnly"/> using an exact format, culture, and styles.
    /// </summary>
    public bool TryParseDateOnly(out DateOnly result, string format, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDateOnlyExact(format, provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return (styles == DateTimeStyles.None && new FixedDateTimeFormat(format, provider).TryParse(GetCharSpan(), out result)) ||
                DateOnly.TryParseExact(GetCharSpan(), format, provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="DateOnly"/> using an exact format with invariant culture.
    /// </summary>
    public bool TryParseDateOnly(out DateOnly result, string format)
        => TryParseDateOnly(out result, format, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>Attempts to parse the column as a <see cref="TimeOnly"/> using invariant culture.</summary>
    public bool TryParseTimeOnly(out TimeOnly result)
        => TryParseTimeOnly(out result, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>Attempts to parse the column as a <see cref="TimeOnly"/> using the provided culture and styles.</summary>
    public bool TryParseTimeOnly(out TimeOnly result, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseTimeOnly(provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return TimeOnly.TryParse(GetCharSpan(), provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="TimeOnly"/> using an exact format, culture, and styles.
    /// </summary>
    public bool TryParseTimeOnly(out TimeOnly result, string format, IFormatProvider? provider, DateTimeStyles styles = DateTimeStyles.None)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseTimeOnlyExact(format, provider, styles, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return TimeOnly.TryParseExact(GetCharSpan(), format, provider, styles, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as a <see cref="TimeOnly"/> using an exact format with invariant culture.
    /// </summary>
    public bool TryParseTimeOnly(out TimeOnly result, string format)
        => TryParseTimeOnly(out result, format, CultureInfo.InvariantCulture, DateTimeStyles.None);

}
