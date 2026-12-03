using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Records;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.Validation;
using CustomConverterDictionary = System.Collections.Generic.IReadOnlyDictionary<System.Type, HeroParser.FixedWidths.Records.InternalFixedWidthConverter>;

namespace HeroParser.FixedWidths.Records.Binding;

internal sealed partial class FixedWidthRecordBinder<T> : IFixedWidthSourceBinder<T> where T : new()
{
    /// <summary>
    /// Template for creating field bindings. Used by source generator and reflection.
    /// </summary>
    public sealed record BindingTemplate(
        string MemberName,
        Type TargetType,
        int Start,
        int Length,
        char PadChar,
        FieldAlignment Alignment,
        string? Format,
        Action<object, object?> Setter);
}

/// <summary>
/// Runtime binding information for a single field.
/// </summary>
internal sealed class FieldBinding(
    string memberName,
    Type targetType,
    int start,
    int length,
    char padChar,
    FieldAlignment alignment,
    ColumnConverter converter,
    Action<object, object?> setter)
{
    public string MemberName { get; } = memberName;
    public Type TargetType { get; } = targetType;
    public int Start { get; } = start;
    public int Length { get; } = length;
    public char PadChar { get; } = padChar;
    public FieldAlignment Alignment { get; } = alignment;
    private readonly ColumnConverter converter = converter;
    private readonly Action<object, object?> setter = setter;

    public bool TryConvert(FixedWidthCharSpanColumn column, out object? value)
        => converter(column.CharSpan, out value);

    public void SetValue(object instance, object? value)
        => setter(instance, value);
}

/// <summary>
/// Delegate for converting a column span to a typed value.
/// </summary>
internal delegate bool ColumnConverter(ReadOnlySpan<char> span, out object? value);

