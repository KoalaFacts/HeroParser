using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.Htbs.Writing;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.Conversion;

/// <summary>
/// Parses CSV cells and writes typed values into HTB binary records according to <see cref="CsvToHtbOptions"/>.
/// </summary>
internal readonly struct CsvToHtbCellConverter(CsvToHtbOptions options)
{
    private const int MAX_DIRECT_TEXT_LENGTH = 4096;

    internal void ConvertRow<T>(
        CsvRow<T> row,
        int rowNumber,
        int[] csvIndices,
        HtbSchema schema,
        HtbStreamWriter writer)
        where T : unmanaged, IEquatable<T>
    {
        int colCount = schema.Columns.Count;
        int maskLen = (colCount + 7) / 8;
        byte[]? rented = null;
        Span<byte> mask = maskLen <= 128
            ? stackalloc byte[maskLen]
            : (rented = ArrayPool<byte>.Shared.Rent(maskLen)).AsSpan(0, maskLen);
        try
        {
            mask.Clear();

            // 1. First pass: Determine nulls and write null mask
            for (int i = 0; i < colCount; i++)
            {
                var col = schema.Columns[i];
                int csvIdx = csvIndices[i];
                if (csvIdx < 0 || csvIdx >= row.ColumnCount)
                {
                    if (!col.IsNullable)
                    {
                        throw new HtbException(HtbErrorCode.SerializationError, $"Column '{col.Name}' is not nullable but is missing in the CSV row.");
                    }
                    mask[i / 8] |= (byte)(1 << (i % 8));
                    continue;
                }

                if (IsEmptyValue(row[csvIdx], col.DataType))
                {
                    if (!col.IsNullable)
                    {
                        throw new HtbException(HtbErrorCode.SerializationError, $"Column '{col.Name}' is not nullable but has an empty value in the CSV row.");
                    }
                    mask[i / 8] |= (byte)(1 << (i % 8));
                    continue;
                }
            }

            writer.WriteMask(mask);

            // 2. Second pass: Write present values
            for (int i = 0; i < colCount; i++)
            {
                int csvIdx = csvIndices[i];
                if (csvIdx < 0 || csvIdx >= row.ColumnCount)
                    continue;

                var rawCol = row[csvIdx];
                var col = schema.Columns[i];
                if (IsEmptyValue(rawCol, col.DataType))
                    continue;

                WriteCell(rawCol, rowNumber, col, writer);
            }
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    internal void WriteCell<T>(CsvColumn<T> rawCol, int rowNumber, HtbColumn col, HtbStreamWriter writer)
        where T : unmanaged, IEquatable<T>
    {
        // Typed values are parsed without their surrounding quotes ("42" is 42); strings and
        // vectors are fully unquoted with the configured quote and escape characters.
        var csvCol = new CsvColumn<T>(rawCol.Unquote(ToElement<T>(options.Quote)));

        switch (col.DataType)
        {
            case HtbDataType.Int32:
                if (!csvCol.TryParseInt32(out int i32))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Int32.");
                EnsureLosslessNumeric(csvCol, i32, rowNumber, col);
                writer.WriteInt32(i32);
                break;
            case HtbDataType.Int64:
                if (!csvCol.TryParseInt64(out long i64))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Int64.");
                EnsureLosslessNumeric(csvCol, i64, rowNumber, col);
                writer.WriteInt64(i64);
                break;
            case HtbDataType.Float:
                if (!csvCol.TryParseSingle(out float f32))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Float.");
                EnsureLosslessNumeric(csvCol, f32, rowNumber, col);
                writer.WriteFloat(f32);
                break;
            case HtbDataType.Double:
                if (!csvCol.TryParseDouble(out double f64))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Double.");
                EnsureLosslessNumeric(csvCol, f64, rowNumber, col);
                writer.WriteDouble(f64);
                break;
            case HtbDataType.Decimal:
                if (!csvCol.TryParseDecimal(out decimal dec))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Decimal.");
                EnsureLosslessNumeric(csvCol, dec, rowNumber, col);
                writer.WriteDecimal(dec);
                break;
            case HtbDataType.Boolean:
                if (!csvCol.TryParseBoolean(out bool b))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Boolean.");
                writer.WriteBoolean(b);
                break;
            case HtbDataType.DateTime:
                if (!csvCol.TryParseDateTime(out DateTime dt))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as DateTime.");
                if (options.RejectLossyNumericValues
                    && (dt.Kind != DateTimeKind.Unspecified || HasExplicitTimeZoneOffset(csvCol) || !HasCompleteDate(csvCol)))
                {
                    throw CreateLossyNumericException(rowNumber, col);
                }
                writer.WriteDateTime(dt);
                break;
            case HtbDataType.Guid:
                if (!csvCol.TryParseGuid(out Guid g))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Guid.");
                writer.WriteGuid(g);
                break;
            case HtbDataType.String:
                WriteText(rawCol, writer);
                break;
            case HtbDataType.FloatArray:
                writer.WriteFloatArray(Vectors.VectorParser.ParseFloats(UnquoteToString(rawCol)));
                break;
            case HtbDataType.DateTimeOffset:
                if (!csvCol.TryParseDateTimeOffset(out DateTimeOffset dto))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as DateTimeOffset.");
                if (options.RejectLossyNumericValues
                    && (!HasExplicitTimeZoneOffset(csvCol) || !HasExplicitDateBeforeOffset(csvCol)))
                {
                    throw CreateLossyNumericException(rowNumber, col);
                }
                writer.WriteDateTimeOffset(dto);
                break;
            case HtbDataType.DateOnly:
                if (!csvCol.TryParseDateOnly(out DateOnly dOnly))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as DateOnly.");
                if (options.RejectLossyNumericValues && !HasCompleteDate(csvCol))
                    throw CreateLossyNumericException(rowNumber, col);
                writer.WriteDateOnly(dOnly);
                break;
            case HtbDataType.TimeOnly:
                if (!csvCol.TryParseTimeOnly(out TimeOnly tOnly))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as TimeOnly.");
                writer.WriteTimeOnly(tOnly);
                break;
            case HtbDataType.TimeSpan:
                if (!csvCol.TryParseTimeSpan(out TimeSpan ts))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as TimeSpan.");
                writer.WriteTimeSpan(ts);
                break;
            case HtbDataType.Int16:
                if (!csvCol.TryParseInt16(out short i16))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Int16.");
                EnsureLosslessNumeric(csvCol, i16, rowNumber, col);
                writer.WriteInt16(i16);
                break;
            case HtbDataType.UInt16:
                if (!csvCol.TryParseUInt16(out ushort u16))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as UInt16.");
                EnsureLosslessNumeric(csvCol, u16, rowNumber, col);
                writer.WriteUInt16(u16);
                break;
            case HtbDataType.Byte:
                if (!csvCol.TryParseByte(out byte u8))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Byte.");
                EnsureLosslessNumeric(csvCol, u8, rowNumber, col);
                writer.WriteByte(u8);
                break;
            case HtbDataType.SByte:
                if (!csvCol.TryParseSByte(out sbyte i8))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as SByte.");
                EnsureLosslessNumeric(csvCol, i8, rowNumber, col);
                writer.WriteSByte(i8);
                break;
            case HtbDataType.UInt32:
                if (!csvCol.TryParseUInt32(out uint u32))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as UInt32.");
                EnsureLosslessNumeric(csvCol, u32, rowNumber, col);
                writer.WriteUInt32(u32);
                break;
            case HtbDataType.UInt64:
                if (!csvCol.TryParseUInt64(out ulong u64))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as UInt64.");
                EnsureLosslessNumeric(csvCol, u64, rowNumber, col);
                writer.WriteUInt64(u64);
                break;
            case HtbDataType.Char:
                {
                    string decodedChar = UnquoteToString(rawCol);
                    if (!Utf8SpanParser.TryParseCharSpan(decodedChar.AsSpan(), out char ch))
                        throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Char.");
                    writer.WriteChar(ch);
                }
                break;
            case HtbDataType.Half:
                if (!csvCol.TryParseHalf(out Half h))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Half.");
                EnsureLosslessNumeric(csvCol, h, rowNumber, col);
                writer.WriteHalf(h);
                break;
            case HtbDataType.Int128:
                if (!csvCol.TryParseInt128(out Int128 i128))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Int128.");
                EnsureLosslessNumeric(csvCol, i128, rowNumber, col);
                writer.WriteInt128(i128);
                break;
            case HtbDataType.UInt128:
                if (!csvCol.TryParseUInt128(out UInt128 u128))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as UInt128.");
                EnsureLosslessNumeric(csvCol, u128, rowNumber, col);
                writer.WriteUInt128(u128);
                break;
            case HtbDataType.ByteArray:
                if (!csvCol.TryParseBase64Bytes(out byte[]? bytes))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as ByteArray.");
                writer.WriteByteArray(bytes);
                break;
            case HtbDataType.BigInteger:
                if (!csvCol.TryParseBigInteger(out BigInteger bi))
                    throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as BigInteger.");
                EnsureLosslessNumeric(csvCol, bi, rowNumber, col);
                writer.WriteBigInteger(bi);
                break;
            case HtbDataType.Uri:
                {
                    string rawUri = UnquoteToString(rawCol);
                    if (!Uri.TryCreate(rawUri, UriKind.RelativeOrAbsolute, out Uri? uri))
                        throw new HtbException(HtbErrorCode.SerializationError, $"Failed to parse column '{col.Name}' value as Uri.");
                    writer.WriteUri(uri);
                }
                break;
            case HtbDataType.Unknown:
            default:
                throw new HtbException(HtbErrorCode.SerializationError, $"Unsupported column type: {col.DataType}");
        }
    }

    /// <summary>
    /// A field is empty (written as null) when it has no text, or when it is a non-string/non-URI typed value
    /// whose only text is a pair of quotes (<c>""</c>). A quoted empty <c>String</c> stays an empty string,
    /// a quoted empty <c>Uri</c> stays an empty relative URI, and a non-null empty <c>FloatArray</c> is written as <c>[]</c>.
    /// </summary>
    internal bool IsEmptyValue<T>(CsvColumn<T> column, HtbDataType dataType)
        where T : unmanaged, IEquatable<T>
    {
        if (column.IsEmpty)
            return true;
        if (dataType is HtbDataType.String or HtbDataType.Uri)
            return false;
        return column.Unquote(ToElement<T>(options.Quote)).IsEmpty;
    }

    /// <summary>Copies a field that needs no unescaping straight to the writer, without a string in between.</summary>
    private void WriteText<T>(CsvColumn<T> column, HtbStreamWriter writer)
        where T : unmanaged, IEquatable<T>
    {
        var quote = ToElement<T>(options.Quote);
        var text = column.Unquote(quote);
        bool isPlain = text.Length <= MAX_DIRECT_TEXT_LENGTH
            && !text.Contains(quote)
            && (options.EscapeCharacter is not char escape || !text.Contains(ToElement<T>(escape)));

        if (isPlain && typeof(T) == typeof(char))
        {
            writer.WriteText(MemoryMarshal.Cast<T, char>(text));
        }
        else if (isPlain && typeof(T) == typeof(byte) && Utf8.IsValid(MemoryMarshal.AsBytes(text)))
        {
            writer.WriteLengthPrefixedBytes(MemoryMarshal.AsBytes(text));
        }
        else
        {
            writer.WriteString(UnquoteToString(column));
        }
    }

    internal string UnquoteToString<T>(CsvColumn<T> column)
        where T : unmanaged, IEquatable<T>
    {
        var quote = ToElement<T>(options.Quote);
        return options.EscapeCharacter is char escape
            ? column.UnquoteToString(quote, ToElement<T>(escape))
            : column.UnquoteToString(quote);
    }

    internal void EnsureLosslessNumeric<T, TNum>(
        CsvColumn<T> csvCol,
        TNum parsed,
        int rowNumber,
        HtbColumn col)
        where T : unmanaged, IEquatable<T>
        where TNum : ISpanFormattable
    {
        if (!options.RejectLossyNumericValues)
            return;

        if (typeof(T) == typeof(byte) && parsed is IUtf8SpanFormattable utf8Formattable)
        {
            Span<byte> utf8Buf = stackalloc byte[64];
            if (utf8Formattable.TryFormat(utf8Buf, out int utf8Written, default, CultureInfo.InvariantCulture))
            {
                if (!utf8Buf[..utf8Written].SequenceEqual(MemoryMarshal.AsBytes(csvCol.Span)))
                    throw CreateLossyNumericException(rowNumber, col);
                return;
            }
        }

        Span<char> charBuf = stackalloc char[64];
        string? fallback = null;
        ReadOnlySpan<char> formatted = parsed.TryFormat(charBuf, out int written, default, CultureInfo.InvariantCulture)
            ? charBuf[..written]
            : (fallback = parsed.ToString(null, CultureInfo.InvariantCulture)).AsSpan();

        if (typeof(T) == typeof(char))
        {
            if (!formatted.SequenceEqual(MemoryMarshal.Cast<T, char>(csvCol.Span)))
                throw CreateLossyNumericException(rowNumber, col);
            return;
        }

        if (typeof(T) == typeof(byte))
        {
            ReadOnlySpan<byte> rawBytes = MemoryMarshal.AsBytes(csvCol.Span);
            int maxBytes = Encoding.UTF8.GetMaxByteCount(formatted.Length);
            if (maxBytes <= 128)
            {
                Span<byte> encoded = stackalloc byte[128];
                int byteCount = Encoding.UTF8.GetBytes(formatted, encoded);
                if (!encoded[..byteCount].SequenceEqual(rawBytes))
                    throw CreateLossyNumericException(rowNumber, col);
                return;
            }

            if (!string.Equals(fallback ?? formatted.ToString(), csvCol.ToString(), StringComparison.Ordinal))
                throw CreateLossyNumericException(rowNumber, col);
        }
    }

    internal static bool HasCompleteDate<T>(CsvColumn<T> csvCol)
        where T : unmanaged, IEquatable<T>
    {
        if (typeof(T) == typeof(char))
            return CsvSchemaInference.HasCompleteDate(MemoryMarshal.Cast<T, char>(csvCol.Span));

        if (typeof(T) == typeof(byte))
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(csvCol.Span);
            int maxChars = Encoding.UTF8.GetMaxCharCount(bytes.Length);
            if (maxChars <= 128)
            {
                Span<char> chars = stackalloc char[128];
                int written = Encoding.UTF8.GetChars(bytes, chars);
                return CsvSchemaInference.HasCompleteDate(chars[..written]);
            }

            return CsvSchemaInference.HasCompleteDate(Encoding.UTF8.GetString(bytes));
        }

        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    internal static bool HasExplicitDateBeforeOffset<T>(CsvColumn<T> csvCol)
        where T : unmanaged, IEquatable<T>
    {
        if (typeof(T) == typeof(char))
            return CsvSchemaInference.HasExplicitDateBeforeOffset(MemoryMarshal.Cast<T, char>(csvCol.Span));

        if (typeof(T) == typeof(byte))
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(csvCol.Span);
            int maxChars = Encoding.UTF8.GetMaxCharCount(bytes.Length);
            if (maxChars <= 128)
            {
                Span<char> chars = stackalloc char[128];
                int written = Encoding.UTF8.GetChars(bytes, chars);
                return CsvSchemaInference.HasExplicitDateBeforeOffset(chars[..written]);
            }

            return CsvSchemaInference.HasExplicitDateBeforeOffset(Encoding.UTF8.GetString(bytes));
        }

        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    internal static bool HasExplicitTimeZoneOffset<T>(CsvColumn<T> csvCol)
        where T : unmanaged, IEquatable<T>
    {
        if (typeof(T) == typeof(char))
        {
            ReadOnlySpan<char> trimmed = MemoryMarshal.Cast<T, char>(csvCol.Span).TrimEnd();
            if (trimmed.IsEmpty)
                return false;

            if (trimmed[^1] is 'Z' or 'z' || trimmed.Contains('+'))
                return true;

            int lastDash = trimmed.LastIndexOf('-');
            return lastDash > 0 && trimmed[..lastDash].Contains(':');
        }

        if (typeof(T) == typeof(byte))
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(csvCol.Span);
            int end = bytes.Length;
            while (end > 0 && bytes[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                end--;

            ReadOnlySpan<byte> trimmed = bytes[..end];
            if (trimmed.IsEmpty)
                return false;

            if (trimmed[^1] is (byte)'Z' or (byte)'z' || trimmed.Contains((byte)'+'))
                return true;

            int lastDash = trimmed.LastIndexOf((byte)'-');
            return lastDash > 0 && trimmed[..lastDash].Contains((byte)':');
        }

        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    private static HtbException CreateLossyNumericException(int rowNumber, HtbColumn col)
        => new(
            HtbErrorCode.SerializationError,
            $"CSV row {rowNumber} column '{col.Name}' value cannot be losslessly represented as {col.DataType}.");

    private static T ToElement<T>(char value)
        where T : unmanaged, IEquatable<T>
    {
        if (typeof(T) == typeof(char))
            return (T)(object)value;
        if (typeof(T) == typeof(byte))
            return (T)(object)(byte)value;
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }
}
