#pragma warning disable IDE0010 // Populate switch
#pragma warning disable IDE0066 // Use 'switch' expression
#pragma warning disable IDE0302 // Simplify collection initialization

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HeroParser.Htbs.Records;
using HeroParser.Validation;

namespace HeroParser.Htbs.Reading;

/// <summary>
/// Streams and deserializes records from a High-Throughput Tabular Binary (HTB) stream.
/// </summary>
public sealed partial class HtbRecordReader<T> : HtbStreamReader where T : new()
{
    // Binding by column passes the record by value, which would fill only a copy of a struct.
    private static readonly bool readsOnlyWhole = typeof(T).IsValueType;

    private readonly HtbReadOptions options;
    private IHtbBinder<T>? binder;
    private HtbRecordBinder<T>? reflectionBinder;
    private bool recordHeaderParsed;

    // Assume the binder reads whole records until it declines once; its answer holds for the whole file.
    private bool bindsWholeRecords = true;
    private HtbDataType[] columnTypes = [];
    private byte[] nullMask = [];

    /// <summary>
    /// Gets the most recently read record (for enumerable consumption).
    /// </summary>
    public T? CurrentRecord { get; private set; }

    /// <summary>
    /// Initializes a new instance of <see cref="HtbRecordReader{T}"/>.
    /// </summary>
    public HtbRecordReader(Stream stream, HtbReadOptions? options = null, bool leaveOpen = false)
        : base(stream, options, leaveOpen)
    {
        this.options = options ?? HtbReadOptions.Default;
        maySkipFailedRecords = this.options.OnError is not null || this.options.ValidationMode == ValidationMode.Lenient;
    }

    /// <summary>
    /// Reads the next record synchronously from the stream.
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    public bool ReadNext([NotNullWhen(true)] out T? record)
    {
        bool read = Advance();
        record = CurrentRecord;
        return read;
    }

    /// <summary>Reads the next record into <see cref="CurrentRecord"/>.</summary>
    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    internal bool Advance()
    {
        if (!recordHeaderParsed)
        {
            ParseRecordHeader();
        }

        while (RecordsRead < options.MaxRowCount)
        {
            try
            {
                if (IsEndOfStream())
                {
                    CurrentRecord = default;
                    return false;
                }

                T rec = ReadRecord();
                IncrementRecordCount();

                // Enforce SkipRows
                if (RecordsRead <= options.SkipRows)
                {
                    continue;
                }

                // Run field validations
                ValidateRecord(rec);

                CurrentRecord = rec;
                return true;
            }
            catch (Exception ex)
            {
                if (!ShouldSkipFailedRecord(ex))
                {
                    throw;
                }
                SkipRestOfFailedRecord();
                if (!HasAdvancedSinceLastSkip())
                {
                    throw;
                }
            }
        }

        if (RecordsRead >= options.MaxRowCount && !IsEndOfStream())
        {
            throw CreateMaxRowCountException();
        }

        CurrentRecord = default;
        return false;
    }

    private T ReadRecord()
    {
        // The usual case, kept free of the bookkeeping that skipping failed records needs.
        if (bindsWholeRecords && !maySkipFailedRecords)
        {
            ReadMask(nullMask);
            if (binder!.TryReadRecord(this, nullMask, out T? whole))
            {
                return whole;
            }
            bindsWholeRecords = false;
            return ReadColumns();
        }

        return ReadSkippableRecord();
    }

    private T ReadColumns()
    {
        StartValues(wholeRecord: false);
        T rec = new();
        for (int i = 0; i < columnTypes.Length; i++)
        {
            StartColumn(i);
            bool isNull = IsNull(i);
            if (binder!.IsColumnBound(i))
            {
                binder.BindField(rec, i, this, isNull);
            }
            else if (!isNull)
            {
                SkipColumnValue(columnTypes[i]);
            }
        }
        EndValues();
        return rec;
    }

    private bool ShouldSkipFailedRecord(Exception ex)
    {
        if (ex is HtbException { ErrorCode: HtbErrorCode.CorruptData or HtbErrorCode.LimitExceeded })
        {
            return false;
        }

        var context = new HtbDeserializeErrorContext
        {
            RecordIndex = RecordsRead,
            TargetType = typeof(T)
        };

        var defaultAction = (options.ValidationMode == ValidationMode.Lenient && ex is HtbException { ErrorCode: HtbErrorCode.DeserializationError })
            ? HtbDeserializeErrorAction.SkipRecord
            : HtbDeserializeErrorAction.Throw;

        var action = options.OnError?.Invoke(context, ex) ?? defaultAction;
        return action != HtbDeserializeErrorAction.Throw && CanSkipFailedRecord;
    }

