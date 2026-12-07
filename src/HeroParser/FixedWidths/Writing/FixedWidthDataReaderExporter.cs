using System.Data;
using System.Data.Common;
using System.Text;
using HeroParser.Conversion;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;

namespace HeroParser.FixedWidths.Writing;

/// <summary>
/// Streams <see cref="IDataReader"/> and <see cref="DbDataReader"/> rows into fixed-width writers without reflection.
/// </summary>
internal sealed class FixedWidthDataReaderExporter
{
    internal void ValidateColumns(IReadOnlyList<FixedWidthFieldDefinition> columns)
        => FixedWidthDataReaderReadPlan.ValidateColumns(columns);

    internal int[] ResolveColumnOrdinals(IDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns)
        => FixedWidthDataReaderReadPlan.ResolveColumnOrdinals(reader, columns);

    internal void Write(
        TextWriter writer,
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options,
        bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(reader);
        ValidateColumns(columns);

        bool effectiveWriteHeader = options?.WriteHeader ?? false;
        using var fixedWriter = new FixedWidthStreamWriter(writer, options, leaveOpen);
        WriteRows(reader, fixedWriter, columns, effectiveWriteHeader);
    }

    internal void Write(
        Stream stream,
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options,
        Encoding? encoding,
        bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);
        ValidateColumns(columns);

