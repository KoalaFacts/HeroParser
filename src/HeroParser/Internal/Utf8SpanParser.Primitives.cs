using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace HeroParser.Internal;

internal readonly ref partial struct Utf8SpanParser
{
    /// <summary>Attempts to parse the UTF-8 span as a <see cref="bool"/> supporting 1/0, Y/N, T/F, and standard boolean literals.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseBoolean(out bool result)
    {
        if (utf8.Length == 1)
        {
#pragma warning disable IDE0010 // Populate switch - intentionally not exhaustive
            switch (utf8[0])
            {
                case (byte)'1':
                case (byte)'Y':
                case (byte)'y':
                case (byte)'T':
                case (byte)'t':
                    result = true;
                    return true;

                case (byte)'0':
                case (byte)'N':
                case (byte)'n':
                case (byte)'F':
                case (byte)'f':
                    result = false;
                    return true;
            }
#pragma warning restore IDE0010
        }

        if (Utf8Parser.TryParse(utf8, out bool parsed, out int consumed) &&
            consumed == utf8.Length)
        {
            result = parsed;
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="Guid"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseGuid(out Guid result)
    {
        if (Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length)
            return true;

        return TryParseDecoded(
            utf8,
            0,
            static (chars, _, out parsed) => Guid.TryParse(chars, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="DateTime"/>.</summary>
    internal bool TryParseDateTime(IFormatProvider? provider, DateTimeStyles styles, out DateTime result)
    {
        if (styles == DateTimeStyles.None &&
            ReferenceEquals(provider, CultureInfo.InvariantCulture) &&
            new FixedDateTimeFormat(IsoFormat(), provider).TryParse(utf8, out result))
        {
            return true;
        }

        if (IsInvariant(provider) &&
            styles == DateTimeStyles.None &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => DateTime.TryParse(chars, state.Provider, state.Styles, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="DateTime"/> using an exact format.</summary>
    internal bool TryParseDateTimeExact(
        ReadOnlySpan<char> format,
        IFormatProvider? provider,
        DateTimeStyles styles,
        out DateTime result)
    {
        if (styles == DateTimeStyles.None && new FixedDateTimeFormat(format, provider).TryParse(utf8, out result))
            return true;

        return TryParseDecodedExact(
            utf8,
            format,
            provider,
            styles,
            static (chars, fmt, p, st, out parsed) => DateTime.TryParseExact(chars, fmt, p, st, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="DateTimeOffset"/>.</summary>
    internal bool TryParseDateTimeOffset(
        IFormatProvider? provider,
        DateTimeStyles styles,
        out DateTimeOffset result)
        => TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => DateTimeOffset.TryParse(chars, state.Provider, state.Styles, out parsed),
            out result);

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="DateTimeOffset"/> using an exact format.</summary>
    internal bool TryParseDateTimeOffsetExact(
        ReadOnlySpan<char> format,
        IFormatProvider? provider,
        DateTimeStyles styles,
        out DateTimeOffset result)
        => TryParseDecodedExact(
            utf8,
            format,
            provider,
            styles,
            static (chars, fmt, p, st, out parsed) => DateTimeOffset.TryParseExact(chars, fmt, p, st, out parsed),
            out result);

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="DateOnly"/>.</summary>
    internal bool TryParseDateOnly(
        IFormatProvider? provider,
        DateTimeStyles styles,
        out DateOnly result)
    {
        if (styles == DateTimeStyles.None &&
            ReferenceEquals(provider, CultureInfo.InvariantCulture) &&
            new FixedDateTimeFormat("yyyy-MM-dd", provider).TryParse(utf8, out result))
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => DateOnly.TryParse(chars, state.Provider, state.Styles, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="DateOnly"/> using an exact format.</summary>
    internal bool TryParseDateOnlyExact(
        ReadOnlySpan<char> format,
        IFormatProvider? provider,
        DateTimeStyles styles,
        out DateOnly result)
    {
        if (styles == DateTimeStyles.None && new FixedDateTimeFormat(format, provider).TryParse(utf8, out result))
            return true;

        return TryParseDecodedExact(
            utf8,
            format,
            provider,
            styles,
            static (chars, fmt, p, st, out parsed) => DateOnly.TryParseExact(chars, fmt, p, st, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="TimeOnly"/>.</summary>
    internal bool TryParseTimeOnly(
        IFormatProvider? provider,
        DateTimeStyles styles,
        out TimeOnly result)
        => TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => TimeOnly.TryParse(chars, state.Provider, state.Styles, out parsed),
            out result);

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="TimeOnly"/> using an exact format.</summary>
    internal bool TryParseTimeOnlyExact(
        ReadOnlySpan<char> format,
        IFormatProvider? provider,
        DateTimeStyles styles,
        out TimeOnly result)
        => TryParseDecodedExact(
            utf8,
            format,
            provider,
            styles,
            static (chars, fmt, p, st, out parsed) => TimeOnly.TryParseExact(chars, fmt, p, st, out parsed),
            out result);

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="TimeSpan"/>.</summary>
    internal bool TryParseTimeSpan(IFormatProvider? provider, out TimeSpan result)
    {
        if (IsInvariant(provider) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => TimeSpan.TryParse(chars, p, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="TimeSpan"/> using an exact format.</summary>
    internal bool TryParseTimeSpanExact(
        ReadOnlySpan<char> format,
        IFormatProvider? provider,
        out TimeSpan result)
        => TryParseDecodedExact(
            utf8,
            format,
            provider,
            0,
            static (chars, fmt, p, _, out parsed) => TimeSpan.TryParseExact(chars, fmt, p, out parsed),
            out result);

    // The ISO 8601 shape that a field of this length can have; the parser then checks it.
    private ReadOnlySpan<char> IsoFormat()
        => utf8.Length != 19 ? "yyyy-MM-dd" : utf8[10] == (byte)'T' ? "yyyy-MM-ddTHH:mm:ss" : "yyyy-MM-dd HH:mm:ss";
}
