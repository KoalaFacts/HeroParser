using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.Htbs.Writing;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Streaming;

namespace HeroParser.Conversion;

/// <summary>
/// Converts CSV data directly into the High-Throughput Tabular Binary (HTB) format.
/// </summary>
public static class CsvToHtbConverter
{
    /// <summary>
    /// Converts a CSV string directly to the HTB format written into a stream, inferring the schema automatically.
    /// </summary>
    public static void Convert(string csvData, Stream htbStream, CsvToHtbOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(csvData);
        ArgumentNullException.ThrowIfNull(htbStream);
        options ??= CsvToHtbOptions.Default;

        HtbSchema schema = InferSchemaForConversion(csvData, options);
        var effectiveOptions = options with { MapByOrdinal = true };
        Convert(csvData, htbStream, schema, effectiveOptions);
    }

    /// <summary>
    /// Converts a CSV string directly to the HTB format written into a stream.
    /// </summary>
    public static void Convert(string csvData, Stream htbStream, HtbSchema schema, CsvToHtbOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(csvData);
        ArgumentNullException.ThrowIfNull(htbStream);
        ArgumentNullException.ThrowIfNull(schema);
        options ??= CsvToHtbOptions.Default;

        var parserReadOptions = new CsvReadOptions
        {
            Delimiter = options.Delimiter,
            Quote = options.Quote,
            EscapeCharacter = options.EscapeCharacter,
            AllowNewlinesInsideQuotes = options.AllowNewlinesInsideQuotes,
            MaxColumnCount = Math.Max(100, schema.Columns.Count + 1),
            MaxRowCount = ResolveMaxInputRowCount(options),
            MaxRowSize = options.MaxInputRowSize
        };
        using var rowReader = Csv.ReadFromText(csvData, parserReadOptions);

        var htbWriteOptions = new HtbWriteOptions
        {
            MaxRowCount = options.MaxRowCount,
            Progress = options.Progress,
            ProgressIntervalRows = options.ProgressIntervalRows
        };
        using var writer = new HtbStreamWriter(htbStream, htbWriteOptions, leaveOpen: true);
        writer.WriteHeader(schema);

        bool isFirst = true;
        int rowNumber = 0;
        int[]? csvIndices = null;
        var cellConverter = new CsvToHtbCellConverter(options);

        while (rowReader.MoveNext())
        {
            rowNumber++;
            var row = rowReader.Current;
            if (options.MaxInputRowSize is { } maxInputRowSize && row.Line.Length > maxInputRowSize)
                throw CsvException.RowSizeLimitExceeded(maxInputRowSize, isUtf8: false);
            if (options.RejectExtraColumns && row.ColumnCount > schema.Columns.Count)
            {
                throw new HtbException(
                    HtbErrorCode.SerializationError,
                    $"CSV row {rowNumber} has {row.ColumnCount} columns, which exceeds the HTB schema width of {schema.Columns.Count}.");
            }

            if (isFirst && options.HasHeaderRow)
            {
                isFirst = false;
                csvIndices = options.MapByOrdinal
                    ? MapSequential(schema)
                    : MapHeaders(row, schema, options);
                continue;
            }
            isFirst = false;

            csvIndices ??= MapSequential(schema);

            writer.IncrementRecordCount();
            cellConverter.ConvertRow(row, rowNumber, csvIndices, schema, writer);
        }

        writer.Flush();
    }