    private HtbException CreateMaxRowCountException()
        => new(HtbErrorCode.LimitExceeded, $"MaxRowCount limit of {options.MaxRowCount} was exceeded.");

    [RequiresUnreferencedCode("Reflection schema extraction is not safe for Native AOT.")]
    private void ParseRecordHeader()
    {
        var fileSchema = ParseHeader();
        var registeredBinder = HtbRecordBinderFactory.TryGetBinder<T>(fileSchema);
        if (registeredBinder != null)
        {
            UseBinder(fileSchema, registeredBinder);
            return;
        }

        var targetSchema = HtbSchema.FromType<T>();
        var finalColumns = new List<HtbColumn>();

        foreach (var col in fileSchema.Columns)
        {
            var match = targetSchema.Columns.FirstOrDefault(c => string.Equals(c.Name, col.Name, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                finalColumns.Add(new HtbColumn(col.Name, col.DataType, isNullable: true));
            }
            else
            {
                if (match.DataType != col.DataType)
                {
                    throw new HtbException(
                        HtbErrorCode.SchemaMismatch,
                        $"Schema mismatch on column '{col.Name}': File has '{col.DataType}', Model has '{match.DataType}'.");
                }
                finalColumns.Add(new HtbColumn(col.Name, col.DataType, match.IsNullable, match.Property));
            }
        }

        var boundSchema = new HtbSchema(finalColumns);
        UseBinder(boundSchema, HtbRecordBinderFactory.GetBinder<T>(boundSchema));
    }

    [RequiresUnreferencedCode("Reflection schema extraction is not safe for Native AOT.")]
    private async Task ParseRecordHeaderAsync(CancellationToken cancellationToken)
    {
        var fileSchema = await ParseHeaderAsync(cancellationToken).ConfigureAwait(false);
        var registeredBinder = HtbRecordBinderFactory.TryGetBinder<T>(fileSchema);
        if (registeredBinder != null)
        {
            UseBinder(fileSchema, registeredBinder);
            return;
        }

        var targetSchema = HtbSchema.FromType<T>();
        var finalColumns = new List<HtbColumn>();

        foreach (var col in fileSchema.Columns)
        {
            var match = targetSchema.Columns.FirstOrDefault(c => string.Equals(c.Name, col.Name, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                finalColumns.Add(new HtbColumn(col.Name, col.DataType, isNullable: true));
            }
            else
            {
                if (match.DataType != col.DataType)
                {
                    throw new HtbException(
                        HtbErrorCode.SchemaMismatch,
                        $"Schema mismatch on column '{col.Name}': File has '{col.DataType}', Model has '{match.DataType}'.");
                }
                finalColumns.Add(new HtbColumn(col.Name, col.DataType, match.IsNullable, match.Property));
            }
        }

        var boundSchema = new HtbSchema(finalColumns);
        UseBinder(boundSchema, HtbRecordBinderFactory.GetBinder<T>(boundSchema));
    }

    private void UseBinder(HtbSchema boundSchema, IHtbBinder<T> recordBinder)
    {
        schema = boundSchema;
        binder = recordBinder;
        reflectionBinder = recordBinder as HtbRecordBinder<T>;
        reflectionBinder?.PrepareReading();
        var columns = boundSchema.Columns;
        columnTypes = new HtbDataType[columns.Count];
        for (int i = 0; i < columnTypes.Length; i++)
            columnTypes[i] = columns[i].DataType;
        nullMask = new byte[(columnTypes.Length + 7) / 8];
        batchedRecordSize = GetBatchedRecordSize();
        EndValues();
        recordHeaderParsed = true;
    }

    internal object ReadColumnValueInternal(HtbDataType type)
    {
        switch (type)
        {
            case HtbDataType.Int32: return ReadInt32();
            case HtbDataType.Int64: return ReadInt64();
            case HtbDataType.Float: return ReadFloat();
            case HtbDataType.Double: return ReadDouble();
            case HtbDataType.Decimal: return ReadDecimal();
            case HtbDataType.Boolean: return ReadBoolean();
            case HtbDataType.DateTime: return ReadDateTime();
            case HtbDataType.Guid: return ReadGuid();
            case HtbDataType.String: return ReadString();
            case HtbDataType.FloatArray: return ReadFloatArray();
            case HtbDataType.DateTimeOffset: return ReadDateTimeOffset();
            case HtbDataType.DateOnly: return ReadDateOnly();
            case HtbDataType.TimeOnly: return ReadTimeOnly();
            case HtbDataType.TimeSpan: return ReadTimeSpan();
            case HtbDataType.Int16: return ReadInt16();
            case HtbDataType.UInt16: return ReadUInt16();
            case HtbDataType.Byte: return ReadByte();
            case HtbDataType.SByte: return ReadSByte();
            case HtbDataType.UInt32: return ReadUInt32();
            case HtbDataType.UInt64: return ReadUInt64();
            case HtbDataType.Char: return ReadChar();
            case HtbDataType.Half: return ReadHalf();
            case HtbDataType.Int128: return ReadInt128();
            case HtbDataType.UInt128: return ReadUInt128();
            case HtbDataType.ByteArray: return ReadByteArray();
            case HtbDataType.BigInteger: return ReadBigInteger();
            case HtbDataType.Uri: return ReadUri();
            default:
                throw new HtbException(HtbErrorCode.CorruptData, $"Unsupported Column DataType: {type}");
        }
    }

    internal async ValueTask<object> ReadColumnValueInternalAsync(HtbDataType type)
    {
        switch (type)
        {
            case HtbDataType.Int32: return await ReadInt32Async().ConfigureAwait(false);
            case HtbDataType.Int64: return await ReadInt64Async().ConfigureAwait(false);
            case HtbDataType.Float: return await ReadFloatAsync().ConfigureAwait(false);
            case HtbDataType.Double: return await ReadDoubleAsync().ConfigureAwait(false);
            case HtbDataType.Decimal: return await ReadDecimalAsync().ConfigureAwait(false);
            case HtbDataType.Boolean: return await ReadBooleanAsync().ConfigureAwait(false);
            case HtbDataType.DateTime: return await ReadDateTimeAsync().ConfigureAwait(false);
            case HtbDataType.Guid: return await ReadGuidAsync().ConfigureAwait(false);
            case HtbDataType.String: return await ReadStringAsync().ConfigureAwait(false);
            case HtbDataType.FloatArray: return await ReadFloatArrayAsync().ConfigureAwait(false);
            case HtbDataType.DateTimeOffset: return await ReadDateTimeOffsetAsync().ConfigureAwait(false);
            case HtbDataType.DateOnly: return await ReadDateOnlyAsync().ConfigureAwait(false);
            case HtbDataType.TimeOnly: return await ReadTimeOnlyAsync().ConfigureAwait(false);
            case HtbDataType.TimeSpan: return await ReadTimeSpanAsync().ConfigureAwait(false);
            case HtbDataType.Int16: return await ReadInt16Async().ConfigureAwait(false);
            case HtbDataType.UInt16: return await ReadUInt16Async().ConfigureAwait(false);
            case HtbDataType.Byte: return await ReadByteAsync().ConfigureAwait(false);
            case HtbDataType.SByte: return await ReadSByteAsync().ConfigureAwait(false);
            case HtbDataType.UInt32: return await ReadUInt32Async().ConfigureAwait(false);
            case HtbDataType.UInt64: return await ReadUInt64Async().ConfigureAwait(false);
            case HtbDataType.Char: return await ReadCharAsync().ConfigureAwait(false);
            case HtbDataType.Half: return await ReadHalfAsync().ConfigureAwait(false);
            case HtbDataType.Int128: return await ReadInt128Async().ConfigureAwait(false);
            case HtbDataType.UInt128: return await ReadUInt128Async().ConfigureAwait(false);
            case HtbDataType.ByteArray: return await ReadByteArrayAsync().ConfigureAwait(false);
            case HtbDataType.BigInteger: return await ReadBigIntegerAsync().ConfigureAwait(false);
            case HtbDataType.Uri: return await ReadUriAsync().ConfigureAwait(false);
            default:
                throw new HtbException(HtbErrorCode.CorruptData, $"Unsupported Column DataType: {type}");
        }
    }

    [RequiresUnreferencedCode("Validation using attributes requires reflection.")]
    private void ValidateRecord(T record)
    {
        if (reflectionBinder is null)
            binder!.ValidateRecord(record);
        else if (reflectionBinder.HasValidation)
            ValidateWithAttributes(record, reflectionBinder);
    }
}
