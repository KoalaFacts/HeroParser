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
    private void EnsureHeaderInitialized()
    {
        if (headerInitialized)
            return;

        HtbSchema headerSchema = streamReader.ParseHeader();
        schema = schemaOverride ?? headerSchema;
        BuildOrdinalLookup(schema);
        headerInitialized = true;
    }

    private async Task EnsureHeaderInitializedAsync(CancellationToken cancellationToken)
    {
        if (headerInitialized)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        HtbSchema headerSchema = await streamReader.ParseHeaderAsync(cancellationToken).ConfigureAwait(false);
        schema = schemaOverride ?? headerSchema;
        BuildOrdinalLookup(schema);
        headerInitialized = true;
    }

    private void BuildOrdinalLookup(HtbSchema parsedSchema)
    {
        int colCount = parsedSchema.Columns.Count;
        var exact = new Dictionary<string, int>(colCount, StringComparer.Ordinal);
        var caseInsensitive = new Dictionary<string, int>(colCount, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < colCount; i++)
        {
            string colName = parsedSchema.Columns[i].Name;
            exact.TryAdd(colName, i);
            caseInsensitive.TryAdd(colName, i);
        }
        exactOrdinals = exact;
        caseInsensitiveOrdinals = caseInsensitive;
        currentCells = new RowCell[colCount];
        maskBuffer = new byte[(colCount + 7) / 8];
    }

    private bool TryReadNextRow()
    {
        int colCount = schema!.Columns.Count;
        Span<byte> mask = maskBuffer;

        while (streamReader.RecordsRead < options.MaxRowCount)
        {
            if (streamReader.IsEndOfStream())
                return false;

            streamReader.ReadMask(mask);
            for (int i = 0; i < colCount; i++)
            {
                HtbColumn column = schema.Columns[i];
                bool isNull = (mask[i / 8] & (1 << (i % 8))) != 0;
                if (isNull)
                {
                    if (!column.IsNullable)
                        throw new HtbException(HtbErrorCode.CorruptData, $"Column '{column.Name}' is not nullable but null was read.");
                    currentCells[i] = new RowCell { IsNull = true };
                }
                else
                {
                    ReadColumnCell(i, column.DataType);
                }
            }

            streamReader.IncrementRecordCount();
            if (streamReader.RecordsRead <= options.SkipRows)
                continue;

            return true;
        }

        if (!streamReader.IsEndOfStream())
        {
            throw new HtbException(
                HtbErrorCode.LimitExceeded,
                $"MaxRowCount limit of {options.MaxRowCount} was exceeded.");
        }

        return false;
    }

    private async ValueTask<bool> TryReadNextRowAsync(CancellationToken cancellationToken)
    {
        int colCount = schema!.Columns.Count;

        while (streamReader.RecordsRead < options.MaxRowCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await streamReader.IsEndOfStreamAsync(cancellationToken).ConfigureAwait(false))
                return false;

            await streamReader.ReadMaskAsync(maskBuffer, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < colCount; i++)
            {
                HtbColumn column = schema.Columns[i];
                bool isNull = (maskBuffer[i / 8] & (1 << (i % 8))) != 0;
                if (isNull)
                {
                    if (!column.IsNullable)
                        throw new HtbException(HtbErrorCode.CorruptData, $"Column '{column.Name}' is not nullable but null was read.");
                    currentCells[i] = new RowCell { IsNull = true };
                }
                else
                {
                    await ReadColumnCellAsync(i, column.DataType, cancellationToken).ConfigureAwait(false);
                }
            }

            streamReader.IncrementRecordCount();
            if (streamReader.RecordsRead <= options.SkipRows)
                continue;

            return true;
        }

        if (!await streamReader.IsEndOfStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new HtbException(
                HtbErrorCode.LimitExceeded,
                $"MaxRowCount limit of {options.MaxRowCount} was exceeded.");
        }

        return false;
    }

    private void ReadColumnCell(int ordinal, HtbDataType dataType)
    {
        ref RowCell cell = ref currentCells[ordinal];
        cell = default;

        switch (dataType)
        {
            case HtbDataType.Int32:
                cell.LowBits = streamReader.ReadInt32();
                break;
            case HtbDataType.Int64:
                cell.LowBits = streamReader.ReadInt64();
                break;
            case HtbDataType.Float:
                cell.LowBits = BitConverter.SingleToInt32Bits(streamReader.ReadFloat());
                break;
            case HtbDataType.Double:
                cell.LowBits = BitConverter.DoubleToInt64Bits(streamReader.ReadDouble());
                break;
            case HtbDataType.Decimal:
                cell.Decimal = streamReader.ReadDecimal();
                break;
            case HtbDataType.Boolean:
                cell.LowBits = streamReader.ReadBoolean() ? 1L : 0L;
                break;
            case HtbDataType.DateTime:
                cell.LowBits = streamReader.ReadDateTime().ToBinary();
                break;
            case HtbDataType.String:
                cell.Reference = streamReader.ReadString();
                break;
            case HtbDataType.Guid:
                cell.Guid = streamReader.ReadGuid();
                break;
            case HtbDataType.FloatArray:
                cell.Reference = streamReader.ReadFloatArray();
                break;
            case HtbDataType.DateTimeOffset:
                DateTimeOffset dto = streamReader.ReadDateTimeOffset();
                cell.LowBits = dto.Ticks;
                cell.HighBits = dto.Offset.Ticks;
                break;
            case HtbDataType.DateOnly:
                cell.LowBits = streamReader.ReadDateOnly().DayNumber;
                break;
            case HtbDataType.TimeOnly:
                cell.LowBits = streamReader.ReadTimeOnly().Ticks;
                break;
            case HtbDataType.TimeSpan:
                cell.LowBits = streamReader.ReadTimeSpan().Ticks;
                break;
            case HtbDataType.Int16:
                cell.LowBits = streamReader.ReadInt16();
                break;
            case HtbDataType.UInt16:
                cell.LowBits = streamReader.ReadUInt16();
                break;
            case HtbDataType.Byte:
                cell.LowBits = streamReader.ReadByte();
                break;
            case HtbDataType.SByte:
                cell.LowBits = streamReader.ReadSByte();
                break;
            case HtbDataType.UInt32:
                cell.LowBits = streamReader.ReadUInt32();
                break;
            case HtbDataType.UInt64:
                cell.LowBits = unchecked((long)streamReader.ReadUInt64());
                break;
            case HtbDataType.Char:
                cell.LowBits = streamReader.ReadChar();
                break;
            case HtbDataType.Half:
                cell.LowBits = BitConverter.HalfToInt16Bits(streamReader.ReadHalf());
                break;
            case HtbDataType.Int128:
                Int128 i128Val = streamReader.ReadInt128();
                cell.LowBits = unchecked((long)(ulong)i128Val);
                cell.HighBits = unchecked((long)(ulong)(i128Val >> 64));
                break;
            case HtbDataType.UInt128:
                UInt128 u128Val = streamReader.ReadUInt128();
                cell.LowBits = unchecked((long)(ulong)u128Val);
                cell.HighBits = unchecked((long)(ulong)(u128Val >> 64));
                break;
            case HtbDataType.ByteArray:
                cell.Reference = streamReader.ReadByteArray();
                break;
            case HtbDataType.BigInteger:
                cell.BigInteger = streamReader.ReadBigInteger();
                break;
            case HtbDataType.Uri:
                cell.Reference = streamReader.ReadUri();
                break;
            case HtbDataType.Unknown:
            default:
                throw new HtbException(HtbErrorCode.CorruptData, $"Unsupported column data type: {dataType}");
        }
    }

    private async ValueTask ReadColumnCellAsync(int ordinal, HtbDataType dataType, CancellationToken cancellationToken)
    {
        currentCells[ordinal] = default;

        switch (dataType)
        {
            case HtbDataType.Int32:
                currentCells[ordinal].LowBits = await streamReader.ReadInt32Async(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Int64:
                currentCells[ordinal].LowBits = await streamReader.ReadInt64Async(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Float:
                currentCells[ordinal].LowBits = BitConverter.SingleToInt32Bits(await streamReader.ReadFloatAsync(cancellationToken).ConfigureAwait(false));
                break;
            case HtbDataType.Double:
                currentCells[ordinal].LowBits = BitConverter.DoubleToInt64Bits(await streamReader.ReadDoubleAsync(cancellationToken).ConfigureAwait(false));
                break;
            case HtbDataType.Decimal:
                currentCells[ordinal].Decimal = await streamReader.ReadDecimalAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Boolean:
                currentCells[ordinal].LowBits = await streamReader.ReadBooleanAsync(cancellationToken).ConfigureAwait(false) ? 1L : 0L;
                break;
            case HtbDataType.DateTime:
                currentCells[ordinal].LowBits = (await streamReader.ReadDateTimeAsync(cancellationToken).ConfigureAwait(false)).ToBinary();
                break;
            case HtbDataType.String:
                currentCells[ordinal].Reference = await streamReader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Guid:
                currentCells[ordinal].Guid = await streamReader.ReadGuidAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.FloatArray:
                currentCells[ordinal].Reference = await streamReader.ReadFloatArrayAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.DateTimeOffset:
                DateTimeOffset asyncDto = await streamReader.ReadDateTimeOffsetAsync(cancellationToken).ConfigureAwait(false);
                currentCells[ordinal].LowBits = asyncDto.Ticks;
                currentCells[ordinal].HighBits = asyncDto.Offset.Ticks;
                break;
            case HtbDataType.DateOnly:
                currentCells[ordinal].LowBits = (await streamReader.ReadDateOnlyAsync(cancellationToken).ConfigureAwait(false)).DayNumber;
                break;
            case HtbDataType.TimeOnly:
                currentCells[ordinal].LowBits = (await streamReader.ReadTimeOnlyAsync(cancellationToken).ConfigureAwait(false)).Ticks;
                break;
            case HtbDataType.TimeSpan:
                currentCells[ordinal].LowBits = (await streamReader.ReadTimeSpanAsync(cancellationToken).ConfigureAwait(false)).Ticks;
                break;
            case HtbDataType.Int16:
                currentCells[ordinal].LowBits = await streamReader.ReadInt16Async(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.UInt16:
                currentCells[ordinal].LowBits = await streamReader.ReadUInt16Async(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Byte:
                currentCells[ordinal].LowBits = await streamReader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.SByte:
                currentCells[ordinal].LowBits = await streamReader.ReadSByteAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.UInt32:
                currentCells[ordinal].LowBits = await streamReader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.UInt64:
                currentCells[ordinal].LowBits = unchecked((long)await streamReader.ReadUInt64Async(cancellationToken).ConfigureAwait(false));
                break;
            case HtbDataType.Char:
                currentCells[ordinal].LowBits = await streamReader.ReadCharAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Half:
                currentCells[ordinal].LowBits = BitConverter.HalfToInt16Bits(await streamReader.ReadHalfAsync(cancellationToken).ConfigureAwait(false));
                break;
            case HtbDataType.Int128:
                Int128 asyncInt128 = await streamReader.ReadInt128Async(cancellationToken).ConfigureAwait(false);
                currentCells[ordinal].LowBits = unchecked((long)(ulong)asyncInt128);
                currentCells[ordinal].HighBits = unchecked((long)(ulong)(asyncInt128 >> 64));
                break;
            case HtbDataType.UInt128:
                UInt128 asyncUInt128 = await streamReader.ReadUInt128Async(cancellationToken).ConfigureAwait(false);
                currentCells[ordinal].LowBits = unchecked((long)(ulong)asyncUInt128);
                currentCells[ordinal].HighBits = unchecked((long)(ulong)(asyncUInt128 >> 64));
                break;
            case HtbDataType.ByteArray:
                currentCells[ordinal].Reference = await streamReader.ReadByteArrayAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.BigInteger:
                currentCells[ordinal].BigInteger = await streamReader.ReadBigIntegerAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Uri:
                currentCells[ordinal].Reference = await streamReader.ReadUriAsync(cancellationToken).ConfigureAwait(false);
                break;
            case HtbDataType.Unknown:
            default:
                throw new HtbException(HtbErrorCode.CorruptData, $"Unsupported column data type: {dataType}");
        }
    }

    private object BoxCell(int ordinal)
    {
        ref readonly RowCell cell = ref currentCells[ordinal];
        HtbDataType dataType = schema!.Columns[ordinal].DataType;

        return dataType switch
        {
            HtbDataType.Int32 => unchecked((int)cell.LowBits),
            HtbDataType.Int64 => cell.LowBits,
            HtbDataType.Float => BitConverter.Int32BitsToSingle(unchecked((int)cell.LowBits)),
            HtbDataType.Double => BitConverter.Int64BitsToDouble(cell.LowBits),
            HtbDataType.Decimal => cell.Decimal,
            HtbDataType.Boolean => cell.LowBits != 0,
            HtbDataType.DateTime => DateTime.FromBinary(cell.LowBits),
            HtbDataType.String or HtbDataType.FloatArray or HtbDataType.ByteArray or HtbDataType.Uri => cell.Reference!,
            HtbDataType.Guid => cell.Guid,
            HtbDataType.DateTimeOffset => new DateTimeOffset(cell.LowBits, new TimeSpan(cell.HighBits)),
            HtbDataType.DateOnly => DateOnly.FromDayNumber(unchecked((int)cell.LowBits)),
            HtbDataType.TimeOnly => new TimeOnly(cell.LowBits),
            HtbDataType.TimeSpan => new TimeSpan(cell.LowBits),
            HtbDataType.Int16 => unchecked((short)cell.LowBits),
            HtbDataType.UInt16 => unchecked((ushort)cell.LowBits),
            HtbDataType.Byte => unchecked((byte)cell.LowBits),
            HtbDataType.SByte => unchecked((sbyte)cell.LowBits),
            HtbDataType.UInt32 => unchecked((uint)cell.LowBits),
            HtbDataType.UInt64 => unchecked((ulong)cell.LowBits),
            HtbDataType.Char => (char)cell.LowBits,
            HtbDataType.Half => BitConverter.Int16BitsToHalf(unchecked((short)cell.LowBits)),
            HtbDataType.Int128 => new Int128(unchecked((ulong)cell.HighBits), unchecked((ulong)cell.LowBits)),
            HtbDataType.UInt128 => new UInt128(unchecked((ulong)cell.HighBits), unchecked((ulong)cell.LowBits)),
            HtbDataType.BigInteger => cell.BigInteger,
            _ => throw new HtbException(HtbErrorCode.CorruptData, $"Unsupported column data type: {dataType}")
        };
    }

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
    private static Type MapClrType(HtbDataType dataType) => dataType switch
    {
        HtbDataType.Int32 => typeof(int),
        HtbDataType.Int64 => typeof(long),
        HtbDataType.Float => typeof(float),
        HtbDataType.Double => typeof(double),
        HtbDataType.Decimal => typeof(decimal),
        HtbDataType.Boolean => typeof(bool),
        HtbDataType.DateTime => typeof(DateTime),
        HtbDataType.String => typeof(string),
        HtbDataType.Guid => typeof(Guid),
        HtbDataType.FloatArray => typeof(float[]),
        HtbDataType.DateTimeOffset => typeof(DateTimeOffset),
        HtbDataType.DateOnly => typeof(DateOnly),
        HtbDataType.TimeOnly => typeof(TimeOnly),
        HtbDataType.TimeSpan => typeof(TimeSpan),
        HtbDataType.Int16 => typeof(short),
        HtbDataType.UInt16 => typeof(ushort),
        HtbDataType.Byte => typeof(byte),
        HtbDataType.SByte => typeof(sbyte),
        HtbDataType.UInt32 => typeof(uint),
        HtbDataType.UInt64 => typeof(ulong),
        HtbDataType.Char => typeof(char),
        HtbDataType.Half => typeof(Half),
        HtbDataType.Int128 => typeof(Int128),
        HtbDataType.UInt128 => typeof(UInt128),
        HtbDataType.ByteArray => typeof(byte[]),
        HtbDataType.BigInteger => typeof(BigInteger),
        HtbDataType.Uri => typeof(Uri),
        _ => typeof(object)
    };

    private void EnsureNotClosed()
    {
        if (isClosed)
            throw new InvalidOperationException("The data reader is closed.");
    }

    private void ValidateOrdinal(int ordinal)
    {
        int count = schema?.Columns.Count ?? 0;
        if ((uint)ordinal >= (uint)count)
            throw new IndexOutOfRangeException($"Column index {ordinal} is out of range. Column count is {count}.");
    }

    private void ThrowIfBeforeRead()
    {
        EnsureNotClosed();
        if (!hasCurrentRow)
            throw new InvalidOperationException("No current row is available. Call Read() before accessing fields.");
    }

    private struct RowCell
    {
        public bool IsNull;
        public long LowBits;
        public long HighBits;
        public decimal Decimal;
        public Guid Guid;
        public BigInteger BigInteger;
        public object? Reference;
    }
}
