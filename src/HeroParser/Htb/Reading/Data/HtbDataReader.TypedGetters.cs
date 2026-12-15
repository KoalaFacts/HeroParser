using System.Buffers;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading.Data;

public sealed partial class HtbDataReader
{
    /// <inheritdoc />
    public override bool GetBoolean(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.Boolean)
            return cell.LowBits != 0;

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return val is bool b ? b : Convert.ToBoolean(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override byte GetByte(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.Byte)
            return unchecked((byte)cell.LowBits);

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return val is byte b ? b : Convert.ToByte(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (cell.IsNull)
            throw new InvalidCastException($"Column {ordinal} contains null data.");
        if (cell.Reference is not byte[] bytes)
            throw new InvalidCastException($"Cannot cast column {ordinal} value to byte[].");
        if (dataOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(dataOffset), "Data offset cannot be negative.");

        if (buffer is null)
            return bytes.LongLength;

        if (bufferOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(bufferOffset), "Buffer offset cannot be negative.");
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length), "Length cannot be negative.");
        if (bufferOffset + length > buffer.Length)
            throw new ArgumentException("Buffer is not large enough for the requested copy length.", nameof(buffer));

        if (dataOffset >= bytes.Length)
            return 0;

        int available = (int)Math.Min(length, bytes.Length - dataOffset);
        bytes.AsSpan((int)dataOffset, available).CopyTo(buffer.AsSpan(bufferOffset));
        return available;
    }

    /// <inheritdoc />
    public override char GetChar(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.Char)
            return (char)cell.LowBits;

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return val is char c ? c : Convert.ToChar(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        throw new NotSupportedException("Char array streaming is not supported by HtbDataReader.");
    }

    /// <inheritdoc />
    public override DateTime GetDateTime(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.DateTime)
            return DateTime.FromBinary(cell.LowBits);

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return val is DateTime dt ? dt : Convert.ToDateTime(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override decimal GetDecimal(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull)
        {
            switch (schema!.Columns[ordinal].DataType)
            {
                case HtbDataType.Decimal:
                    return cell.Decimal;
                case HtbDataType.Half:
                    return (decimal)(double)BitConverter.Int16BitsToHalf(unchecked((short)cell.LowBits));
                case HtbDataType.Int128:
                    return (decimal)new Int128(unchecked((ulong)cell.HighBits), unchecked((ulong)cell.LowBits));
                case HtbDataType.UInt128:
                    return (decimal)new UInt128(unchecked((ulong)cell.HighBits), unchecked((ulong)cell.LowBits));
                case HtbDataType.BigInteger:
                    return (decimal)cell.BigInteger;
                case HtbDataType.Unknown:
                case HtbDataType.Int32:
                case HtbDataType.Int64:
                case HtbDataType.Float:
                case HtbDataType.Double:
                case HtbDataType.Boolean:
                case HtbDataType.DateTime:
                case HtbDataType.String:
                case HtbDataType.Guid:
                case HtbDataType.FloatArray:
                case HtbDataType.DateTimeOffset:
                case HtbDataType.DateOnly:
                case HtbDataType.TimeOnly:
                case HtbDataType.TimeSpan:
                case HtbDataType.Int16:
                case HtbDataType.UInt16:
                case HtbDataType.Byte:
                case HtbDataType.SByte:
                case HtbDataType.UInt32:
                case HtbDataType.UInt64:
                case HtbDataType.Char:
                case HtbDataType.ByteArray:
                case HtbDataType.Uri:
                default:
                    break;
            }
        }

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return Convert.ToDecimal(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override double GetDouble(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull)
        {
            switch (schema!.Columns[ordinal].DataType)
            {
                case HtbDataType.Double:
                    return BitConverter.Int64BitsToDouble(cell.LowBits);
                case HtbDataType.Float:
                    return BitConverter.Int32BitsToSingle(unchecked((int)cell.LowBits));
                case HtbDataType.Half:
                    return (double)BitConverter.Int16BitsToHalf(unchecked((short)cell.LowBits));
                case HtbDataType.Int128:
                    return (double)new Int128(unchecked((ulong)cell.HighBits), unchecked((ulong)cell.LowBits));
                case HtbDataType.UInt128:
                    return (double)new UInt128(unchecked((ulong)cell.HighBits), unchecked((ulong)cell.LowBits));
                case HtbDataType.BigInteger:
                    return (double)cell.BigInteger;
                case HtbDataType.Unknown:
                case HtbDataType.Int32:
                case HtbDataType.Int64:
                case HtbDataType.Decimal:
                case HtbDataType.Boolean:
                case HtbDataType.DateTime:
                case HtbDataType.String:
                case HtbDataType.Guid:
                case HtbDataType.FloatArray:
                case HtbDataType.DateTimeOffset:
                case HtbDataType.DateOnly:
                case HtbDataType.TimeOnly:
                case HtbDataType.TimeSpan:
                case HtbDataType.Int16:
                case HtbDataType.UInt16:
                case HtbDataType.Byte:
                case HtbDataType.SByte:
                case HtbDataType.UInt32:
                case HtbDataType.UInt64:
                case HtbDataType.Char:
                case HtbDataType.ByteArray:
                case HtbDataType.Uri:
                default:
                    break;
            }
        }

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return Convert.ToDouble(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override float GetFloat(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.Float)
            return BitConverter.Int32BitsToSingle(unchecked((int)cell.LowBits));

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return val is float f ? f : Convert.ToSingle(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override Guid GetGuid(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull)
        {
            HtbDataType dataType = schema!.Columns[ordinal].DataType;
            if (dataType == HtbDataType.Guid)
                return cell.Guid;
            if (dataType == HtbDataType.String && cell.Reference is string s && Guid.TryParse(s, out Guid parsed))
                return parsed;
        }

        throw new InvalidCastException($"Cannot cast column {ordinal} value to Guid.");
    }

    /// <inheritdoc />
    public override short GetInt16(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.Int16)
            return unchecked((short)cell.LowBits);

        return Convert.ToInt16(cell.IsNull ? DBNull.Value : BoxCell(ordinal), CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override int GetInt32(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.Int32)
            return unchecked((int)cell.LowBits);

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return val is int i ? i : Convert.ToInt32(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override long GetInt64(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (!cell.IsNull && schema!.Columns[ordinal].DataType == HtbDataType.Int64)
            return cell.LowBits;

        object val = cell.IsNull ? DBNull.Value : BoxCell(ordinal);
        return val is long l ? l : Convert.ToInt64(val, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override string GetString(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        ref readonly RowCell cell = ref currentCells[ordinal];
        if (cell.IsNull)
            throw new InvalidCastException("Column contains null data.");

        return schema!.Columns[ordinal].DataType switch
        {
            HtbDataType.String => (string)cell.Reference!,
            HtbDataType.Uri => ((Uri)cell.Reference!).OriginalString,
            HtbDataType.ByteArray => Convert.ToBase64String((byte[])cell.Reference!),
            _ => Convert.ToString(BoxCell(ordinal), CultureInfo.InvariantCulture) ?? string.Empty
        };
    }

}