        encoding ??= Encoding.UTF8;
        bool effectiveWriteHeader = options?.WriteHeader ?? false;
        using var textWriter = new StreamWriter(stream, encoding, bufferSize: 16 * 1024, leaveOpen: leaveOpen);
        using var fixedWriter = new FixedWidthStreamWriter(textWriter, options, leaveOpen: true);
        WriteRows(reader, fixedWriter, columns, effectiveWriteHeader);
    }

    internal void WriteToFile(
        string path,
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options,
        Encoding? encoding)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);
        ValidateColumns(columns);

        using var stream = new CompressedFile(path).OpenWrite();
        Write(stream, reader, columns, options, encoding, leaveOpen: true);
    }

    internal string WriteToText(
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ValidateColumns(columns);

        bool effectiveWriteHeader = options?.WriteHeader ?? false;
        using var sw = new StringWriter();
        using (var fixedWriter = new FixedWidthStreamWriter(sw, options, leaveOpen: true))
        {
            WriteRows(reader, fixedWriter, columns, effectiveWriteHeader);
        }
        return sw.ToString();
    }

    internal async ValueTask WriteAsync(
        Stream stream,
        DbDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options,
        Encoding? encoding,
        bool leaveOpen,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);
        ValidateColumns(columns);

        encoding ??= Encoding.UTF8;
        bool effectiveWriteHeader = options?.WriteHeader ?? false;
        var fixedWriter = new FixedWidthAsyncStreamWriter(stream, options, encoding, leaveOpen);
        await using (fixedWriter.ConfigureAwait(false))
        {
            await WriteRowsAsync(reader, fixedWriter, columns, effectiveWriteHeader, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask WriteToFileAsync(
        string path,
        DbDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options,
        Encoding? encoding,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);
        ValidateColumns(columns);
        cancellationToken.ThrowIfCancellationRequested();

        var stream = new CompressedFile(path).OpenWrite(
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            await WriteAsync(stream, reader, columns, options, encoding, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private void WriteRows(
        IDataReader reader,
        FixedWidthStreamWriter fixedWriter,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        bool writeHeader)
    {
        int[] ordinals = ResolveColumnOrdinals(reader, columns);
        if (writeHeader)
        {
            for (int i = 0; i < columns.Count; i++)
            {
                FixedWidthFieldDefinition col = columns[i];
                fixedWriter.WriteField(col.Name, col.Width, col.Alignment, col.PadChar);
            }
            fixedWriter.EndRow();
        }

        FixedWidthDataReaderReadPlan readPlan = FixedWidthDataReaderReadPlan.Create(ordinals);
        BufferedCellValue[]? rowBuffer = readPlan.NeedsBufferedRead ? new BufferedCellValue[readPlan.UniqueOrdinals.Length] : null;
        DataReaderColumnPlan plan = default;
        string nullValue = fixedWriter.NullValue;
        int? maxRows = fixedWriter.MaxRowCount;
        int dataRowCount = 0;

        while (reader.Read())
        {
            if (maxRows.HasValue && dataRowCount >= maxRows.Value)
                throw new FixedWidthException(FixedWidthErrorCode.TooManyRowsWritten, $"Maximum row count of {maxRows.Value} exceeded");
            dataRowCount++;

            if (!plan.IsInitialized)
                plan = new DataReaderColumnPlan(reader);

            if (rowBuffer is not null)
            {
                for (int s = 0; s < readPlan.UniqueOrdinals.Length; s++)
                {
                    int ordinal = readPlan.UniqueOrdinals[s];
                    rowBuffer[s] = FixedWidthDataReaderCellWriter.ReadBufferedCell(reader, ordinal, plan[ordinal]);
                }

                for (int i = 0; i < columns.Count; i++)
                {
                    FixedWidthFieldDefinition col = columns[i];
                    int slot = readPlan.LayoutToSlot[i];
                    if (slot < 0)
                    {
                        fixedWriter.WriteField(nullValue, col.Width, col.Alignment, col.PadChar);
                        continue;
                    }

                    FixedWidthDataReaderCellWriter.WriteBufferedCell(fixedWriter, in rowBuffer[slot], col, nullValue);
                }
            }
            else
            {
                for (int i = 0; i < columns.Count; i++)
                {
                    FixedWidthFieldDefinition col = columns[i];
                    int ordinal = ordinals[i];
                    if (ordinal < 0)
                    {
                        fixedWriter.WriteField(nullValue, col.Width, col.Alignment, col.PadChar);
                        continue;
                    }

                    DataReaderColumnKind kind = plan[ordinal];
                    if (kind is not (DataReaderColumnKind.String or DataReaderColumnKind.Object) && reader.IsDBNull(ordinal))
                    {
                        fixedWriter.WriteField(nullValue, col.Width, col.Alignment, col.PadChar);
                        continue;
                    }

                    FixedWidthDataReaderCellWriter.WriteSequentialCell(fixedWriter, reader, ordinal, kind, col, nullValue);
                }
            }
            fixedWriter.EndRow();
        }

        fixedWriter.Flush();
    }

    private async ValueTask WriteRowsAsync(
        DbDataReader reader,
        FixedWidthAsyncStreamWriter fixedWriter,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        bool writeHeader,
        CancellationToken cancellationToken)
    {
        bool hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        int[] ordinals = ResolveColumnOrdinals(reader, columns);
        if (writeHeader)
        {
            for (int i = 0; i < columns.Count; i++)
            {
                FixedWidthFieldDefinition col = columns[i];
                await fixedWriter.WriteFieldAsync(col.Name.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
            }
            await fixedWriter.EndRowAsync(cancellationToken).ConfigureAwait(false);
        }

        if (hasRow)
        {
            bool useAsyncFieldValues = DataReaderColumnPlan.HasAsyncFieldValueOverride(reader);
            FixedWidthDataReaderReadPlan readPlan = FixedWidthDataReaderReadPlan.Create(ordinals);
            BufferedCellValue[]? rowBuffer = readPlan.NeedsBufferedRead ? new BufferedCellValue[readPlan.UniqueOrdinals.Length] : null;
            DataReaderColumnPlan plan = default;
            string nullValue = fixedWriter.NullValue;
            string? numberFormat = fixedWriter.NumberFormat;
            string? dateTimeFormat = fixedWriter.DateTimeFormat;
            int? maxRows = fixedWriter.MaxRowCount;
            int dataRowCount = 0;

            do
            {
                if (maxRows.HasValue && dataRowCount >= maxRows.Value)
                    throw new FixedWidthException(FixedWidthErrorCode.TooManyRowsWritten, $"Maximum row count of {maxRows.Value} exceeded");
                dataRowCount++;

                if (!plan.IsInitialized)
                    plan = new DataReaderColumnPlan(reader);

                if (rowBuffer is not null)
                {
                    for (int s = 0; s < readPlan.UniqueOrdinals.Length; s++)
                    {
                        int ordinal = readPlan.UniqueOrdinals[s];
                        rowBuffer[s] = await FixedWidthDataReaderCellWriter.ReadBufferedCellAsync(reader, ordinal, plan[ordinal], useAsyncFieldValues, cancellationToken).ConfigureAwait(false);
                    }

                    for (int i = 0; i < columns.Count; i++)
                    {
                        FixedWidthFieldDefinition col = columns[i];
                        int slot = readPlan.LayoutToSlot[i];
                        if (slot < 0)
                        {
                            await fixedWriter.WriteFieldAsync(nullValue.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        await FixedWidthDataReaderCellWriter.WriteBufferedCellAsync(
                            fixedWriter,
                            rowBuffer[slot],
                            col,
                            nullValue,
                            numberFormat,
                            dateTimeFormat,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    for (int i = 0; i < columns.Count; i++)
                    {
                        FixedWidthFieldDefinition col = columns[i];
                        int ordinal = ordinals[i];
                        if (ordinal < 0)
                        {
                            await fixedWriter.WriteFieldAsync(nullValue.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        DataReaderColumnKind kind = plan[ordinal];
                        if (await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false))
                        {
                            await fixedWriter.WriteFieldAsync(nullValue.AsMemory(), col.Width, col.Alignment, col.PadChar, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        if (useAsyncFieldValues)
                        {
                            await FixedWidthDataReaderCellWriter.WriteSequentialCellAsyncFieldValues(
                                fixedWriter, reader, ordinal, kind, col, nullValue, numberFormat, dateTimeFormat, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await FixedWidthDataReaderCellWriter.WriteSequentialCellSyncFieldValuesAsync(
                                fixedWriter, reader, ordinal, kind, col, nullValue, numberFormat, dateTimeFormat, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
                await fixedWriter.EndRowAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));
        }

        await fixedWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
