using System.Data;
using System.Data.Common;
using HeroParser.Conversion;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;

namespace HeroParser.FixedWidths.Writing;

internal struct BufferedCellValue
{
    public DataReaderColumnKind Kind;
    public bool IsNull;
    public long Int64Value;
    public float SingleValue;
    public double DoubleValue;
    public decimal DecimalValue;
    public DateTime DateTimeValue;
    public Guid GuidValue;
    public object? ObjectValue;

    public static BufferedCellValue Null(DataReaderColumnKind kind) => new() { Kind = kind, IsNull = true };

    public static BufferedCellValue FromObject(DataReaderColumnKind kind, object? value)
        => value is null or DBNull
            ? new() { Kind = kind, IsNull = true }
            : new() { Kind = kind, ObjectValue = value };

    public static BufferedCellValue FromInt64(DataReaderColumnKind kind, long value)
        => new() { Kind = kind, Int64Value = value };

    public static BufferedCellValue FromSingle(float value)
        => new() { Kind = DataReaderColumnKind.Single, SingleValue = value };

    public static BufferedCellValue FromDouble(double value)
        => new() { Kind = DataReaderColumnKind.Double, DoubleValue = value };

    public static BufferedCellValue FromDecimal(decimal value)
        => new() { Kind = DataReaderColumnKind.Decimal, DecimalValue = value };

    public static BufferedCellValue FromDateTime(DateTime value)
        => new() { Kind = DataReaderColumnKind.DateTime, DateTimeValue = value };

    public static BufferedCellValue FromGuid(Guid value)
        => new() { Kind = DataReaderColumnKind.Guid, GuidValue = value };
}