    /// <summary>
    /// Converts a CSV file directly to the HTB format written into a file path, inferring the schema automatically.
    /// </summary>
    public static void ConvertFile(string csvPath, string htbPath, CsvToHtbOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(csvPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(htbPath);

        using var inputStream = new CompressedFile(csvPath).OpenRead(
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var outputStream = new CompressedFile(htbPath).OpenWrite();
        ConvertAsync(inputStream, outputStream, options).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Converts a CSV file directly to the HTB format written into a file path.
    /// </summary>
    public static void ConvertFile(string csvPath, string htbPath, HtbSchema schema, CsvToHtbOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(csvPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(htbPath);
        ArgumentNullException.ThrowIfNull(schema);

        using var inputStream = new CompressedFile(csvPath).OpenRead(
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var outputStream = new CompressedFile(htbPath).OpenWrite();
        ConvertAsync(inputStream, outputStream, schema, options).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Asynchronously converts a CSV stream directly to the HTB format written into an output stream, inferring the schema automatically.
    /// </summary>
    public static async ValueTask ConvertAsync(
        Stream csvStream,
        Stream htbStream,
        CsvToHtbOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(csvStream);
        ArgumentNullException.ThrowIfNull(htbStream);
        options ??= CsvToHtbOptions.Default;

        Stream sourceStream = csvStream;
        MemoryStream? bufferedStream = null;
        if (!csvStream.CanSeek)
        {
            bufferedStream = new MemoryStream();
            await csvStream.CopyToAsync(bufferedStream, cancellationToken).ConfigureAwait(false);
            bufferedStream.Position = 0;
            sourceStream = bufferedStream;
        }

        try
        {
            HtbSchema schema = await InferSchemaForConversionAsync(sourceStream, options, cancellationToken)
                .ConfigureAwait(false);
            var effectiveOptions = options with { MapByOrdinal = true };
            await ConvertAsync(sourceStream, htbStream, schema, effectiveOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (bufferedStream is not null)
                await bufferedStream.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asynchronously converts a CSV stream directly to the HTB format written into an output stream.
    /// </summary>
    public static async ValueTask ConvertAsync(
        Stream csvStream,
        Stream htbStream,
        HtbSchema schema,
        CsvToHtbOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(csvStream);
        ArgumentNullException.ThrowIfNull(htbStream);
        ArgumentNullException.ThrowIfNull(schema);
        options ??= CsvToHtbOptions.Default;

        var (effectiveStream, ownsWrapper) = await PrepareUtf8InputStreamAsync(csvStream, cancellationToken).ConfigureAwait(false);
        try
        {
            var parserReadOptions = new CsvReadOptions
            {
                Delimiter = options.Delimiter,
                Quote = options.Quote,
                EscapeCharacter = options.EscapeCharacter,
                AllowNewlinesInsideQuotes = options.AllowNewlinesInsideQuotes,
                MaxColumnCount = Math.Max(100, schema.Columns.Count + 1),
                MaxRowCount = ResolveMaxInputRowCount(options),
                MaxRowSize = options.MaxInputRowSize
            };
            await using var rowReader = Csv.CreateAsyncStreamReader(effectiveStream, parserReadOptions, leaveOpen: true);

            var htbWriteOptions = new HtbWriteOptions
            {
                MaxRowCount = options.MaxRowCount,
                Progress = options.Progress,
                ProgressIntervalRows = options.ProgressIntervalRows
            };
            await using var writer = new HtbStreamWriter(htbStream, htbWriteOptions, leaveOpen: true);
            await writer.WriteHeaderAsync(schema, cancellationToken).ConfigureAwait(false);

            bool isFirst = true;
            int rowNumber = 0;
            int[]? csvIndices = null;
            var cellConverter = new CsvToHtbCellConverter(options);

            while (await rowReader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                rowNumber++;
                var row = rowReader.Current;
                if (options.RejectExtraColumns && row.ColumnCount > schema.Columns.Count)
                {
                    throw new HtbException(
                        HtbErrorCode.SerializationError,
                        $"CSV row {rowNumber} has {row.ColumnCount} columns, which exceeds the HTB schema width of {schema.Columns.Count}.");
                }

                if (isFirst && options.HasHeaderRow)
                {
                    isFirst = false;
                    csvIndices = options.MapByOrdinal
                        ? MapSequential(schema)
                        : MapHeaders(row, schema, options);
                    continue;
                }
                isFirst = false;

                csvIndices ??= MapSequential(schema);

                writer.IncrementRecordCount();
                cellConverter.ConvertRow(row, rowNumber, csvIndices, schema, writer);
            }

            await writer.FlushInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (ownsWrapper)
                await effectiveStream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static HtbSchema InferSchemaForConversion(string csvData, CsvToHtbOptions options)
    {
        if (options.HasHeaderRow)
        {
            var inferenceOptions = CreateInferenceOptions(options);
            CsvSchemaInferenceResult result;
            try
            {
                result = CsvSchemaInference.Infer(csvData, inferenceOptions);
            }
            catch (InvalidOperationException ex)
            {
                throw new HtbException(HtbErrorCode.SerializationError, "Cannot infer an HTB schema from empty CSV input.", ex);
            }

            return MapInferredSchema(result);
        }

        var headerlessReadOptions = new CsvReadOptions
        {
            Delimiter = options.Delimiter,
            Quote = options.Quote,
            EscapeCharacter = options.EscapeCharacter,
            AllowNewlinesInsideQuotes = options.AllowNewlinesInsideQuotes,
            MaxColumnCount = 2_048,
            MaxRowSize = options.MaxInputRowSize
        };
        using var rowReader = Csv.ReadFromText(csvData, headerlessReadOptions);
        if (!rowReader.MoveNext() || rowReader.Current.ColumnCount == 0)
            throw new HtbException(HtbErrorCode.SerializationError, "Cannot infer an HTB schema from empty CSV input.");

        return CreatePositionalStringSchema(rowReader.Current.ColumnCount);
    }

    private static async ValueTask<HtbSchema> InferSchemaForConversionAsync(
        Stream sourceStream,
        CsvToHtbOptions options,
        CancellationToken cancellationToken)
    {
        long startPosition = sourceStream.Position;
        if (options.HasHeaderRow)
        {
            var inferenceOptions = CreateInferenceOptions(options);
            CsvSchemaInferenceResult result;
            try
            {
                result = await CsvSchemaInference.InferAsync(sourceStream, inferenceOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new HtbException(HtbErrorCode.SerializationError, "Cannot infer an HTB schema from empty CSV input.", ex);
            }
            finally
            {
                sourceStream.Position = startPosition;
            }

            return MapInferredSchema(result);
        }

        try
        {
            var (effectiveStream, ownsWrapper) = await PrepareUtf8InputStreamAsync(sourceStream, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var headerlessReadOptions = new CsvReadOptions
                {
                    Delimiter = options.Delimiter,
                    Quote = options.Quote,
                    EscapeCharacter = options.EscapeCharacter,
                    AllowNewlinesInsideQuotes = options.AllowNewlinesInsideQuotes,
                    MaxColumnCount = 2_048,
                    MaxRowSize = options.MaxInputRowSize
                };
                await using var rowReader = Csv.CreateAsyncStreamReader(effectiveStream, headerlessReadOptions, leaveOpen: true);
                if (!await rowReader.MoveNextAsync(cancellationToken).ConfigureAwait(false) || rowReader.Current.ColumnCount == 0)
                    throw new HtbException(HtbErrorCode.SerializationError, "Cannot infer an HTB schema from empty CSV input.");

                return CreatePositionalStringSchema(rowReader.Current.ColumnCount);
            }
            finally
            {
                if (ownsWrapper)
                    await effectiveStream.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            sourceStream.Position = startPosition;
        }
    }

    private static CsvSchemaInferenceOptions CreateInferenceOptions(CsvToHtbOptions options) => new()
    {
        Delimiter = options.Delimiter,
        Quote = options.Quote,
        EscapeCharacter = options.EscapeCharacter,
        AllowNewlinesInsideQuotes = options.AllowNewlinesInsideQuotes,
        MaxColumnCount = 2_048,
        MaxRowSize = options.MaxInputRowSize is { } maxRowSize
            ? Math.Min(maxRowSize, CsvAsyncStreamReader.ABSOLUTE_MAX_BUFFER_SIZE)
            : CsvSchemaInferenceOptions.Default.MaxRowSize,
        DistinguishTemporalTypes = true,
        RequireLosslessNumericFormatting = options.RejectLossyNumericValues
    };

    private static HtbSchema MapInferredSchema(CsvSchemaInferenceResult result)
    {
        if (result.Columns.Count == 0)
            throw new HtbException(HtbErrorCode.SerializationError, "Cannot infer an HTB schema from empty CSV input.");

        var columns = new HtbColumn[result.Columns.Count];
        for (int i = 0; i < result.Columns.Count; i++)
        {
            var col = result.Columns[i];
            string name = string.IsNullOrWhiteSpace(col.Name) ? $"Col{i + 1}" : col.Name;
            HtbDataType dataType = col.InferredType switch
            {
                CsvInferredType.Integer => HtbDataType.Int32,
                CsvInferredType.Long => HtbDataType.Int64,
                CsvInferredType.Decimal => HtbDataType.Decimal,
                CsvInferredType.Boolean => HtbDataType.Boolean,
                CsvInferredType.DateTime => HtbDataType.DateTime,
                CsvInferredType.DateOnly => HtbDataType.DateOnly,
                CsvInferredType.TimeOnly => HtbDataType.TimeOnly,
                CsvInferredType.DateTimeOffset => HtbDataType.DateTimeOffset,
                CsvInferredType.TimeSpan => HtbDataType.TimeSpan,
                CsvInferredType.Guid => HtbDataType.Guid,
                _ => HtbDataType.String
            };
            columns[i] = new HtbColumn(name, dataType, isNullable: true);
        }

        return new HtbSchema(columns);
    }

    private static HtbSchema CreatePositionalStringSchema(int columnCount)
    {
        var columns = new HtbColumn[columnCount];
        for (int i = 0; i < columnCount; i++)
            columns[i] = new HtbColumn($"Col{i + 1}", HtbDataType.String, isNullable: true);

        return new HtbSchema(columns);
    }

    private static int ResolveMaxInputRowCount(CsvToHtbOptions options)
    {
        if (options.MaxInputRowCount is { } explicitCap)
            return explicitCap;

        if (options.MaxRowCount is > 0 and var recordCap)
        {
            long required = recordCap + (options.HasHeaderRow ? 1L : 0L);
            return (int)Math.Min(Math.Max(CsvReadOptions.Default.MaxRowCount, required), int.MaxValue);
        }

        return CsvReadOptions.Default.MaxRowCount;
    }

    private static async ValueTask<(Stream EffectiveStream, bool OwnsWrapper)> PrepareUtf8InputStreamAsync(
        Stream csvStream,
        CancellationToken cancellationToken)
    {
        var bom = new byte[4];
        int bytesRead = 0;
        while (bytesRead < bom.Length)
        {
            int read = await csvStream.ReadAsync(bom.AsMemory(bytesRead, bom.Length - bytesRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            bytesRead += read;
        }

        Stream wrapped = EncodingBomSniffer.WrapStreamAsUtf8(csvStream, bom.AsSpan(0, bytesRead), leaveOpen: true, out bool wrappedNewStream);
        return (wrapped, wrappedNewStream);
    }

    private static int[] MapHeaders<T>(CsvRow<T> headerRow, HtbSchema schema, CsvToHtbOptions options)
        where T : unmanaged, IEquatable<T>
    {
        if (headerRow.ColumnCount == 0)
        {
            throw new HtbException(HtbErrorCode.SerializationError, "CSV header row is empty.");
        }
        if (headerRow.ColumnCount > 2048)
        {
            throw new HtbException(HtbErrorCode.SerializationError, $"CSV header row contains too many columns ({headerRow.ColumnCount}). Maximum allowed is 2048.");
        }

        var cellConverter = new CsvToHtbCellConverter(options);
        var headers = new string[headerRow.ColumnCount];
        for (int i = 0; i < headerRow.ColumnCount; i++)
        {
            headers[i] = cellConverter.UnquoteToString(headerRow[i]);
        }

        var csvIndices = new int[schema.Columns.Count];
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            csvIndices[i] = Array.FindIndex(headers, h => string.Equals(h, schema.Columns[i].Name, StringComparison.OrdinalIgnoreCase));
        }
        return csvIndices;
    }

    private static int[] MapSequential(HtbSchema schema)
    {
        var csvIndices = new int[schema.Columns.Count];
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            csvIndices[i] = i;
        }
        return csvIndices;
    }
}
