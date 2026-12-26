using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using HeroParser.Conversion;
using HeroParser.Excels.Xlsx;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Streaming;
using HeroParser.FixedWidths.Writing;
using HeroParser.Htbs.Records;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Writing;

namespace HeroParser.Cli;

/// <summary>Implements format conversion commands across CSV/TSV, JSONL, Excel, HTB, and Fixed-Width files.</summary>
internal sealed class CliConvertCommand(CliConsole console)
{
    private static readonly UTF8Encoding utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly CliJsonlToExcelConverter jsonlToExcelConverter = new();

    internal static bool TryParseWidths(string value, out int[] widths)
    {
        widths = [];
        string[] parts = value.Split(',');
        if (parts.Length == 0 || parts.Length > CliFileFormat.EXCEL_MAX_COLUMNS)
            return false;

        var parsed = new int[parts.Length];
        long total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i].Trim();
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int width) || width <= 0)
                return false;
            total += width;
            if (total > int.MaxValue)
                return false;
            parsed[i] = width;
        }

        widths = parsed;
        return true;
    }

    public bool Convert(string inputPath, string outputPath, char? delimiter, string? shapeName, string? sheet, CsvImportPlan? plan = null, int[]? widths = null)
    {
        if (!File.Exists(inputPath))
        {
            console.Error($"Input file not found: {inputPath}");
            return false;
        }

        console.Info($"Converting: {inputPath} -> {outputPath}");

        try
        {
            var inExt = CliFileFormat.GetFormatExtension(inputPath);
            var outExt = CliFileFormat.GetFormatExtension(outputPath);
            if (widths is not null && inExt != ".txt")
            {
                console.Error("--widths is only valid for fixed-width (.txt) input.");
                return false;
            }
            if ((inExt == ".xlsx" && CliFileFormat.DetectCompression(inputPath) != CliCompressionFormat.None)
                || (outExt == ".xlsx" && CliFileFormat.DetectCompression(outputPath) != CliCompressionFormat.None))
            {
                console.Error("Compressed Excel (.xlsx.gz/.br/.zst) paths are not supported; .xlsx files are already ZIP-compressed.");
                return false;
            }
            if (plan is not null)
            {
                if (!CliFileFormat.IsCsvInput(inputPath) || outExt != ".jsonl")
                {
                    console.Error("CSV import plans currently support CSV/TSV to JSONL conversion only.");
                    return false;
                }

                var (sample, sampleLength) = CliFileFormat.ReadCsvSample(inputPath);
                DetectedBom bom = EncodingBomSniffer.Detect(sample.AsSpan(0, sampleLength));
                if (bom.IsUtf32)
                {
                    console.Error("CSV import plans support UTF-8 only; this file has a UTF-32 BOM.");
                    return false;
                }
                if (bom.IsUtf16)
                {
                    console.Error("CSV import plans support UTF-8 only; this file has a UTF-16 BOM.");
                    return false;
                }

                var validation = Csv.ValidateFileAsync(inputPath, plan.ToValidationOptions())
                    .ConfigureAwait(false).GetAwaiter().GetResult();
                if (!validation.IsValid)
                {
                    console.Error($"Conversion stopped: CSV does not match the import plan ({validation.Errors[0].Message}). Run validate --plan for details.");
                    return false;
                }
            }

            char inputDelimiter = delimiter ?? (inExt == ".tsv" ? '\t' : ',');

            if (inExt == ".txt")
            {
                if (widths is null)
                {
                    console.Error("Conversion from Fixed-Width requires column widths. Pass --widths <w1,w2,...> (for example --widths 6,12,4).");
                    return false;
                }
                return ConvertFixedWidth(inputPath, outputPath, widths, outExt, delimiter, sheet ?? "Sheet1");
            }

            if (CliFileFormat.IsCsvInput(inputPath) && outExt == ".jsonl")
            {
                CsvToJsonlShape shape = CsvToJsonlShape.FlatObject();
                if (!string.IsNullOrWhiteSpace(shapeName))
                {
                    if (shapeName.Equals("openai", StringComparison.OrdinalIgnoreCase))
                        shape = CsvToJsonlShape.OpenAiChat("System", "Question", "Answer");
                    else if (shapeName.Equals("anthropic", StringComparison.OrdinalIgnoreCase))
                        shape = CsvToJsonlShape.AnthropicMessages("Question", "Answer");
                }

                var options = new CsvToJsonlOptions
                {
                    Delimiter = inputDelimiter,
                    AllowNewlinesInsideQuotes = true,
                    MaxColumnCount = CliFileFormat.EXCEL_MAX_COLUMNS,
                    MaxRowCount = int.MaxValue
                };
                ConvertCsvToJsonl(inputPath, outputPath, shape, options);
                console.Success($"Converted CSV to JSONL successfully.");
            }
            else if (inExt == ".jsonl" && outExt is ".csv" or ".tsv")
            {
                var options = new JsonlToCsvOptions
                {
                    Delimiter = delimiter ?? (outExt == ".tsv" ? '\t' : ',')
                };
                ConvertJsonlToCsv(inputPath, outputPath, options);
                console.Success($"Converted JSONL to CSV successfully.");
            }
            else if (CliFileFormat.IsCsvInput(inputPath) && outExt == ".xlsx")
            {
                ConvertCsvToExcel(inputPath, outputPath, inputDelimiter, sheet ?? "Sheet1");
                console.Success("Converted CSV to Excel successfully.");
            }
            else if (inExt == ".jsonl" && outExt == ".xlsx")
            {
                jsonlToExcelConverter.Convert(inputPath, outputPath, sheet ?? "Sheet1");
                console.Success("Converted JSONL to Excel successfully.");
            }
            else if (CliFileFormat.IsCsvInput(inputPath) && outExt == ".htb")
            {
                ConvertCsvToHtb(inputPath, outputPath, inputDelimiter);
                console.Success("Converted CSV to HTB successfully.");
            }
            else if (inExt == ".htb" && outExt is ".csv" or ".tsv")
            {
                var options = new HtbToCsvOptions
                {
                    Delimiter = delimiter ?? (outExt == ".tsv" ? '\t' : ','),
                    MaxRowCount = int.MaxValue
                };
                ConvertHtbToCsv(inputPath, outputPath, options);
                console.Success("Converted HTB to CSV successfully.");
            }
            else if (CliFileFormat.IsCsvInput(inputPath) && outExt == ".txt") // CSV -> FixedWidth
            {
                ConvertCsvToFixedWidth(inputPath, outputPath, inputDelimiter);
                console.Success($"Converted CSV to Fixed-Width successfully.");
            }
            else if (inExt == ".xlsx") // Excel -> CSV or JSONL
            {
                if (outExt is not (".csv" or ".jsonl"))
                {
                    console.Error($"Unsupported output extension from Excel: {outExt}");
                    return false;
                }
                var allRows = Excel.Read().WithoutHeader().FromSheet(sheet ?? "Sheet1").FromFile(inputPath);
                if (allRows.Count == 0)
                {
                    AtomicFileWriter.WriteEmptyFile(outputPath);
                    console.Warning("Excel sheet was empty.");
                    return true;
                }

                if (outExt == ".csv")
                {
                    WriteExcelRowsToCsv(allRows, outputPath, delimiter ?? ',');
                    console.Success("Converted Excel sheet to CSV successfully.");
                }
                else if (outExt == ".jsonl")
                {
                    WriteExcelRowsToJsonl(allRows, outputPath);
                    console.Success("Converted Excel sheet to JSONL successfully.");
                }
                else
                {
                    console.Error($"Unsupported output extension from Excel: {outExt}");
                    return false;
                }
            }
            else
            {
                console.Error($"Unsupported conversion direction from {inExt} to {outExt}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            console.Error($"Conversion failed: {ex.Message}");
            return false;
        }
    }

    private static void ConvertCsvToJsonl(string inputPath, string outputPath, CsvToJsonlShape shape, CsvToJsonlOptions options)
    {
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var inStream = CliFileFormat.OpenReadStream(inputPath);
            using var outStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            CsvToJsonlConverter.ConvertAsync(inStream, outStream, shape, options)
                .AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
        });
    }

    private static void ConvertJsonlToCsv(string inputPath, string outputPath, JsonlToCsvOptions options)
    {
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var inStream = CliFileFormat.OpenReadStream(inputPath);
            using var outStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            using var writer = new StreamWriter(outStream, utf8NoBom);
            JsonlToCsvConverter.Convert(inStream, writer, options);
        });
    }

    private static void WriteExcelRowsToCsv(List<string[]> rows, string outputPath, char delimiter)
    {
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            using var csvWriter = Csv.CreateStreamWriter(outStream, new CsvWriteOptions { Delimiter = delimiter }, Encoding.UTF8, leaveOpen: true);
            foreach (var row in rows)
                csvWriter.WriteRow(row);
        });
    }

    private static void WriteExcelRowsToJsonl(List<string[]> rows, string outputPath)
    {
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            using var writer = new Utf8JsonWriter(outStream);
            string[] headers = rows[0];
            foreach (var row in rows.Skip(1))
            {
                writer.WriteStartObject();
                for (int i = 0; i < Math.Min(headers.Length, row.Length); i++)
                    writer.WriteString(headers[i], row[i]);
                writer.WriteEndObject();
                writer.Flush();
                writer.Reset();
                outStream.WriteByte((byte)'\n');
            }
        });
    }

    private static void ConvertCsvToExcel(string inputPath, string outputPath, char delimiter, string sheetName)
    {
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outStream = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var xlsxWriter = XlsxWriter.CreateStreaming(outStream, leaveOpen: false);
            using var sheetWriter = xlsxWriter.StartSheet(sheetName);

            var reader = Csv.Read()
                .WithDelimiter(delimiter)
                .WithMaxColumns(CliFileFormat.EXCEL_MAX_COLUMNS)
                .WithMaxRows(int.MaxValue)
                .WithMaxRowSize(null)
                .AllowNewlinesInQuotes()
                .FromTextFileAsync(inputPath);
            try
            {
                int rowNum = 0;
                while (reader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                {
                    rowNum++;
                    var row = reader.Current;
                    if (rowNum == 1)
                    {
                        var headers = new string[row.ColumnCount];
                        for (int i = 0; i < headers.Length; i++)
                            headers[i] = row[i].UnquoteToString();
                        sheetWriter.WriteHeaderRow(headers);
                    }
                    else
                    {
                        sheetWriter.StartRow(rowNum);
                        for (int i = 0; i < row.ColumnCount; i++)
                            sheetWriter.WriteCellString(i + 1, row[i].UnquoteToString());
                        sheetWriter.EndRow();
                    }
                }
            }
            finally
            {
                reader.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
            }

            sheetWriter.Close();
        });
    }

    private static void ConvertCsvToFixedWidth(string inputPath, string outputPath, char delimiter)
    {
        string[] headers = [];
        int[] widths = [];

        var measureReader = Csv.Read()
            .WithDelimiter(delimiter)
            .WithMaxColumns(CliFileFormat.EXCEL_MAX_COLUMNS)
            .WithMaxRows(int.MaxValue)
            .WithMaxRowSize(null)
            .AllowNewlinesInQuotes()
            .FromTextFileAsync(inputPath);
        try
        {
            if (measureReader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
            {
                var headerRow = measureReader.Current;
                headers = new string[headerRow.ColumnCount];
                int[] maxLengths = new int[headerRow.ColumnCount];
                for (int i = 0; i < headers.Length; i++)
                {
                    string headerName = headerRow[i].UnquoteToString();
                    if (headerName.AsSpan().IndexOfAny('\r', '\n') >= 0)
                    {
                        throw new InvalidDataException(
                            $"Header column {i + 1} ('{headerName}') contains an embedded newline, which cannot be represented in line-delimited fixed-width output.");
                    }
                    headers[i] = headerName;
                    maxLengths[i] = headerName.Length;
                }

                long dataRowNumber = 0;
                while (measureReader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                {
                    dataRowNumber++;
                    var row = measureReader.Current;
                    for (int i = 0; i < headers.Length; i++)
                    {
                        string value = i < row.ColumnCount ? row[i].UnquoteToString() : "";
                        if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
                        {
                            throw new InvalidDataException(
                                $"Row {dataRowNumber}, column {i + 1} ('{headers[i]}') contains an embedded newline, which cannot be represented in line-delimited fixed-width output.");
                        }
                        if (value.Length > maxLengths[i])
                            maxLengths[i] = value.Length;
                    }
                }

                widths = new int[headers.Length];
                for (int i = 0; i < widths.Length; i++)
                    widths[i] = Math.Max(5, maxLengths[i] + 2);
            }
        }
        finally
        {
            measureReader.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
        }

        var outputFormat = CliFileFormat.DetectCompression(outputPath);
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            using var sw = new StreamWriter(outStream, utf8NoBom);
            using var fwWriter = new FixedWidthStreamWriter(sw, leaveOpen: true);

            if (headers.Length > 0)
            {
                var reader = Csv.Read()
                    .WithDelimiter(delimiter)
                    .WithMaxColumns(CliFileFormat.EXCEL_MAX_COLUMNS)
                    .WithMaxRows(int.MaxValue)
                    .WithMaxRowSize(null)
                    .AllowNewlinesInQuotes()
                    .FromTextFileAsync(inputPath);
                try
                {
                    if (reader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                    {
                        var headerRow = reader.Current;
                        for (int i = 0; i < widths.Length; i++)
                        {
                            string headerName = i < headerRow.ColumnCount ? headerRow[i].UnquoteToString() : "";
                            if (headerName.Length > widths[i])
                                throw new InvalidDataException($"Header column {i + 1} ('{headers[i]}') changed during conversion and exceeds measured width {widths[i]}.");
                            fwWriter.WriteField(headerName, widths[i], FieldAlignment.Left, ' ');
                        }
                        fwWriter.EndRow();

                        long dataRowNumber = 0;
                        while (reader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                        {
                            dataRowNumber++;
                            var row = reader.Current;
                            for (int i = 0; i < widths.Length; i++)
                            {
                                string value = i < row.ColumnCount ? row[i].UnquoteToString() : "";
                                if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
                                {
                                    throw new InvalidDataException(
                                        $"Row {dataRowNumber}, column {i + 1} ('{headers[i]}') contains an embedded newline, which cannot be represented in line-delimited fixed-width output.");
                                }
                                if (value.Length > widths[i])
                                    throw new InvalidDataException($"Row {dataRowNumber}, column {i + 1} ('{headers[i]}') exceeds measured width {widths[i]}.");
                                fwWriter.WriteField(value, widths[i], FieldAlignment.Left, ' ');
                            }
                            fwWriter.EndRow();
                        }
                    }
                }
                finally
                {
                    reader.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
                }
            }

            fwWriter.Flush();
        });
    }

    private static void ConvertHtbToCsv(string inputPath, string outputPath, HtbToCsvOptions options)
    {
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);

        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var inStream = CliFileFormat.OpenReadStream(inputPath, bufferSize: 4096, FileOptions.SequentialScan);
            using var outStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            using var writer = new StreamWriter(outStream, utf8NoBom);
            HtbToCsvConverter.Convert(inStream, writer, options);
        });
    }

    private bool ConvertFixedWidth(string inputPath, string outputPath, int[] widths, string outExt, char? delimiter, string sheetName)
    {
        if (widths.Length == 0 || widths.Any(w => w <= 0))
        {
            console.Error("--widths must be a comma-separated list of positive integers (for example 6,12,4).");
            return false;
        }

        switch (outExt)
        {
            case ".csv":
            case ".tsv":
                ConvertFixedWidthToCsv(inputPath, outputPath, widths, delimiter ?? (outExt == ".tsv" ? '\t' : ','));
                console.Success("Converted Fixed-Width to CSV successfully.");
                return true;
            case ".jsonl":
                ConvertFixedWidthToJsonl(inputPath, outputPath, widths);
                console.Success("Converted Fixed-Width to JSONL successfully.");
                return true;
            case ".xlsx":
                ConvertFixedWidthToExcel(inputPath, outputPath, widths, sheetName);
                console.Success("Converted Fixed-Width to Excel successfully.");
                return true;
            default:
                console.Error($"Unsupported conversion direction from Fixed-Width to {outExt}; use .csv, .tsv, .jsonl, or .xlsx.");
                return false;
        }
    }

    private static FixedWidthAsyncStreamReader OpenFixedWidthReader(string inputPath)
        => FixedWidth.Read()
            .WithMaxRows(int.MaxValue)
            .WithMaxInputSize(null)
            .AllowShortRows()
            .FromFileAsync(inputPath);

    private static string[] ReadFixedWidthFields(FixedWidthCharSpanRow row, int[] widths)
    {
        var fields = new string[widths.Length];
        int start = 0;
        for (int i = 0; i < widths.Length; i++)
        {
            fields[i] = row.GetField(start, widths[i]).ToString();
            start += widths[i];
        }
        return fields;
    }

    private static void ConvertFixedWidthToCsv(string inputPath, string outputPath, int[] widths, char delimiter)
    {
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outputStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            using var writer = Csv.CreateStreamWriter(outputStream, new CsvWriteOptions { Delimiter = delimiter }, utf8NoBom, leaveOpen: true);
            var reader = OpenFixedWidthReader(inputPath);
            try
            {
                while (reader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                {
                    writer.WriteRow(ReadFixedWidthFields(reader.Current, widths));
                }
                writer.Flush();
            }
            finally
            {
                reader.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
            }
        });
    }

    private static void ConvertFixedWidthToJsonl(string inputPath, string outputPath, int[] widths)
    {
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outputStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat);
            var reader = OpenFixedWidthReader(inputPath);
            try
            {
                if (!reader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                    return;

                string[] headers = ReadFixedWidthFields(reader.Current, widths);
                using var writer = new Utf8JsonWriter(outputStream);
                while (reader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                {
                    string[] values = ReadFixedWidthFields(reader.Current, widths);
                    writer.WriteStartObject();
                    for (int i = 0; i < headers.Length; i++)
                    {
                        writer.WriteString(headers[i], i < values.Length ? values[i] : "");
                    }
                    writer.WriteEndObject();
                    writer.Flush();
                    writer.Reset();
                    outputStream.WriteByte((byte)'\n');
                }
                writer.Flush();
            }
            finally
            {
                reader.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
            }
        });
    }

    private static void ConvertFixedWidthToExcel(string inputPath, string outputPath, int[] widths, string sheetName)
    {
        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outStream = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var xlsxWriter = XlsxWriter.CreateStreaming(outStream, leaveOpen: false);
            using var sheetWriter = xlsxWriter.StartSheet(sheetName);

            var reader = OpenFixedWidthReader(inputPath);
            try
            {
                int rowNum = 0;
                while (reader.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                {
                    string[] values = ReadFixedWidthFields(reader.Current, widths);
                    rowNum++;
                    if (rowNum == 1)
                    {
                        sheetWriter.WriteHeaderRow(values);
                    }
                    else
                    {
                        sheetWriter.StartRow(rowNum);
                        for (int i = 0; i < values.Length; i++)
                        {
                            sheetWriter.WriteCellString(i + 1, values[i]);
                        }
                        sheetWriter.EndRow();
                    }
                }
            }
            finally
            {
                reader.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
            }

            sheetWriter.Close();
        });
    }

    private static void ConvertCsvToHtb(string inputPath, string outputPath, char delimiter)
    {
        var inferred = Csv.InferSchemaFileAsync(inputPath, new CsvSchemaInferenceOptions
        {
            Delimiter = delimiter,
            MaxColumnCount = 2_048,
            DistinguishTemporalTypes = true,
            RequireLosslessNumericFormatting = true
        }).ConfigureAwait(false).GetAwaiter().GetResult();

        var columns = inferred.Columns.Select((c, i) => new HtbColumn(
            string.IsNullOrWhiteSpace(c.Name) ? $"Col{i + 1}" : c.Name,
            c.InferredType switch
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
            },
            isNullable: true)).ToList();

        var schema = new HtbSchema(columns);
        CliCompressionFormat outputFormat = CliFileFormat.DetectCompression(outputPath);

        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var inStream = CliFileFormat.OpenReadStream(inputPath, bufferSize: 4096,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            using var outStream = CliFileFormat.OpenWriteStream(stagingPath, outputFormat, bufferSize: 4096, FileOptions.Asynchronous);

            CsvToHtbConverter.ConvertAsync(inStream, outStream, schema, new CsvToHtbOptions
            {
                Delimiter = delimiter,
                AllowNewlinesInsideQuotes = true,
                MapByOrdinal = true,
                RejectExtraColumns = true,
                RejectLossyNumericValues = true,
                MaxInputRowCount = int.MaxValue,
                MaxInputRowSize = null
            }).ConfigureAwait(false).GetAwaiter().GetResult();
        });
    }
}