/// <summary>
/// Reads and writes individual typed or buffered cells from <see cref="IDataReader"/> and <see cref="DbDataReader"/> instances into fixed-width writers.
/// </summary>
internal readonly struct FixedWidthDataReaderCellWriter
{
    internal static void WriteSequentialCell(
        FixedWidthStreamWriter fixedWriter,
        IDataReader reader,
        int ordinal,
        DataReaderColumnKind kind,
        FixedWidthFieldDefinition col,
        string nullValue)
    {
        switch (kind)
        {
            case DataReaderColumnKind.String:
                {
                    object? raw = reader.GetValue(ordinal);
                    if (raw is null or DBNull)
                        fixedWriter.WriteField(nullValue, col.Width, col.Alignment, col.PadChar);
                    else if (raw is string str)
                        fixedWriter.WriteField(str, col.Width, col.Alignment, col.PadChar);
                    else
                        fixedWriter.WriteField(raw, col.Width, col.Alignment, col.PadChar);
                }
                break;
            case DataReaderColumnKind.Object:
                {
                    object? raw = reader.GetValue(ordinal);
                    fixedWriter.WriteField(raw is DBNull ? null : raw, col.Width, col.Alignment, col.PadChar);
                }
                break;
            case DataReaderColumnKind.Int32:
                fixedWriter.WriteField(reader.GetInt32(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Int64:
                fixedWriter.WriteField(reader.GetInt64(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Int16:
                fixedWriter.WriteInt16Field(reader.GetInt16(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Byte:
                fixedWriter.WriteByteField(reader.GetByte(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Single:
                fixedWriter.WriteFloatField(reader.GetFloat(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Double:
                fixedWriter.WriteField(reader.GetDouble(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Decimal:
                fixedWriter.WriteField(reader.GetDecimal(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Boolean:
                fixedWriter.WriteField(reader.GetBoolean(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.DateTime:
                fixedWriter.WriteField(reader.GetDateTime(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Guid:
                fixedWriter.WriteField(reader.GetGuid(ordinal), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Char:
                {
                    Span<char> chBuf = [reader.GetChar(ordinal)];
                    fixedWriter.WriteField(chBuf, col.Width, col.Alignment, col.PadChar);
                }
                break;
            default:
                break;
        }
    }

    internal static async ValueTask WriteSequentialCellAsyncFieldValues(
        FixedWidthAsyncStreamWriter fixedWriter,
        DbDataReader reader,
        int ordinal,
        DataReaderColumnKind kind,
        FixedWidthFieldDefinition col,
        string nullValue,
        string? numberFormat,
        string? dateTimeFormat,
        CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case DataReaderColumnKind.String:
                {
                    string? str = await reader.GetFieldValueAsync<string?>(ordinal, cancellationToken).ConfigureAwait(false);
                    if (str is null)
                        await fixedWriter.WriteFieldAsync(nullValue.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
                    else
                        await fixedWriter.WriteFieldAsync(str.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
                }
                break;
            case DataReaderColumnKind.Object:
                {
                    object? raw = await reader.GetFieldValueAsync<object?>(ordinal, cancellationToken).ConfigureAwait(false);
                    await fixedWriter.WriteFieldAsync(raw is DBNull ? null : raw, col.Width, col.Alignment, col.PadChar, null, cancellationToken).ConfigureAwait(false);
                }
                break;
            case DataReaderColumnKind.Int32:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<int>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Int64:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<long>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Int16:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<short>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Byte:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<byte>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Single:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<float>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Double:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<double>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Decimal:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<decimal>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Boolean:
                await fixedWriter.WriteBoolFieldAsync(await reader.GetFieldValueAsync<bool>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.DateTime:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<DateTime>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, dateTimeFormat, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Guid:
                await fixedWriter.WriteSpanFormattableFieldAsync(await reader.GetFieldValueAsync<Guid>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, format: null, cancellationToken).ConfigureAwait(false);
                break;
            case DataReaderColumnKind.Char:
                await fixedWriter.WriteCharFieldAsync(await reader.GetFieldValueAsync<char>(ordinal, cancellationToken).ConfigureAwait(false), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
                break;
            default:
                break;
        }
    }

    internal static ValueTask WriteSequentialCellSyncFieldValuesAsync(
        FixedWidthAsyncStreamWriter fixedWriter,
        DbDataReader reader,
        int ordinal,
        DataReaderColumnKind kind,
        FixedWidthFieldDefinition col,
        string nullValue,
        string? numberFormat,
        string? dateTimeFormat,
        CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case DataReaderColumnKind.String:
                {
                    object? raw = reader.GetValue(ordinal);
                    if (raw is null or DBNull)
                        return fixedWriter.WriteFieldAsync(nullValue.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken);
                    if (raw is string str)
                        return fixedWriter.WriteFieldAsync(str.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken);
                    return fixedWriter.WriteFieldAsync(raw, col.Width, col.Alignment, col.PadChar, null, cancellationToken);
                }
            case DataReaderColumnKind.Object:
                {
                    object? raw = reader.GetValue(ordinal);
                    return fixedWriter.WriteFieldAsync(raw is DBNull ? null : raw, col.Width, col.Alignment, col.PadChar, null, cancellationToken);
                }
            case DataReaderColumnKind.Int32:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetInt32(ordinal), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken);
            case DataReaderColumnKind.Int64:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetInt64(ordinal), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken);
            case DataReaderColumnKind.Int16:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetInt16(ordinal), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken);
            case DataReaderColumnKind.Byte:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetByte(ordinal), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken);
            case DataReaderColumnKind.Single:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetFloat(ordinal), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken);
            case DataReaderColumnKind.Double:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetDouble(ordinal), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken);
            case DataReaderColumnKind.Decimal:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetDecimal(ordinal), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken);
            case DataReaderColumnKind.Boolean:
                return fixedWriter.WriteBoolFieldAsync(reader.GetBoolean(ordinal), col.Width, col.Alignment, col.PadChar, cancellationToken);
            case DataReaderColumnKind.DateTime:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetDateTime(ordinal), col.Width, col.Alignment, col.PadChar, dateTimeFormat, cancellationToken);
            case DataReaderColumnKind.Guid:
                return fixedWriter.WriteSpanFormattableFieldAsync(reader.GetGuid(ordinal), col.Width, col.Alignment, col.PadChar, format: null, cancellationToken);
            case DataReaderColumnKind.Char:
                return fixedWriter.WriteCharFieldAsync(reader.GetChar(ordinal), col.Width, col.Alignment, col.PadChar, cancellationToken);
            default:
                return ValueTask.CompletedTask;
        }
    }

    internal static BufferedCellValue ReadBufferedCell(IDataReader reader, int ordinal, DataReaderColumnKind kind)
    {
        if (kind is not (DataReaderColumnKind.String or DataReaderColumnKind.Object) && reader.IsDBNull(ordinal))
            return BufferedCellValue.Null(kind);

        return ReadBufferedCellUnchecked(reader, ordinal, kind);
    }

    internal static async ValueTask<BufferedCellValue> ReadBufferedCellAsync(
        DbDataReader reader,
        int ordinal,
        DataReaderColumnKind kind,
        bool useAsyncFieldValues,
        CancellationToken cancellationToken)
    {
        if (await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false))
            return BufferedCellValue.Null(kind);

        if (useAsyncFieldValues)
        {
            return kind switch
            {
                DataReaderColumnKind.String => BufferedCellValue.FromObject(kind, await reader.GetFieldValueAsync<string?>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Object => BufferedCellValue.FromObject(kind, await reader.GetFieldValueAsync<object?>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Int32 => BufferedCellValue.FromInt64(kind, await reader.GetFieldValueAsync<int>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Int64 => BufferedCellValue.FromInt64(kind, await reader.GetFieldValueAsync<long>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Int16 => BufferedCellValue.FromInt64(kind, await reader.GetFieldValueAsync<short>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Byte => BufferedCellValue.FromInt64(kind, await reader.GetFieldValueAsync<byte>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Single => BufferedCellValue.FromSingle(await reader.GetFieldValueAsync<float>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Double => BufferedCellValue.FromDouble(await reader.GetFieldValueAsync<double>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Decimal => BufferedCellValue.FromDecimal(await reader.GetFieldValueAsync<decimal>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Boolean => BufferedCellValue.FromInt64(kind, await reader.GetFieldValueAsync<bool>(ordinal, cancellationToken).ConfigureAwait(false) ? 1L : 0L),
                DataReaderColumnKind.DateTime => BufferedCellValue.FromDateTime(await reader.GetFieldValueAsync<DateTime>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Guid => BufferedCellValue.FromGuid(await reader.GetFieldValueAsync<Guid>(ordinal, cancellationToken).ConfigureAwait(false)),
                DataReaderColumnKind.Char => BufferedCellValue.FromInt64(kind, await reader.GetFieldValueAsync<char>(ordinal, cancellationToken).ConfigureAwait(false)),
                _ => BufferedCellValue.Null(kind)
            };
        }

        return ReadBufferedCellUnchecked(reader, ordinal, kind);
    }

    internal static void WriteBufferedCell(
        FixedWidthStreamWriter fixedWriter,
        in BufferedCellValue cell,
        FixedWidthFieldDefinition col,
        string nullValue)
    {
        if (cell.IsNull)
        {
            fixedWriter.WriteField(
                cell.Kind == DataReaderColumnKind.Object ? null : nullValue,
                col.Width,
                col.Alignment,
                col.PadChar);
            return;
        }

        switch (cell.Kind)
        {
            case DataReaderColumnKind.String:
                if (cell.ObjectValue is string str)
                    fixedWriter.WriteField(str, col.Width, col.Alignment, col.PadChar);
                else
                    fixedWriter.WriteField(cell.ObjectValue, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Object:
                fixedWriter.WriteField(cell.ObjectValue, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Int32:
                fixedWriter.WriteField(unchecked((int)cell.Int64Value), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Int64:
                fixedWriter.WriteField(cell.Int64Value, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Int16:
                fixedWriter.WriteInt16Field(unchecked((short)cell.Int64Value), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Byte:
                fixedWriter.WriteByteField(unchecked((byte)cell.Int64Value), col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Single:
                fixedWriter.WriteFloatField(cell.SingleValue, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Double:
                fixedWriter.WriteField(cell.DoubleValue, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Decimal:
                fixedWriter.WriteField(cell.DecimalValue, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Boolean:
                fixedWriter.WriteField(cell.Int64Value != 0, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.DateTime:
                fixedWriter.WriteField(cell.DateTimeValue, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Guid:
                fixedWriter.WriteField(cell.GuidValue, col.Width, col.Alignment, col.PadChar);
                break;
            case DataReaderColumnKind.Char:
                {
                    Span<char> chBuf = [unchecked((char)cell.Int64Value)];
                    fixedWriter.WriteField(chBuf, col.Width, col.Alignment, col.PadChar);
                }
                break;
            default:
                break;
        }
    }

    internal static ValueTask WriteBufferedCellAsync(
        FixedWidthAsyncStreamWriter fixedWriter,
        BufferedCellValue cell,
        FixedWidthFieldDefinition col,
        string nullValue,
        string? numberFormat,
        string? dateTimeFormat,
        CancellationToken cancellationToken)
    {
        if (cell.IsNull)
        {
            return cell.Kind == DataReaderColumnKind.Object
                ? fixedWriter.WriteFieldAsync(null, col.Width, col.Alignment, col.PadChar, null, cancellationToken)
                : fixedWriter.WriteFieldAsync(nullValue.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken);
        }

        return cell.Kind switch
        {
            DataReaderColumnKind.String => cell.ObjectValue is string str
                ? fixedWriter.WriteFieldAsync(str.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken)
                : fixedWriter.WriteFieldAsync(cell.ObjectValue, col.Width, col.Alignment, col.PadChar, null, cancellationToken),
            DataReaderColumnKind.Object => fixedWriter.WriteFieldAsync(cell.ObjectValue, col.Width, col.Alignment, col.PadChar, null, cancellationToken),
            DataReaderColumnKind.Int32 => fixedWriter.WriteSpanFormattableFieldAsync(unchecked((int)cell.Int64Value), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken),
            DataReaderColumnKind.Int64 => fixedWriter.WriteSpanFormattableFieldAsync(cell.Int64Value, col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken),
            DataReaderColumnKind.Int16 => fixedWriter.WriteSpanFormattableFieldAsync(unchecked((short)cell.Int64Value), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken),
            DataReaderColumnKind.Byte => fixedWriter.WriteSpanFormattableFieldAsync(unchecked((byte)cell.Int64Value), col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken),
            DataReaderColumnKind.Single => fixedWriter.WriteSpanFormattableFieldAsync(cell.SingleValue, col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken),
            DataReaderColumnKind.Double => fixedWriter.WriteSpanFormattableFieldAsync(cell.DoubleValue, col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken),
            DataReaderColumnKind.Decimal => fixedWriter.WriteSpanFormattableFieldAsync(cell.DecimalValue, col.Width, col.Alignment, col.PadChar, numberFormat, cancellationToken),
            DataReaderColumnKind.Boolean => fixedWriter.WriteBoolFieldAsync(cell.Int64Value != 0, col.Width, col.Alignment, col.PadChar, cancellationToken),
            DataReaderColumnKind.DateTime => fixedWriter.WriteSpanFormattableFieldAsync(cell.DateTimeValue, col.Width, col.Alignment, col.PadChar, dateTimeFormat, cancellationToken),
            DataReaderColumnKind.Guid => fixedWriter.WriteSpanFormattableFieldAsync(cell.GuidValue, col.Width, col.Alignment, col.PadChar, format: null, cancellationToken),
            DataReaderColumnKind.Char => fixedWriter.WriteCharFieldAsync(unchecked((char)cell.Int64Value), col.Width, col.Alignment, col.PadChar, cancellationToken),
            _ => ValueTask.CompletedTask
        };
    }

    private static BufferedCellValue ReadBufferedCellUnchecked(IDataRecord reader, int ordinal, DataReaderColumnKind kind)
    {
        return kind switch
        {
            DataReaderColumnKind.String => BufferedCellValue.FromObject(kind, reader.GetValue(ordinal)),
            DataReaderColumnKind.Object => BufferedCellValue.FromObject(kind, reader.GetValue(ordinal)),
            DataReaderColumnKind.Int32 => BufferedCellValue.FromInt64(kind, reader.GetInt32(ordinal)),
            DataReaderColumnKind.Int64 => BufferedCellValue.FromInt64(kind, reader.GetInt64(ordinal)),
            DataReaderColumnKind.Int16 => BufferedCellValue.FromInt64(kind, reader.GetInt16(ordinal)),
            DataReaderColumnKind.Byte => BufferedCellValue.FromInt64(kind, reader.GetByte(ordinal)),
            DataReaderColumnKind.Single => BufferedCellValue.FromSingle(reader.GetFloat(ordinal)),
            DataReaderColumnKind.Double => BufferedCellValue.FromDouble(reader.GetDouble(ordinal)),
            DataReaderColumnKind.Decimal => BufferedCellValue.FromDecimal(reader.GetDecimal(ordinal)),
            DataReaderColumnKind.Boolean => BufferedCellValue.FromInt64(kind, reader.GetBoolean(ordinal) ? 1L : 0L),
            DataReaderColumnKind.DateTime => BufferedCellValue.FromDateTime(reader.GetDateTime(ordinal)),
            DataReaderColumnKind.Guid => BufferedCellValue.FromGuid(reader.GetGuid(ordinal)),
            DataReaderColumnKind.Char => BufferedCellValue.FromInt64(kind, reader.GetChar(ordinal)),
            _ => BufferedCellValue.Null(kind)
        };
    }
}
