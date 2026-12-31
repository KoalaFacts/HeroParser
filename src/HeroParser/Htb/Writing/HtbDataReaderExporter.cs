using System.Buffers;
using System.Data;
using System.Data.Common;
using HeroParser.Htbs.Records;
using HeroParser.Internal;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// Streams <see cref="IDataReader"/> and <see cref="DbDataReader"/> rows into HTB binary writers without reflection.
/// </summary>
internal sealed class HtbDataReaderExporter
{
    internal void Write(
        Stream stream,
        IDataReader reader,
        HtbWriteOptions? options,
        HtbSchema? schema,
        bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);

        using Stream? ownedStream = leaveOpen ? null : stream;

        options ??= HtbWriteOptions.Default;
        options.Validate();

        HtbSchema resolvedSchema = HtbDataReaderSchemaResolver.ResolveSchema(reader, schema);
        int colCount = resolvedSchema.Columns.Count;
        int maskLen = (colCount + 7) / 8;

        using var writer = new HtbStreamWriter(stream, options, leaveOpen: true);
        writer.WriteHeader(resolvedSchema);

        byte[]? rented = null;
        Span<byte> mask = maskLen <= 128
            ? stackalloc byte[maskLen]
            : (rented = ArrayPool<byte>.Shared.Rent(maskLen)).AsSpan(0, maskLen);
        using var rowStage = new MemoryStream();
        using var rowWriter = new HtbStreamWriter(rowStage, HtbWriteOptions.Default, leaveOpen: true);
        DataReaderColumnPlan plan = default;
        long recordIndex = 0;
        try
        {
            while (reader.Read())
            {
                if (!plan.IsInitialized)
                    plan = new DataReaderColumnPlan(reader);

                mask.Clear();
                rowWriter.ResetBuffer();
                rowStage.SetLength(0);
                if (options.MaxOutputSize is { } maxOutputSize)
                {
                    long remainingForPayload = maxOutputSize - writer.BytesWritten - maskLen;
                    if (remainingForPayload < 0)
                        throw new HtbException(HtbErrorCode.LimitExceeded, "MaxOutputSize limit exceeded.");
                    rowWriter.SetMaxOutputSize(remainingForPayload);
                }

                int failedOrdinal = -1;
                try
                {
                    // Read each column in strictly forward ordinal order so CommandBehavior.SequentialAccess readers succeed.
                    for (int i = 0; i < colCount; i++)
                    {
                        failedOrdinal = i;
                        if (reader.IsDBNull(i))
                        {
                            if (!resolvedSchema.Columns[i].IsNullable)
                            {
                                throw new HtbException(
                                    HtbErrorCode.SerializationError,
                                    $"Column '{resolvedSchema.Columns[i].Name}' is not nullable but DataReader returned null.");
                            }
                            mask[i / 8] |= (byte)(1 << (i % 8));
                        }
                        else
                        {
                            HtbDataReaderValueWriter.WritePlannedColumnValue(reader, i, plan[i], rowWriter, resolvedSchema.Columns[i], ref mask[i / 8]);
                        }
                    }

                    failedOrdinal = -1;
                    rowWriter.Flush();
                }
                catch (Exception ex) when (
                    options.OnError is not null
                    && ex is not (OutOfMemoryException or OperationCanceledException)
                    && ex is not HtbException { ErrorCode: HtbErrorCode.LimitExceeded })
                {
                    rowWriter.ResetBuffer();
                    rowStage.SetLength(0);
                    HtbColumn? failedColumn = failedOrdinal >= 0 ? resolvedSchema.Columns[failedOrdinal] : null;
                    var ctx = new HtbSerializeErrorContext
                    {
                        RecordIndex = recordIndex,
                        MemberName = failedColumn?.Name,
                        TargetType = failedColumn is not null ? HtbDataReaderSchemaResolver.GetColumnClrType(failedColumn.DataType) : null
                    };
                    if (options.OnError(ctx, ex) == HtbSerializeErrorAction.SkipRow)
                    {
                        recordIndex++;
                        continue;
                    }
                    throw;
                }

                int stagedLen = rowStage.TryGetBuffer(out ArraySegment<byte> stagedBytes) ? stagedBytes.Count : 0;
                writer.EnsureCanWriteBytes((long)maskLen + stagedLen);
                writer.IncrementRecordCount();
                writer.WriteMask(mask);
                if (stagedLen > 0)
                {
                    writer.WriteRawBytes(stagedBytes.AsSpan());
                }
                recordIndex++;
            }

            writer.Flush();
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal byte[] WriteToBytes(
        IDataReader reader,
        HtbWriteOptions? options,
        HtbSchema? schema)
    {
        ArgumentNullException.ThrowIfNull(reader);

        using var output = new PooledOutputStream();
        Write(output, reader, options, schema, leaveOpen: true);
        return output.ToArray([]);
    }

    internal void WriteToFile(
        string path,
        IDataReader reader,
        HtbWriteOptions? options,
        HtbSchema? schema)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);

