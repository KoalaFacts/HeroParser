using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths.Mapping;
using HeroParser.Internal;
using HeroParser.Validation;

namespace HeroParser.FixedWidths.Records.Binding;

/// <summary>
/// High-performance binder that uses pre-compiled property descriptors.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
public sealed class FixedWidthDescriptorBinder<T> : IFixedWidthSourceBinder<T>, IFixedWidthByteSourceBinder<T> where T : new()
{
    private readonly FixedWidthRecordDescriptor<T> descriptor;
    private readonly CultureInfo culture;
    private readonly string[]? nullValues;
    private readonly byte[][]? nullValuesUtf8;

    /// <summary>
    /// Creates a new descriptor-based binder.
    /// </summary>
    public FixedWidthDescriptorBinder(
        FixedWidthRecordDescriptor<T> descriptor,
        CultureInfo? culture = null,
        IReadOnlyList<string>? nullValues = null)
    {
        this.descriptor = descriptor;
        this.culture = culture ?? CultureInfo.InvariantCulture;
        this.nullValues = nullValues is { Count: > 0 }
            ? [.. nullValues]
            : null;
        nullValuesUtf8 = nullValues is { Count: > 0 }
            ? EncodeNullValues(nullValues)
            : null;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryBind(FixedWidthCharSpanRow row, out T result, List<ValidationError>? errors = null)
    {
        var instance = descriptor.Factory();
        if (!BindInto(ref instance, row, errors))
        {
            result = default!;
            return false;
        }

        result = instance;
        return true;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool BindInto(ref T instance, FixedWidthCharSpanRow row, List<ValidationError>? errors = null)
    {
        var props = descriptor.Properties;
        bool hasErrors = false;

        for (int i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            var field = row.GetField(prop.Start, prop.Length, prop.PadChar, prop.Alignment);
            hasErrors |= BindCharField(ref instance, prop, field.CharSpan, row.RecordNumber, row.SourceLineNumber, errors);
        }

        return !hasErrors;
    }

    internal bool TryBindWithEncoding(FixedWidthByteSpanRow row, Encoding encoding, out T result, List<ValidationError>? errors = null)
    {
        var instance = descriptor.Factory();
        if (!BindIntoWithEncoding(ref instance, row, encoding, errors))
        {
            result = default!;
            return false;
        }

        result = instance;
        return true;
    }

    internal bool BindIntoWithEncoding(ref T instance, FixedWidthByteSpanRow row, Encoding encoding, List<ValidationError>? errors = null)
    {
        var props = descriptor.Properties;
        bool hasErrors = false;

        for (int i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            var rawField = row.GetRawField(prop.Start, prop.Length);
            ReadOnlySpan<char> decoded = encoding.GetString(rawField.ByteSpan).AsSpan();
            ReadOnlySpan<char> span = prop.Alignment switch
            {
                FieldAlignment.Left => decoded.TrimEnd(prop.PadChar),
                FieldAlignment.Right => decoded.TrimStart(prop.PadChar),
                FieldAlignment.Center => decoded.Trim(prop.PadChar),
                FieldAlignment.None => decoded,
                _ => decoded
            };
            hasErrors |= BindCharField(ref instance, prop, span, row.RecordNumber, row.SourceLineNumber, errors);
        }

        return !hasErrors;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool BindCharField(
        ref T instance,
        FixedWidthPropertyDescriptor<T> prop,
        ReadOnlySpan<char> span,
        int recordNumber,
        int sourceLineNumber,
        List<ValidationError>? errors)
    {
        var cultureLocal = culture;
        var nullVals = nullValues;

        bool isNull = nullVals is not null && IsNullValue(span, nullVals);
        bool isEmptyOrWhitespace = span.IsEmpty || span.Trim().IsEmpty;

        if ((prop.IsNotNull || prop.Validation is { NotEmpty: true }) && (isNull || isEmptyOrWhitespace))
        {
            string rule = prop.IsNotNull ? "NotNull" : "NotEmpty";
            string message = rule == "NotNull" ? "Value is required" : "Value must not be empty or whitespace";
            return AddValidationError(
                errors,
                prop.Name,
                recordNumber,
                prop.Start,
                columnName: null,
                rule,
                message,
                new string(span));
        }

        if (!isNull)
        {
            try
            {
                prop.Setter(ref instance, span, cultureLocal);
            }
            catch (Exception ex) when (ex is not FixedWidthException)
            {
                var fieldValue = new string(span);
                throw new FixedWidthException(
                    FixedWidthErrorCode.ParseError,
                    $"Failed to parse '{fieldValue}' for property '{prop.Name}': {ex.Message}",
                    recordNumber,
                    sourceLineNumber);
            }

            if (prop.Validation is { HasAnyRule: true } validation)
            {
                return new PropertyValidationRunner(cultureLocal).Validate(
                    span, prop.Name, recordNumber, prop.Start,
                    columnName: null,
                    validation.NotEmpty, validation.MinLength, validation.MaxLength,
                    validation.RangeMin, validation.RangeMax, validation.Pattern,
                    errors);
            }
        }

        return false;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryBind(FixedWidthByteSpanRow row, out T result, List<ValidationError>? errors = null)
    {
        var instance = descriptor.Factory();
        if (!BindInto(ref instance, row, errors))
        {
            result = default!;
            return false;
        }

        result = instance;
        return true;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool BindInto(ref T instance, FixedWidthByteSpanRow row, List<ValidationError>? errors = null)
    {
        var props = descriptor.Properties;
        var cultureLocal = culture;
        var nullValsUtf8 = nullValuesUtf8;
        bool hasErrors = false;

        for (int i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            var field = row.GetField(prop.Start, prop.Length, prop.PadChar, prop.Alignment);
            var span = field.ByteSpan;

            bool isNull = nullValsUtf8 is not null && IsNullValue(span, nullValsUtf8);
            bool isEmptyOrWhitespace = new Utf8SpanParser(span).IsNullOrWhiteSpace();

            if ((prop.IsNotNull || prop.Validation is { NotEmpty: true }) && (isNull || isEmptyOrWhitespace))
            {
                string rule = prop.IsNotNull ? "NotNull" : "NotEmpty";
                string message = rule == "NotNull" ? "Value is required" : "Value must not be empty or whitespace";
                hasErrors |= AddValidationError(
                    errors,
                    prop.Name,
                    row.RecordNumber,
                    prop.Start,
                    columnName: null,
                    rule,
                    message,
                    errors is null ? null : new Utf8SpanParser(span).Decode());
                continue;
            }

            if (!isNull)
            {
                try
                {
                    if (prop.ByteSetter is not null)
                    {
                        prop.ByteSetter(ref instance, span, cultureLocal);
                    }
                    else
                    {
                        var decoded = new Utf8SpanParser(span).Decode();
                        prop.Setter(ref instance, decoded.AsSpan(), cultureLocal);
                    }
                }
                catch (Exception ex) when (ex is not FixedWidthException)
                {
                    var fieldValue = new Utf8SpanParser(span).Decode();
                    throw new FixedWidthException(
                        FixedWidthErrorCode.ParseError,
                        $"Failed to parse '{fieldValue}' for property '{prop.Name}': {ex.Message}",
                        row.RecordNumber,
                        row.SourceLineNumber);
                }

                if (prop.Validation is { HasAnyRule: true } validation)
                {
                    hasErrors |= new PropertyValidationRunner(cultureLocal).Validate(
                        new Utf8SpanParser(span).Decode(),
                        prop.Name, row.RecordNumber, prop.Start,
                        columnName: null,
                        validation.NotEmpty, validation.MinLength, validation.MaxLength,
                        validation.RangeMin, validation.RangeMax, validation.Pattern,
                        errors);
                }
            }
        }

        return !hasErrors;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AddValidationError(
        List<ValidationError>? errors,
        string propertyName,
        int rowNumber,
        int columnIndex,
        string? columnName,
        string rule,
        string message,
        string? rawValue)
    {
        errors?.Add(new ValidationError
        {
            PropertyName = propertyName,
            ColumnName = columnName,
            RawValue = rawValue,
            Rule = rule,
            Message = message,
            RowNumber = rowNumber,
            ColumnIndex = columnIndex
        });

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNullValue(ReadOnlySpan<char> value, string[] nullValues)
    {
        foreach (var nullValue in nullValues)
        {
            if (value.SequenceEqual(nullValue.AsSpan()))
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNullValue(ReadOnlySpan<byte> value, byte[][] nullValues)
    {
        foreach (var nullValue in nullValues)
        {
            if (value.SequenceEqual(nullValue))
                return true;
        }

        return false;
    }

    private static byte[][] EncodeNullValues(IReadOnlyList<string> nullValues)
    {
        var encoded = new byte[nullValues.Count][];
        for (int i = 0; i < nullValues.Count; i++)
        {
            encoded[i] = Encoding.UTF8.GetBytes(nullValues[i]);
        }

        return encoded;
    }
}
