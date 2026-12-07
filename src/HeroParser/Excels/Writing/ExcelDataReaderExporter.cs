using System.Data;
using System.Data.Common;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Internal;

namespace HeroParser.Excels.Writing;

/// <summary>
/// Exports <see cref="IDataReader"/> and <see cref="DbDataReader"/> rows to Excel (.xlsx) streams, files, and byte arrays.
/// </summary>
internal readonly struct ExcelDataReaderExporter
{
    internal void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        ExcelWriteOptions? options,
        string sheetName,
        bool leaveOpen)
    {
        bool streamOwnedByWriter = false;
        try
        {
            options ??= ExcelWriteOptions.Default;
            options.Validate();

            IProgress<ExcelWriteProgress>? progress = options.WriteProgress;
            int intervalRows = options.WriteProgressIntervalRows > 0
                ? options.WriteProgressIntervalRows
                : 1000;

            using var xlsxWriter = XlsxWriter.CreateStreaming(stream, leaveOpen, options.InjectionProtection);
            streamOwnedByWriter = true;
            using var sheetWriter = xlsxWriter.StartSheet(sheetName);

            int fieldCount = reader.FieldCount;
            int rowNumber = 1;

            if (options.WriteHeader && fieldCount > 0)
            {
                var headers = new string[fieldCount];
                for (int i = 0; i < fieldCount; i++)
                    headers[i] = reader.GetName(i);
                sheetWriter.WriteHeaderRow(headers);
                EnforceMaxOutputSize(sheetWriter, options);
                rowNumber = 2;
            }

            DataReaderColumnPlan plan = default;
            string[]? columnNames = null;
            Type[]? columnTypes = null;
            StagedExcelCell[]? stagedRow = null;
            var rowWriter = default(ExcelDataReaderRowWriter);
            var rowStager = default(ExcelDataReaderRowStager);
            int dataRowsWritten = 0;
            int sourceRowNumber = 0;
            while ((options.MaxRowCount is not { } maxRows || dataRowsWritten < maxRows) && reader.Read())
            {
                sourceRowNumber++;
                if (!plan.IsInitialized)
                    plan = new DataReaderColumnPlan(reader);

                if (options.OnSerializeError is { } errorHandler)
                {
                    if (stagedRow is null)
                    {
                        columnNames = ExcelDataReaderRowWriter.CreateColumnNames(reader, fieldCount);
                        columnTypes = ExcelDataReaderRowWriter.CreateColumnTypes(reader, fieldCount);
                        stagedRow = new StagedExcelCell[fieldCount];
                    }

                    if (!rowStager.TryStageRow(reader, sheetWriter, fieldCount, plan, options, errorHandler, sheetName, sourceRowNumber, columnNames!, columnTypes!, stagedRow))
                        continue;

                    rowStager.CommitRow(sheetWriter, rowNumber++, stagedRow);
                }
                else
                {
                    rowWriter.WriteRow(reader, sheetWriter, fieldCount, rowNumber++, options, plan);
                }

                EnforceMaxOutputSize(sheetWriter, options);
                dataRowsWritten++;

                if (progress is not null && dataRowsWritten % intervalRows == 0)
                    progress.Report(new ExcelWriteProgress { RowsWritten = dataRowsWritten, SheetName = sheetName });
            }

            if (progress is not null && (dataRowsWritten == 0 || dataRowsWritten % intervalRows != 0))
                progress.Report(new ExcelWriteProgress { RowsWritten = dataRowsWritten, SheetName = sheetName });

            sheetWriter.Close();
            EnforceMaxOutputSize(sheetWriter, options);
        }
        finally
        {
            if (!leaveOpen && !streamOwnedByWriter)
                stream.Dispose();
        }
    }

    internal void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        ExcelWriteOptions? options,
        string sheetName)
    {
        using var fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteFromDataReader(fileStream, reader, options, sheetName, leaveOpen: false);
    }

    internal byte[] WriteFromDataReaderToBytes(
        IDataReader reader,
        ExcelWriteOptions? options,
        string sheetName)
    {
        using var ms = new MemoryStream();
        WriteFromDataReader(ms, reader, options, sheetName, leaveOpen: true);
        return ms.ToArray();
    }

    internal async ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        ExcelWriteOptions? options,
        string sheetName,
        bool leaveOpen,
        CancellationToken cancellationToken)
    {
        try
        {
            options ??= ExcelWriteOptions.Default;
            options.Validate();

            // Stage small exports in memory and spill large exports to a temp file so the destination stream receives only async writes with bounded RAM.
            await using var staging = new SpillToFileBufferStream();
            await WriteDataReaderToXlsxAsync(reader, staging, options, sheetName, cancellationToken).ConfigureAwait(false);

            staging.Position = 0;
            await staging.CopyToAsync(stream, 65_536, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!leaveOpen)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        ExcelWriteOptions? options,
        string sheetName,
        CancellationToken cancellationToken)
    {
        options ??= ExcelWriteOptions.Default;
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var fileStream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 65_536,
            FileOptions.SequentialScan);
        await using (fileStream.ConfigureAwait(false))
        {
            await WriteDataReaderToXlsxAsync(reader, fileStream, options, sheetName, cancellationToken).ConfigureAwait(false);
            await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<byte[]> WriteFromDataReaderToBytesAsync(
        DbDataReader reader,
        ExcelWriteOptions? options,
        string sheetName,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        await WriteFromDataReaderAsync(ms, reader, options, sheetName, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task WriteDataReaderToXlsxAsync(
        DbDataReader reader,
        Stream xlsxTarget,
        ExcelWriteOptions options,
        string sheetName,
        CancellationToken cancellationToken)
    {
        IProgress<ExcelWriteProgress>? progress = options.WriteProgress;
        int intervalRows = options.WriteProgressIntervalRows > 0
            ? options.WriteProgressIntervalRows
            : 1000;

        bool hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        using var xlsxWriter = XlsxWriter.CreateStreaming(xlsxTarget, leaveOpen: true, options.InjectionProtection);
        using var sheetWriter = xlsxWriter.StartSheet(sheetName);

        int fieldCount = reader.FieldCount;
        int rowNumber = 1;

        if (options.WriteHeader && fieldCount > 0)
        {
            var headers = new string[fieldCount];
            for (int i = 0; i < fieldCount; i++)
                headers[i] = reader.GetName(i);
            sheetWriter.WriteHeaderRow(headers);
            EnforceMaxOutputSize(sheetWriter, options);
            rowNumber = 2;
        }

        bool useAsyncFieldValues = DataReaderColumnPlan.HasAsyncFieldValueOverride(reader);
        DataReaderColumnPlan plan = default;
        string[]? columnNames = null;
        Type[]? columnTypes = null;
        StagedExcelCell[]? stagedRow = null;
        var rowWriter = default(ExcelDataReaderRowWriter);
        var rowStager = default(ExcelDataReaderRowStager);
        int dataRowsWritten = 0;
        int sourceRowNumber = 0;
        while (hasRow)
        {
            if (options.MaxRowCount is { } maxRowsBefore && dataRowsWritten >= maxRowsBefore)
                break;

            sourceRowNumber++;
            if (!plan.IsInitialized)
                plan = new DataReaderColumnPlan(reader);

            bool written = true;
            if (options.OnSerializeError is { } errorHandler)
            {
                if (stagedRow is null)
                {
                    columnNames = ExcelDataReaderRowWriter.CreateColumnNames(reader, fieldCount);
                    columnTypes = ExcelDataReaderRowWriter.CreateColumnTypes(reader, fieldCount);
                    stagedRow = new StagedExcelCell[fieldCount];
                }

                written = useAsyncFieldValues
                    ? await rowStager.TryStageRowAsync(reader, sheetWriter, fieldCount, plan, options, errorHandler, sheetName, sourceRowNumber, columnNames!, columnTypes!, stagedRow, cancellationToken).ConfigureAwait(false)
                    : rowStager.TryStageRow(reader, sheetWriter, fieldCount, plan, options, errorHandler, sheetName, sourceRowNumber, columnNames!, columnTypes!, stagedRow);

                if (written)
                    rowStager.CommitRow(sheetWriter, rowNumber++, stagedRow);
            }
            else
            {
                if (useAsyncFieldValues)
                    await rowWriter.WriteRowAsync(reader, sheetWriter, fieldCount, rowNumber++, options, plan, cancellationToken).ConfigureAwait(false);
                else
                    rowWriter.WriteRow(reader, sheetWriter, fieldCount, rowNumber++, options, plan);
            }

            if (written)
            {
                EnforceMaxOutputSize(sheetWriter, options);
                dataRowsWritten++;

                if (progress is not null && dataRowsWritten % intervalRows == 0)
                    progress.Report(new ExcelWriteProgress { RowsWritten = dataRowsWritten, SheetName = sheetName });

                if (options.MaxRowCount is { } maxRows && dataRowsWritten >= maxRows)
                    break;
            }

            hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (progress is not null && (dataRowsWritten == 0 || dataRowsWritten % intervalRows != 0))
            progress.Report(new ExcelWriteProgress { RowsWritten = dataRowsWritten, SheetName = sheetName });

        sheetWriter.Close();
        EnforceMaxOutputSize(sheetWriter, options);
    }

    private static void EnforceMaxOutputSize(XlsxWriter.SheetWriter sheetWriter, ExcelWriteOptions options)
    {
        if (options.MaxOutputSize is { } maxOutputSize && sheetWriter.BytesWritten > maxOutputSize)
            throw new ExcelException($"Maximum output size of {maxOutputSize} bytes exceeded.");
    }
}