/// <summary>
/// Factory for creating type converters.
/// </summary>
internal readonly struct ConverterFactory(CultureInfo culture, CustomConverterDictionary? customConverters)
{
    [RequiresUnreferencedCode("Uses MakeGenericMethod for generic ISpanParsable<T> converters.")]
    [RequiresDynamicCode("Uses MakeGenericMethod for generic ISpanParsable<T> converters.")]
    public ColumnConverter CreateConverter(Type targetType, string? format)
    {
        // Handle nullable types
        var underlyingType = Nullable.GetUnderlyingType(targetType);
        var isNullable = underlyingType is not null;
        var actualType = underlyingType ?? targetType;

        // Check for custom converter first (takes precedence over built-in converters)
        if (customConverters is not null && customConverters.TryGetValue(actualType, out var customConverter))
        {
            var customWrapper = new CustomConverterWrapper(customConverter, culture, format);
            if (isNullable)
            {
                return new NullableWrapper(customWrapper.Convert).Convert;
            }
            return customWrapper.Convert;
        }

        ColumnConverter baseConverter = actualType switch
        {
            _ when actualType == typeof(string) => ConvertToString,
            _ when actualType == typeof(int) => new Int32Converter(culture).Convert,
            _ when actualType == typeof(long) => new Int64Converter(culture).Convert,
            _ when actualType == typeof(short) => new Int16Converter(culture).Convert,
            _ when actualType == typeof(byte) => new ByteConverter(culture).Convert,
            _ when actualType == typeof(uint) => new NumberConverter<uint>(culture, NumberStyles.Integer).Convert,
            _ when actualType == typeof(ulong) => new NumberConverter<ulong>(culture, NumberStyles.Integer).Convert,
            _ when actualType == typeof(ushort) => new NumberConverter<ushort>(culture, NumberStyles.Integer).Convert,
            _ when actualType == typeof(sbyte) => new NumberConverter<sbyte>(culture, NumberStyles.Integer).Convert,
            _ when actualType == typeof(decimal) => new DecimalConverter(culture).Convert,
            _ when actualType == typeof(double) => new DoubleConverter(culture).Convert,
            _ when actualType == typeof(float) => new SingleConverter(culture).Convert,
            _ when actualType == typeof(Half) => new NumberConverter<Half>(culture, NumberStyles.Float | NumberStyles.AllowThousands).Convert,
            _ when actualType == typeof(Int128) => new NumberConverter<Int128>(culture, NumberStyles.Integer).Convert,
            _ when actualType == typeof(UInt128) => new NumberConverter<UInt128>(culture, NumberStyles.Integer).Convert,
            _ when actualType == typeof(BigInteger) => new NumberConverter<BigInteger>(culture, NumberStyles.Integer).Convert,
            _ when actualType == typeof(char) => ConvertToChar,
            _ when actualType == typeof(bool) => ConvertToBoolean,
            _ when actualType == typeof(DateTime) => new DateTimeConverter(culture, format).Convert,
            _ when actualType == typeof(DateTimeOffset) => new DateTimeOffsetConverter(culture, format).Convert,
            _ when actualType == typeof(DateOnly) => new DateOnlyConverter(culture, format).Convert,
            _ when actualType == typeof(TimeOnly) => new TimeOnlyConverter(culture, format).Convert,
            _ when actualType == typeof(TimeSpan) => new TimeSpanConverter(culture, format).Convert,
            _ when actualType == typeof(Guid) => ConvertToGuid,
            _ when actualType == typeof(Uri) => ConvertToUri,
            _ when actualType == typeof(byte[]) => ConvertToBase64Bytes,
            _ when actualType.IsEnum => new EnumConverter(actualType).Convert,
            _ when ImplementsSelfInterface(actualType, typeof(ISpanParsable<>)) => CreateSpanParsableConverter(actualType, culture),
            _ when ImplementsSelfInterface(actualType, typeof(IUtf8SpanParsable<>)) => CreateUtf8SpanParsableConverter(actualType, culture),
            _ => throw new NotSupportedException($"Type '{targetType}' is not supported for fixed-width binding. " +
                $"Register a custom converter using .RegisterConverter<{actualType.Name}>().")
        };

        // Wrap for nullable types
        if (isNullable)
        {
            return new NullableWrapper(baseConverter).Convert;
        }

        return baseConverter;
    }

    /// <summary>
    /// Wrapper for custom converters to adapt them to the ColumnConverter signature.
    /// </summary>
    private sealed class CustomConverterWrapper(
        InternalFixedWidthConverter converter,
        CultureInfo culture,
        string? format)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
            => converter(span, culture, format, out value);
    }

    private static bool ConvertToString(ReadOnlySpan<char> span, out object? value)
    {
        value = new string(span);
        return true;
    }

    private static bool ConvertToBoolean(ReadOnlySpan<char> span, out object? value)
    {
        if (bool.TryParse(span, out var result))
        {
            value = result;
            return true;
        }

        // Also support common variations
        if (span.Length == 1)
        {
            var c = span[0];
            if (c is '1' or 'Y' or 'y' or 'T' or 't')
            {
                value = true;
                return true;
            }
            if (c is '0' or 'N' or 'n' or 'F' or 'f')
            {
                value = false;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool ConvertToGuid(ReadOnlySpan<char> span, out object? value)
    {
        if (Guid.TryParse(span, out var result))
        {
            value = result;
            return true;
        }
        value = null;
        return false;
    }

    private sealed class NullableWrapper(ColumnConverter baseConverter)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (span.IsEmpty || span.IsWhiteSpace())
            {
                value = null;
                return true;
            }
            return baseConverter(span, out value);
        }
    }

    private sealed class Int32Converter(CultureInfo culture)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, NumberStyles.Integer, out int result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class Int64Converter(CultureInfo culture)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, NumberStyles.Integer, out long result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class Int16Converter(CultureInfo culture)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, NumberStyles.Integer, out short result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class ByteConverter(CultureInfo culture)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, NumberStyles.Integer, out byte result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class DecimalConverter(CultureInfo culture)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, NumberStyles.Number, out decimal result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class DoubleConverter(CultureInfo culture)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, NumberStyles.Float | NumberStyles.AllowThousands, out double result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class SingleConverter(CultureInfo culture)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, NumberStyles.Float | NumberStyles.AllowThousands, out float result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class DateTimeConverter(CultureInfo culture, string? format)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (format is not null)
            {
                if (DateTime.TryParseExact(span, format, culture, DateTimeStyles.None, out var exactResult))
                {
                    value = exactResult;
                    return true;
                }
            }
            else if (DateTime.TryParse(span, culture, DateTimeStyles.None, out var result))
            {
                value = result;
                return true;
            }

            value = null;
            return false;
        }
    }

    private sealed class DateTimeOffsetConverter(CultureInfo culture, string? format)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (format is not null)
            {
                if (DateTimeOffset.TryParseExact(span, format, culture, DateTimeStyles.None, out var exactResult))
                {
                    value = exactResult;
                    return true;
                }
            }
            else if (DateTimeOffset.TryParse(span, culture, DateTimeStyles.None, out var result))
            {
                value = result;
                return true;
            }

            value = null;
            return false;
        }
    }

    private sealed class DateOnlyConverter(CultureInfo culture, string? format)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (format is not null)
            {
                if (DateOnly.TryParseExact(span, format, culture, DateTimeStyles.None, out var exactResult))
                {
                    value = exactResult;
                    return true;
                }
            }
            else if (DateOnly.TryParse(span, culture, DateTimeStyles.None, out var result))
            {
                value = result;
                return true;
            }

            value = null;
            return false;
        }
    }

    private sealed class TimeOnlyConverter(CultureInfo culture, string? format)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (format is not null)
            {
                if (TimeOnly.TryParseExact(span, format, culture, DateTimeStyles.None, out var exactResult))
                {
                    value = exactResult;
                    return true;
                }
            }
            else if (TimeOnly.TryParse(span, culture, DateTimeStyles.None, out var result))
            {
                value = result;
                return true;
            }

            value = null;
            return false;
        }
    }

    private sealed class EnumConverter(Type enumType)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            // Try numeric first
            if (int.TryParse(span, out var intValue))
            {
                if (Enum.IsDefined(enumType, intValue))
                {
                    value = Enum.ToObject(enumType, intValue);
                    return true;
                }
            }

            // Try by name (case-insensitive)
            if (Enum.TryParse(enumType, span, ignoreCase: true, out var result))
            {
                value = result;
                return true;
            }

            value = null;
            return false;
        }
    }

    private static bool ConvertToChar(ReadOnlySpan<char> span, out object? value)
    {
        if (span.Length == 1)
        {
            value = span[0];
            return true;
        }
        value = null;
        return false;
    }

    private static bool ConvertToUri(ReadOnlySpan<char> span, out object? value)
    {
        if (span.IsEmpty || span.IsWhiteSpace())
        {
            value = null;
            return true;
        }
        if (Uri.TryCreate(new string(span.Trim()), UriKind.RelativeOrAbsolute, out var uri))
        {
            value = uri;
            return true;
        }
        value = null;
        return false;
    }

    private static bool ConvertToBase64Bytes(ReadOnlySpan<char> span, out object? value)
    {
        if (span.IsEmpty || span.IsWhiteSpace())
        {
            value = null;
            return true;
        }
        if (Utf8SpanParser.TryParseBase64Chars(span, out var bytes))
        {
            value = bytes;
            return true;
        }
        value = null;
        return false;
    }

    private sealed class NumberConverter<TNum>(CultureInfo culture, NumberStyles styles) where TNum : INumberBase<TNum>
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (new CultureNumberParser(culture).TryParse(span, styles, out TNum result))
            {
                value = result;
                return true;
            }
            value = null;
            return false;
        }
    }

    private sealed class TimeSpanConverter(CultureInfo culture, string? format)
    {
        public bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (format is not null)
            {
                if (TimeSpan.TryParseExact(span, format, culture, out var exactResult))
                {
                    value = exactResult;
                    return true;
                }
            }
            else if (TimeSpan.TryParse(span, culture, out var result))
            {
                value = result;
                return true;
            }

            value = null;
            return false;
        }
    }

    [RequiresUnreferencedCode("Uses Type.GetInterfaces() to detect ISpanParsable<T> and IUtf8SpanParsable<T> implementations.")]
    private static bool ImplementsSelfInterface(Type type, Type openGenericInterface)
    {
        if (type.IsAbstract || type.IsInterface)
            return false;
        foreach (var iface in type.GetInterfaces())
        {
            if (iface.IsGenericType &&
                iface.GetGenericTypeDefinition() == openGenericInterface &&
                iface.GetGenericArguments()[0] == type)
            {
                return true;
            }
        }
        return false;
    }

    [RequiresUnreferencedCode("Uses MakeGenericMethod for ISpanParsable<T> conversion.")]
    [RequiresDynamicCode("Uses MakeGenericMethod for ISpanParsable<T> conversion.")]
    private static ColumnConverter CreateSpanParsableConverter(Type actualType, CultureInfo culture)
    {
        var method = typeof(ConverterFactory).GetMethod(
            nameof(CreateSpanParsableGeneric),
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (ColumnConverter)method.MakeGenericMethod(actualType).Invoke(null, [culture, !actualType.IsValueType])!;
    }

    private static ColumnConverter CreateSpanParsableGeneric<TValue>(CultureInfo culture, bool allowEmptyAsNull)
        where TValue : ISpanParsable<TValue>
    {
        return Convert;

        bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (allowEmptyAsNull && (span.IsEmpty || span.IsWhiteSpace()))
            {
                value = null;
                return true;
            }

            if (TValue.TryParse(span, culture, out var parsed))
            {
                value = parsed;
                return true;
            }

            value = null;
            return false;
        }
    }

    [RequiresUnreferencedCode("Uses MakeGenericMethod for IUtf8SpanParsable<T> conversion.")]
    [RequiresDynamicCode("Uses MakeGenericMethod for IUtf8SpanParsable<T> conversion.")]
    private static ColumnConverter CreateUtf8SpanParsableConverter(Type actualType, CultureInfo culture)
    {
        var method = typeof(ConverterFactory).GetMethod(
            nameof(CreateUtf8SpanParsableGeneric),
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (ColumnConverter)method.MakeGenericMethod(actualType).Invoke(null, [culture, !actualType.IsValueType])!;
    }

    private static ColumnConverter CreateUtf8SpanParsableGeneric<TValue>(CultureInfo culture, bool allowEmptyAsNull)
        where TValue : IUtf8SpanParsable<TValue>
    {
        return Convert;

        bool Convert(ReadOnlySpan<char> span, out object? value)
        {
            if (allowEmptyAsNull && (span.IsEmpty || span.IsWhiteSpace()))
            {
                value = null;
                return true;
            }

            if (Utf8SpanParser.TryParseUtf8FromChars<TValue>(span, culture, out var parsed))
            {
                value = parsed;
                return true;
            }

            value = null;
            return false;
        }
    }
}
