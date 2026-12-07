using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using HeroParser.Htbs.Records;
using HeroParser.Internal;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// Writes individual planned or dynamic DataReader column values into an <see cref="HtbStreamWriter"/>.
/// </summary>
internal readonly struct HtbDataReaderValueWriter
{
    internal static void WritePlannedColumnValue(
        IDataRecord reader,
        int ordinal,
        DataReaderColumnKind kind,
        HtbStreamWriter writer,
        HtbColumn column,
        ref byte maskByte)
    {
        switch (column.DataType, kind)
        {
            case (HtbDataType.Int32, DataReaderColumnKind.Int32):
                writer.WriteInt32(reader.GetInt32(ordinal));
                return;
            case (HtbDataType.Int64, DataReaderColumnKind.Int64):
                writer.WriteInt64(reader.GetInt64(ordinal));
                return;
            case (HtbDataType.Int16, DataReaderColumnKind.Int16):
                writer.WriteInt16(reader.GetInt16(ordinal));
                return;
            case (HtbDataType.Byte, DataReaderColumnKind.Byte):
                writer.WriteByte(reader.GetByte(ordinal));
                return;
            case (HtbDataType.Float, DataReaderColumnKind.Single):
                writer.WriteFloat(reader.GetFloat(ordinal));
                return;
            case (HtbDataType.Double, DataReaderColumnKind.Double):
                writer.WriteDouble(reader.GetDouble(ordinal));
                return;
            case (HtbDataType.Decimal, DataReaderColumnKind.Decimal):
                writer.WriteDecimal(reader.GetDecimal(ordinal));
                return;
            case (HtbDataType.Boolean, DataReaderColumnKind.Boolean):
                writer.WriteBoolean(reader.GetBoolean(ordinal));
                return;
            case (HtbDataType.Char, DataReaderColumnKind.Char):
                writer.WriteChar(reader.GetChar(ordinal));
                return;
            case (HtbDataType.DateTime, DataReaderColumnKind.DateTime):
                writer.WriteDateTime(reader.GetDateTime(ordinal));
                return;
            case (HtbDataType.Guid, DataReaderColumnKind.Guid):
                writer.WriteGuid(reader.GetGuid(ordinal));
                return;
            case (HtbDataType.String, DataReaderColumnKind.String):
                writer.WriteString(reader.GetString(ordinal));
                return;
            default:
                object? val = reader.GetValue(ordinal);
                if (val is null or DBNull)
                {
                    if (!column.IsNullable)
                    {
                        throw new HtbException(
                            HtbErrorCode.SerializationError,
                            $"Column '{column.Name}' is not nullable but DataReader returned null.");
                    }
                    maskByte |= (byte)(1 << (ordinal % 8));
                    return;
                }
                WriteColumnValue(writer, column.DataType, val);
                return;
        }
    }

    internal static async ValueTask WritePlannedColumnValueAsync(
        DbDataReader reader,
        int ordinal,
        DataReaderColumnKind kind,
        HtbStreamWriter writer,
        HtbColumn column,
        byte[] mask,
        CancellationToken cancellationToken)
    {
        switch (column.DataType, kind)
        {
            case (HtbDataType.Int32, DataReaderColumnKind.Int32):
                writer.WriteInt32(await reader.GetFieldValueAsync<int>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Int64, DataReaderColumnKind.Int64):
                writer.WriteInt64(await reader.GetFieldValueAsync<long>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Int16, DataReaderColumnKind.Int16):
                writer.WriteInt16(await reader.GetFieldValueAsync<short>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Byte, DataReaderColumnKind.Byte):
                writer.WriteByte(await reader.GetFieldValueAsync<byte>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Float, DataReaderColumnKind.Single):
                writer.WriteFloat(await reader.GetFieldValueAsync<float>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Double, DataReaderColumnKind.Double):
                writer.WriteDouble(await reader.GetFieldValueAsync<double>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Decimal, DataReaderColumnKind.Decimal):
                writer.WriteDecimal(await reader.GetFieldValueAsync<decimal>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Boolean, DataReaderColumnKind.Boolean):
                writer.WriteBoolean(await reader.GetFieldValueAsync<bool>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Char, DataReaderColumnKind.Char):
                writer.WriteChar(await reader.GetFieldValueAsync<char>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.DateTime, DataReaderColumnKind.DateTime):
                writer.WriteDateTime(await reader.GetFieldValueAsync<DateTime>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.Guid, DataReaderColumnKind.Guid):
                writer.WriteGuid(await reader.GetFieldValueAsync<Guid>(ordinal, cancellationToken).ConfigureAwait(false));
                return;
            case (HtbDataType.String, DataReaderColumnKind.String):
                {
                    string? s = await reader.GetFieldValueAsync<string?>(ordinal, cancellationToken).ConfigureAwait(false);
                    if (s is null)
                    {
                        if (!column.IsNullable)
                        {
                            throw new HtbException(
                                HtbErrorCode.SerializationError,
                                $"Column '{column.Name}' is not nullable but DataReader returned null.");
                        }
                        mask[ordinal / 8] |= (byte)(1 << (ordinal % 8));
                        return;
                    }
                    writer.WriteString(s);
                }
                return;
            default:
                object? val = await reader.GetFieldValueAsync<object?>(ordinal, cancellationToken).ConfigureAwait(false);
                if (val is null or DBNull)
                {
                    if (!column.IsNullable)
                    {
                        throw new HtbException(
                            HtbErrorCode.SerializationError,
                            $"Column '{column.Name}' is not nullable but DataReader returned null.");
                    }
                    mask[ordinal / 8] |= (byte)(1 << (ordinal % 8));
                    return;
                }
                WriteColumnValue(writer, column.DataType, val);
                return;
        }
    }

    internal static void WriteColumnValue(HtbStreamWriter writer, HtbDataType dataType, object val)
    {
        switch (dataType)
        {
            case HtbDataType.Int32:
                writer.WriteInt32(val is int i ? i : Convert.ToInt32(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Int64:
                writer.WriteInt64(val is long l ? l : Convert.ToInt64(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Float:
                writer.WriteFloat(val is float f ? f : Convert.ToSingle(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Double:
                writer.WriteDouble(val is double d ? d : Convert.ToDouble(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Decimal:
                writer.WriteDecimal(val is decimal dec ? dec : Convert.ToDecimal(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Boolean:
                writer.WriteBoolean(val is bool b ? b : Convert.ToBoolean(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.DateTime:
                writer.WriteDateTime(val is DateTime dt ? dt : Convert.ToDateTime(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.DateTimeOffset:
                writer.WriteDateTimeOffset(val switch
                {
                    DateTimeOffset dto => dto,
                    DateTime dtVal => new DateTimeOffset(dtVal),
                    _ => DateTimeOffset.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, CultureInfo.InvariantCulture)
                });
                break;
            case HtbDataType.DateOnly:
                writer.WriteDateOnly(val switch
                {
                    DateOnly dOnly => dOnly,
                    DateTime dtVal => DateOnly.FromDateTime(dtVal),
                    _ => DateOnly.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, CultureInfo.InvariantCulture)
                });
                break;
            case HtbDataType.TimeOnly:
                writer.WriteTimeOnly(val switch
                {
                    TimeOnly tOnly => tOnly,
                    DateTime dtVal => TimeOnly.FromDateTime(dtVal),
                    TimeSpan tsVal => TimeOnly.FromTimeSpan(tsVal),
                    _ => TimeOnly.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, CultureInfo.InvariantCulture)
                });
                break;
            case HtbDataType.TimeSpan:
                writer.WriteTimeSpan(val is TimeSpan ts ? ts : TimeSpan.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Int16:
                writer.WriteInt16(val is short i16 ? i16 : Convert.ToInt16(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.UInt16:
                writer.WriteUInt16(val is ushort u16 ? u16 : Convert.ToUInt16(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Byte:
                writer.WriteByte(val is byte u8 ? u8 : Convert.ToByte(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.SByte:
                writer.WriteSByte(val is sbyte i8 ? i8 : Convert.ToSByte(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.UInt32:
                writer.WriteUInt32(val is uint u32 ? u32 : Convert.ToUInt32(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.UInt64:
                writer.WriteUInt64(val is ulong u64 ? u64 : Convert.ToUInt64(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Char:
                writer.WriteChar(val is char c ? c : Convert.ToChar(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Half:
                writer.WriteHalf(val is Half h ? h : (Half)Convert.ToDouble(val, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Int128:
                writer.WriteInt128(val is Int128 i128 ? i128 : Int128.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.UInt128:
                writer.WriteUInt128(val is UInt128 u128 ? u128 : UInt128.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.ByteArray:
                if (val is byte[] byteArr)
                {
                    writer.WriteByteArray(byteArr);
                }
                else
                {
                    string text = Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
                    if (!Utf8SpanParser.TryParseBase64Chars(text.AsSpan(), out byte[]? parsedBytes))
                        throw new FormatException($"Invalid base64 string '{text}'.");
                    writer.WriteByteArray(parsedBytes);
                }
                break;
            case HtbDataType.BigInteger:
                writer.WriteBigInteger(val is BigInteger bi ? bi : BigInteger.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, CultureInfo.InvariantCulture));
                break;
            case HtbDataType.Uri:
                writer.WriteUri(val is Uri uri ? uri : new Uri(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty, UriKind.RelativeOrAbsolute));
                break;
            case HtbDataType.Guid:
                writer.WriteGuid(val is Guid g ? g : Guid.Parse(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty));
                break;
            case HtbDataType.String:
                string str = val switch
                {
                    string s => s,
                    Uri uriVal => uriVal.OriginalString,
                    byte[] raw => raw.Length == 0 ? Utf8SpanParser.EMPTY_BASE64_TOKEN : Convert.ToBase64String(raw),
                    IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
                    _ => val.ToString() ?? string.Empty
                };
                writer.WriteString(str);
                break;
            case HtbDataType.FloatArray:
                if (val is float[] arr)
                    writer.WriteFloatArray(arr);
                else
                    throw new HtbException(HtbErrorCode.SerializationError, $"Expected float[] for FloatArray column, got {val.GetType().Name}.");
                break;
            case HtbDataType.Unknown:
            default:
                throw new HtbException(HtbErrorCode.SerializationError, $"Unsupported column type: {dataType}");
        }
    }
}
