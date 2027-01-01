using System.Buffers;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text;
using HeroParser.Internal;

// Infrastructure helpers used exclusively by source-generated fixed-width binders in user assemblies.
// CS1591: members are documented on the class summary; per-method docs would be noise on a generated-only bridge.
#pragma warning disable CS1591

namespace HeroParser.FixedWidths.Records.Binding;

/// <summary>
/// UTF-8 parsing bridge used exclusively by source-generated fixed-width binders. Not intended for direct use.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FixedWidthUtf8BindingHelper
{
    /// <summary>
    /// Returns <see langword="true"/> when the encoding is UTF-8 compatible with the byte binders.
    /// </summary>
    public static bool IsUtf8Encoding(Encoding encoding)
        => Utf8SpanParser.IsUtf8Encoding(encoding);

    /// <summary>
    /// Decodes a UTF-8 span to a managed string.
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> utf8) => new Utf8SpanParser(utf8).Decode();

    /// <summary>
    /// Checks whether the UTF-8 span is empty or whitespace-only.
    /// </summary>
    public static bool IsNullOrWhiteSpace(ReadOnlySpan<byte> utf8)
        => new Utf8SpanParser(utf8).IsNullOrWhiteSpace();

    public static bool TryParseInt32(ReadOnlySpan<byte> utf8, CultureInfo culture, out int value)
        => new Utf8SpanParser(utf8).TryParseInt32(culture, out value);

    public static bool TryParseInt64(ReadOnlySpan<byte> utf8, CultureInfo culture, out long value)
        => new Utf8SpanParser(utf8).TryParseInt64(culture, out value);

    public static bool TryParseInt16(ReadOnlySpan<byte> utf8, CultureInfo culture, out short value)
        => new Utf8SpanParser(utf8).TryParseInt16(culture, out value);

    public static bool TryParseByte(ReadOnlySpan<byte> utf8, CultureInfo culture, out byte value)
        => new Utf8SpanParser(utf8).TryParseByte(culture, out value);

    public static bool TryParseUInt32(ReadOnlySpan<byte> utf8, CultureInfo culture, out uint value)
        => new Utf8SpanParser(utf8).TryParseUInt32(culture, out value);

    public static bool TryParseUInt64(ReadOnlySpan<byte> utf8, CultureInfo culture, out ulong value)
        => new Utf8SpanParser(utf8).TryParseUInt64(culture, out value);

    public static bool TryParseUInt16(ReadOnlySpan<byte> utf8, CultureInfo culture, out ushort value)
        => new Utf8SpanParser(utf8).TryParseUInt16(culture, out value);

    public static bool TryParseSByte(ReadOnlySpan<byte> utf8, CultureInfo culture, out sbyte value)
        => new Utf8SpanParser(utf8).TryParseSByte(culture, out value);

    public static bool TryParseDecimal(ReadOnlySpan<byte> utf8, CultureInfo culture, out decimal value)
        => new Utf8SpanParser(utf8).TryParseDecimal(culture, NumberStyles.Number, out value);

    public static bool TryParseDouble(ReadOnlySpan<byte> utf8, CultureInfo culture, out double value)
        => new Utf8SpanParser(utf8).TryParseDouble(culture, NumberStyles.Float | NumberStyles.AllowThousands, out value);

    public static bool TryParseSingle(ReadOnlySpan<byte> utf8, CultureInfo culture, out float value)
        => new Utf8SpanParser(utf8).TryParseSingle(culture, NumberStyles.Float | NumberStyles.AllowThousands, out value);

    /// <summary>
    /// Parses a numeric column from chars with the culture, also accepting the ASCII <c>-</c> when the culture's
    /// negative sign is a minus with bidirectional marks (fa-IR, ar-SA, he-IL).
    /// </summary>
    public static bool TryParseNumber<TNumber>(ReadOnlySpan<char> chars, NumberStyles styles, IFormatProvider? provider, out TNumber value)
        where TNumber : System.Numerics.INumberBase<TNumber>
    {
        // The casts through object do not box: the JIT removes them for this exact type.
        if (typeof(TNumber) == typeof(decimal) && styles == NumberStyles.Number &&
            new PlainDecimal(provider).TryParse(chars, out decimal number))
        {
            value = (TNumber)(object)number;
            return true;
        }

        if (typeof(TNumber) == typeof(double) && styles == (NumberStyles.Float | NumberStyles.AllowThousands) &&
            ReferenceEquals(provider, CultureInfo.InvariantCulture) && TryParsePlainDouble(chars, out double real))
        {
            value = (TNumber)(object)real;
            return true;
        }

        return new CultureNumberParser(provider).TryParse(chars, styles, out value);
    }

    // False means "not handled here". The digits are read from registers, which takes bytes.
    private static bool TryParsePlainDouble(ReadOnlySpan<char> chars, out double value)
    {
        Span<byte> bytes = stackalloc byte[32];
        if (chars.Length <= bytes.Length && Ascii.FromUtf16(chars, bytes, out int length) == OperationStatus.Done)
            return new Utf8SpanParser(bytes[..length]).TryParsePlainDouble(out value);

        value = 0;
        return false;
    }

    /// <summary>
    /// Parses a date and time from chars as <see cref="DateTime.TryParseExact(ReadOnlySpan{char}, ReadOnlySpan{char}, IFormatProvider?, DateTimeStyles, out DateTime)"/>
    /// does, or as <see cref="DateTime.TryParse(ReadOnlySpan{char}, IFormatProvider?, DateTimeStyles, out DateTime)"/> without a format.
    /// </summary>
    public static bool TryParseDateTime(ReadOnlySpan<char> chars, CultureInfo culture, string? format, out DateTime value)
    {
        if (format is null)
        {
            return (ReferenceEquals(culture, CultureInfo.InvariantCulture) &&
                    new FixedDateTimeFormat(IsoFormat(chars), culture).TryParse(chars, out value)) ||
                DateTime.TryParse(chars, culture, DateTimeStyles.None, out value);
        }

        return new FixedDateTimeFormat(format, culture).TryParse(chars, out value) ||
            DateTime.TryParseExact(chars, format, culture, DateTimeStyles.None, out value);
    }

    /// <summary>
    /// Parses a date from chars as <see cref="DateOnly.TryParseExact(ReadOnlySpan{char}, ReadOnlySpan{char}, IFormatProvider?, DateTimeStyles, out DateOnly)"/>
    /// does, or as <see cref="DateOnly.TryParse(ReadOnlySpan{char}, IFormatProvider?, DateTimeStyles, out DateOnly)"/> without a format.
    /// </summary>
    public static bool TryParseDateOnly(ReadOnlySpan<char> chars, CultureInfo culture, string? format, out DateOnly value)
    {
        if (format is null)
        {
            return (ReferenceEquals(culture, CultureInfo.InvariantCulture) &&
                    new FixedDateTimeFormat("yyyy-MM-dd", culture).TryParse(chars, out value)) ||
                DateOnly.TryParse(chars, culture, DateTimeStyles.None, out value);
        }

        return new FixedDateTimeFormat(format, culture).TryParse(chars, out value) ||
            DateOnly.TryParseExact(chars, format, culture, DateTimeStyles.None, out value);
    }

    // The ISO 8601 shape that a field of this length can have; the parser then checks it.
    private static string IsoFormat(ReadOnlySpan<char> chars)
        => chars.Length != 19 ? "yyyy-MM-dd" : chars[10] == 'T' ? "yyyy-MM-ddTHH:mm:ss" : "yyyy-MM-dd HH:mm:ss";

    public static bool TryParseBoolean(ReadOnlySpan<byte> utf8, out bool value)
        => new Utf8SpanParser(utf8).TryParseBoolean(out value);

    public static bool TryParseGuid(ReadOnlySpan<byte> utf8, out Guid value)
        => new Utf8SpanParser(utf8).TryParseGuid(out value);

    public static bool TryParseDateTime(ReadOnlySpan<byte> utf8, CultureInfo culture, string? format, out DateTime value)
        => format is null
            ? new Utf8SpanParser(utf8).TryParseDateTime(culture, DateTimeStyles.None, out value)
            : new Utf8SpanParser(utf8).TryParseDateTimeExact(format, culture, DateTimeStyles.None, out value);

    public static bool TryParseDateTimeOffset(ReadOnlySpan<byte> utf8, CultureInfo culture, string? format, out DateTimeOffset value)
        => format is null
            ? new Utf8SpanParser(utf8).TryParseDateTimeOffset(culture, DateTimeStyles.None, out value)
            : new Utf8SpanParser(utf8).TryParseDateTimeOffsetExact(format, culture, DateTimeStyles.None, out value);

    public static bool TryParseDateOnly(ReadOnlySpan<byte> utf8, CultureInfo culture, string? format, out DateOnly value)
        => format is null
            ? new Utf8SpanParser(utf8).TryParseDateOnly(culture, DateTimeStyles.None, out value)
            : new Utf8SpanParser(utf8).TryParseDateOnlyExact(format, culture, DateTimeStyles.None, out value);

    public static bool TryParseTimeOnly(ReadOnlySpan<byte> utf8, CultureInfo culture, string? format, out TimeOnly value)
        => format is null
            ? new Utf8SpanParser(utf8).TryParseTimeOnly(culture, DateTimeStyles.None, out value)
            : new Utf8SpanParser(utf8).TryParseTimeOnlyExact(format, culture, DateTimeStyles.None, out value);

    public static bool TryParseEnum<TEnum>(ReadOnlySpan<byte> utf8, out TEnum value)
        where TEnum : struct, Enum
        => new Utf8SpanParser(utf8).TryParseEnum(ignoreCase: true, out value);

    public static bool TryParseTimeSpan(ReadOnlySpan<byte> utf8, CultureInfo culture, string? format, out TimeSpan value)
        => format is null
            ? new Utf8SpanParser(utf8).TryParseTimeSpan(culture, out value)
            : new Utf8SpanParser(utf8).TryParseTimeSpanExact(format, culture, out value);

    public static bool TryParseChar(ReadOnlySpan<byte> utf8, out char value)
        => new Utf8SpanParser(utf8).TryParseChar(out value);

    public static bool TryParseHalf(ReadOnlySpan<byte> utf8, CultureInfo culture, out Half value)
        => new Utf8SpanParser(utf8).TryParseHalf(culture, NumberStyles.Float | NumberStyles.AllowThousands, out value);

    public static bool TryParseInt128(ReadOnlySpan<byte> utf8, CultureInfo culture, out Int128 value)
        => new Utf8SpanParser(utf8).TryParseInt128(culture, out value);

    public static bool TryParseUInt128(ReadOnlySpan<byte> utf8, CultureInfo culture, out UInt128 value)
        => new Utf8SpanParser(utf8).TryParseUInt128(culture, out value);

    public static bool TryParseBigInteger(ReadOnlySpan<byte> utf8, CultureInfo culture, out BigInteger value)
        => new Utf8SpanParser(utf8).TryParseBigInteger(culture, out value);

    public static bool TryParseUri(ReadOnlySpan<byte> utf8, [NotNullWhen(true)] out Uri? value)
        => new Utf8SpanParser(utf8).TryParseUri(out value);

    public static bool TryParseBase64Bytes(ReadOnlySpan<byte> utf8, [NotNullWhen(true)] out byte[]? value)
        => new Utf8SpanParser(utf8).TryParseBase64Bytes(out value);

    public static bool TryParseIsomorphic<T>(ReadOnlySpan<byte> utf8, IFormatProvider? provider, [MaybeNullWhen(false)] out T value)
        where T : ISpanParsable<T>
        => new Utf8SpanParser(utf8).TryParseIsomorphic(provider, out value);

    public static bool TryParseUtf8Isomorphic<T>(ReadOnlySpan<byte> utf8, IFormatProvider? provider, [MaybeNullWhen(false)] out T value)
        where T : IUtf8SpanParsable<T>
        => new Utf8SpanParser(utf8).TryParseUtf8Isomorphic(provider, out value);
}

#pragma warning restore CS1591
