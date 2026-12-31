using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using HeroParser.Internal;

namespace HeroParser.FixedWidths.Writing;

/// <summary>
/// Formats and aligns CLR values into fixed-width character spans according to <see cref="FixedWidthWriteOptions"/>.
/// </summary>
internal readonly struct FixedWidthFieldFormatter(FixedWidthWriteOptions options)
{
    private readonly CultureInfo culture = options.Culture;
    private readonly OverflowBehavior overflowBehavior = options.OverflowBehavior;
    private readonly string? numberFormat = options.NumberFormat;
    private readonly string? dateTimeFormat = options.DateTimeFormat;
    private readonly string? dateOnlyFormat = options.DateOnlyFormat;
    private readonly string? timeOnlyFormat = options.TimeOnlyFormat;
    private readonly string? timeSpanFormat = options.TimeSpanFormat;

    /// <summary>
    /// Writes <paramref name="value"/> into <paramref name="destination"/> applying alignment, padding, and overflow rules.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteAligned(Span<char> destination, ReadOnlySpan<char> value, FieldAlignment alignment, char padChar)
    {
        int width = destination.Length;

        if (value.Length >= width)
        {
            if (value.Length > width && overflowBehavior == OverflowBehavior.Throw)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.FieldOverflow,
                    $"Field value length {value.Length} exceeds width {width}");
            }

            if (alignment == FieldAlignment.Right)
            {
                value[(value.Length - width)..].CopyTo(destination);
            }
            else
            {
                value[..width].CopyTo(destination);
            }
            return;
        }

        int paddingNeeded = width - value.Length;

        switch (alignment)
        {
            case FieldAlignment.Right:
                destination[..paddingNeeded].Fill(padChar);
                value.CopyTo(destination[paddingNeeded..]);
                break;

            case FieldAlignment.Center:
                int leftPad = paddingNeeded / 2;
                destination[..leftPad].Fill(padChar);
                value.CopyTo(destination[leftPad..]);
                destination[(leftPad + value.Length)..].Fill(padChar);
                break;

            case FieldAlignment.Left:
            case FieldAlignment.None:
            default:
                value.CopyTo(destination);
                destination[value.Length..].Fill(padChar);
                break;
        }
    }

    /// <summary>
    /// Aligns and pads a value that already stands at the start of its field and fits in it.
    /// </summary>
    internal void AlignInPlace(Span<char> field, int length, FieldAlignment alignment, char padChar)
    {
        int leftPadding = alignment switch
        {
            FieldAlignment.Right => field.Length - length,
            FieldAlignment.Center => (field.Length - length) / 2,
            _ => 0
        };

        if (leftPadding > 0)
        {
            field[..length].CopyTo(field[leftPadding..]);
            field[..leftPadding].Fill(padChar);
        }

        field[(leftPadding + length)..].Fill(padChar);
    }

    /// <summary>
    /// Attempts to format a non-null CLR value into <paramref name="destination"/> without allocating.
    /// </summary>
    internal bool TryFormatValue(object value, Span<char> destination, string? format, out int charsWritten)
    {
        switch (value)
        {
            case string s:
                if (s.Length <= destination.Length)
                {
                    s.AsSpan().CopyTo(destination);
                    charsWritten = s.Length;
                    return true;
                }
                charsWritten = 0;
                return false;

            case int i:
                return i.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case long l:
                return l.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case double d:
                return d.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case decimal dec:
                return dec.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case bool b:
                var boolStr = b ? "True" : "False";
                if (boolStr.Length <= destination.Length)
                {
                    boolStr.AsSpan().CopyTo(destination);
                    charsWritten = boolStr.Length;
                    return true;
                }
                charsWritten = 0;
                return false;

            case DateTime dt:
                return dt.TryFormat(destination, out charsWritten, format ?? dateTimeFormat, culture);

            case DateTimeOffset dto:
                return dto.TryFormat(destination, out charsWritten, format ?? dateTimeFormat, culture);

#if NET6_0_OR_GREATER
            case DateOnly dateOnly:
                return dateOnly.TryFormat(destination, out charsWritten, format ?? dateOnlyFormat, culture);

            case TimeOnly timeOnly:
                return timeOnly.TryFormat(destination, out charsWritten, format ?? timeOnlyFormat, culture);
#endif

            case float f:
                return f.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case byte by:
                return by.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case short sh:
                return sh.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case uint ui:
                return ui.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case ulong ul:
                return ul.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case ushort ush:
                return ush.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case sbyte sb:
                return sb.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case TimeSpan ts:
                return ts.TryFormat(destination, out charsWritten, format ?? timeSpanFormat, culture);

            case char ch:
                if (destination.Length >= 1)
                {
                    destination[0] = ch;
                    charsWritten = 1;
                    return true;
                }
                charsWritten = 0;
                return false;

            case Half half:
                return half.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case Int128 i128:
                return i128.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case UInt128 u128:
                return u128.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case BigInteger bi:
                return bi.TryFormat(destination, out charsWritten, format ?? numberFormat, culture);

            case Uri uri:
                {
                    ReadOnlySpan<char> uriSpan = uri.OriginalString.AsSpan();
                    if (uriSpan.TryCopyTo(destination))
                    {
                        charsWritten = uriSpan.Length;
                        return true;
                    }
                    charsWritten = 0;
                    return false;
                }

            case byte[] bytes:
                if (bytes.Length == 0)
                {
                    ReadOnlySpan<char> emptyToken = Utf8SpanParser.EMPTY_BASE64_TOKEN.AsSpan();
                    if (emptyToken.TryCopyTo(destination))
                    {
                        charsWritten = emptyToken.Length;
                        return true;
                    }
                    charsWritten = 0;
                    return false;
                }
                return Convert.TryToBase64Chars(bytes, destination, out charsWritten);

            case Guid g:
                return g.TryFormat(destination, out charsWritten, format);

            case ISpanFormattable spanFormattable:
                return spanFormattable.TryFormat(destination, out charsWritten, format, culture);

            default:
                charsWritten = 0;
                return false;
        }
    }

    /// <summary>
    /// Formats a non-null CLR value to a string when stack formatting does not fit or is unsupported.
    /// </summary>
    internal string FormatValueToString(object value, string? format)
    {
        if (value is string s)
        {
            return s;
        }

        if (value is Uri uri)
        {
            return uri.OriginalString;
        }

        if (value is byte[] bytes)
        {
            return bytes.Length == 0 ? Utf8SpanParser.EMPTY_BASE64_TOKEN : Convert.ToBase64String(bytes);
        }

        if (value is IFormattable formattable)
        {
            return formattable.ToString(ResolveFormat(value, format), culture);
        }

        return value.ToString() ?? string.Empty;
    }

    private string? ResolveFormat(object value, string? explicitFormat) => explicitFormat ?? value switch
    {
        int or long or double or decimal or float or byte or short or uint or ulong or ushort or sbyte or Half or Int128 or UInt128 or BigInteger => numberFormat,
        DateTime or DateTimeOffset => dateTimeFormat,
#if NET6_0_OR_GREATER
        DateOnly => dateOnlyFormat,
        TimeOnly => timeOnlyFormat,
#endif
        TimeSpan => timeSpanFormat,
        _ => null
    };
}
