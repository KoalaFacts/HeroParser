using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using HeroParser.Excels.Core;
using HeroParser.Excels.Writing;
using HeroParser.Excels.Xlsx;
using HeroParser.Internal;

namespace HeroParser;

public static partial class Excel
{
    private static readonly DateTime excelFirstExactSerialDateTime = new(1900, 3, 1);
    private static readonly DateOnly excelFirstExactSerialDateOnly = new(1900, 3, 1);

    private static bool IsExcelNumericDouble(double value) => value == 0d || double.IsNormal(value);

    private static bool RequiresTextDateTimeFallback(DateTime value)
        => value < excelFirstExactSerialDateTime || value.Ticks % TimeSpan.TicksPerSecond != 0;

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into an Excel (.xlsx) <see cref="Stream"/> without reflection.
    /// </summary>
    /// <param name="stream">The writable destination stream.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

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
                        columnNames = CreateColumnNames(reader, fieldCount);
                        columnTypes = CreateColumnTypes(reader, fieldCount);
                        stagedRow = new StagedExcelCell[fieldCount];
                    }

                    if (!TryStageDataReaderRow(reader, sheetWriter, fieldCount, plan, options, errorHandler, sheetName, sourceRowNumber, columnNames!, columnTypes!, stagedRow))
                        continue;

                    CommitStagedRow(sheetWriter, rowNumber++, stagedRow);
                }
                else
                {
                    WriteDataReaderRowToSheet(reader, sheetWriter, fieldCount, rowNumber++, options, plan);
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

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> to an Excel (.xlsx) file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    public static void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1")
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        using var fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteFromDataReader(fileStream, reader, options, sheetName, leaveOpen: false);
    }

    /// <summary>
    /// Serializes rows from an <see cref="IDataReader"/> into an in-memory Excel (.xlsx) byte array without reflection.
    /// </summary>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <returns>The generated .xlsx file payload.</returns>
    public static byte[] WriteFromDataReaderToBytes(
        IDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1")
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        using var ms = new MemoryStream();
        WriteFromDataReader(ms, reader, options, sheetName, leaveOpen: true);
        return ms.ToArray();
    }

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> into an Excel (.xlsx) <see cref="Stream"/> without reflection.
    /// </summary>
    /// <param name="stream">The writable destination stream.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static async ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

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
                    columnNames = CreateColumnNames(reader, fieldCount);
                    columnTypes = CreateColumnTypes(reader, fieldCount);
                    stagedRow = new StagedExcelCell[fieldCount];
                }

                written = useAsyncFieldValues
                    ? await TryStageDataReaderRowAsync(reader, sheetWriter, fieldCount, plan, options, errorHandler, sheetName, sourceRowNumber, columnNames!, columnTypes!, stagedRow, cancellationToken).ConfigureAwait(false)
                    : TryStageDataReaderRow(reader, sheetWriter, fieldCount, plan, options, errorHandler, sheetName, sourceRowNumber, columnNames!, columnTypes!, stagedRow);

                if (written)
                    CommitStagedRow(sheetWriter, rowNumber++, stagedRow);
            }
            else
            {
                if (useAsyncFieldValues)
                    await WriteDataReaderRowToSheetAsync(reader, sheetWriter, fieldCount, rowNumber++, options, plan, cancellationToken).ConfigureAwait(false);
                else
                    WriteDataReaderRowToSheet(reader, sheetWriter, fieldCount, rowNumber++, options, plan);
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

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> directly to an Excel (.xlsx) file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static async ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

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

    /// <summary>
    /// Asynchronously serializes rows from a <see cref="DbDataReader"/> into an in-memory Excel (.xlsx) byte array without reflection.
    /// </summary>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> resolving to the generated .xlsx file payload.</returns>
    public static async ValueTask<byte[]> WriteFromDataReaderToBytesAsync(
        DbDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        using var ms = new MemoryStream();
        await WriteFromDataReaderAsync(ms, reader, options, sheetName, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        return ms.ToArray();
    }
}