        using var stream = new CompressedFile(path).OpenWrite();
        Write(stream, reader, options, schema, leaveOpen: true);
    }

    internal async ValueTask WriteAsync(
        Stream stream,
        DbDataReader reader,
        HtbWriteOptions? options,
        HtbSchema? schema,
        bool leaveOpen,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);

        await using Stream? ownedStream = leaveOpen ? null : stream;

        options ??= HtbWriteOptions.Default;
        options.Validate();

        bool hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        HtbSchema resolvedSchema = HtbDataReaderSchemaResolver.ResolveSchema(reader, schema);
        int colCount = resolvedSchema.Columns.Count;
        int maskLen = (colCount + 7) / 8;

        var writer = new HtbStreamWriter(stream, options, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteHeaderAsync(resolvedSchema, cancellationToken).ConfigureAwait(false);

            byte[] mask = ArrayPool<byte>.Shared.Rent(maskLen);
            var rowStage = new MemoryStream();
            await using (rowStage.ConfigureAwait(false))
            {
                var rowWriter = new HtbStreamWriter(rowStage, HtbWriteOptions.Default, leaveOpen: true);
                await using (rowWriter.ConfigureAwait(false))
                {
                    bool useAsyncFieldValues = DataReaderColumnPlan.HasAsyncFieldValueOverride(reader);
                    DataReaderColumnPlan plan = default;
                    long recordIndex = 0;
                    try
                    {
                        if (hasRow)
                        {
                            do
                            {
                                if (!plan.IsInitialized)
                                    plan = new DataReaderColumnPlan(reader);

                                Array.Clear(mask, 0, maskLen);
                                rowWriter.ResetBuffer();
                                rowStage.SetLength(0);
                                if (options.MaxOutputSize is { } maxOutputSize)
                                {
                                    long remainingForPayload = maxOutputSize - writer.BytesWritten - maskLen;
                                    if (remainingForPayload < 0)
                                        throw new HtbException(HtbErrorCode.LimitExceeded, "MaxOutputSize limit exceeded.");
                                    rowWriter.SetMaxOutputSize(remainingForPayload);
                                }

                                int failedOrdinal = -1;
                                try
                                {
                                    // Read each column in strictly forward ordinal order so CommandBehavior.SequentialAccess readers succeed.
                                    for (int i = 0; i < colCount; i++)
                                    {
                                        failedOrdinal = i;
                                        if (await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false))
                                        {
                                            if (!resolvedSchema.Columns[i].IsNullable)
                                            {
                                                throw new HtbException(
                                                    HtbErrorCode.SerializationError,
                                                    $"Column '{resolvedSchema.Columns[i].Name}' is not nullable but DataReader returned null.");
                                            }
                                            mask[i / 8] |= (byte)(1 << (i % 8));
                                        }
                                        else if (useAsyncFieldValues)
                                        {
                                            await HtbDataReaderValueWriter.WritePlannedColumnValueAsync(reader, i, plan[i], rowWriter, resolvedSchema.Columns[i], mask, cancellationToken).ConfigureAwait(false);
                                        }
                                        else
                                        {
                                            HtbDataReaderValueWriter.WritePlannedColumnValue(reader, i, plan[i], rowWriter, resolvedSchema.Columns[i], ref mask[i / 8]);
                                        }
                                    }

                                    failedOrdinal = -1;
                                    rowWriter.Flush();
                                }
                                catch (Exception ex) when (
                                    options.OnError is not null
                                    && ex is not (OutOfMemoryException or OperationCanceledException)
                                    && ex is not HtbException { ErrorCode: HtbErrorCode.LimitExceeded })
                                {
                                    rowWriter.ResetBuffer();
                                    rowStage.SetLength(0);
                                    HtbColumn? failedColumn = failedOrdinal >= 0 ? resolvedSchema.Columns[failedOrdinal] : null;
                                    var ctx = new HtbSerializeErrorContext
                                    {
                                        RecordIndex = recordIndex,
                                        MemberName = failedColumn?.Name,
                                        TargetType = failedColumn is not null ? HtbDataReaderSchemaResolver.GetColumnClrType(failedColumn.DataType) : null
                                    };
                                    if (options.OnError(ctx, ex) == HtbSerializeErrorAction.SkipRow)
                                    {
                                        recordIndex++;
                                        continue;
                                    }
                                    throw;
                                }

                                int stagedLen = rowStage.TryGetBuffer(out ArraySegment<byte> stagedBytes) ? stagedBytes.Count : 0;
                                writer.EnsureCanWriteBytes((long)maskLen + stagedLen);
                                writer.IncrementRecordCount();
                                await writer.WriteMaskAsync(mask.AsMemory(0, maskLen), cancellationToken).ConfigureAwait(false);
                                if (stagedLen > 0)
                                {
                                    await writer.WriteRawBytesAsync(stagedBytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                                }
                                recordIndex++;
                            }
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));
                        }

                        await writer.FlushInternalAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(mask);
                    }
                }
            }
        }
    }

    internal async ValueTask WriteToFileAsync(
        string path,
        DbDataReader reader,
        HtbWriteOptions? options,
        HtbSchema? schema,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();

        var stream = new CompressedFile(path).OpenWrite(bufferSize: 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            await WriteAsync(stream, reader, options, schema, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<byte[]> WriteToBytesAsync(
        DbDataReader reader,
        HtbWriteOptions? options,
        HtbSchema? schema,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);

        using var output = new PooledOutputStream();
        await WriteAsync(output, reader, options, schema, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        return output.ToArray([]);
    }

    internal HtbSchema ResolveSchema(IDataReader reader, HtbSchema? schema)
        => HtbDataReaderSchemaResolver.ResolveSchema(reader, schema);

    internal static Type GetColumnClrType(HtbDataType dataType)
        => HtbDataReaderSchemaResolver.GetColumnClrType(dataType);

    internal static HtbDataType MapDataType(Type type)
        => HtbDataReaderSchemaResolver.MapDataType(type);
}
