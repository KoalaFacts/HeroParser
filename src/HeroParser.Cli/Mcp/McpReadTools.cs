using System.ComponentModel;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Validation;
using ModelContextProtocol;

namespace HeroParser.Cli.Mcp;

/// <summary>MCP tools that read files and never change them.</summary>
internal sealed class McpReadTools(McpFileAccess files)
{
    private const int INSPECT_ROWS = 1000;
    private const int MAX_COLUMNS = 1000;
    private const int MAX_REPORTED_ERRORS = 50;
    private const int MAX_ROWS_PER_PAGE = 500;
    private const int MAX_VALUE_CHARS = 4_000;
    private const int MAX_PAGE_CHARS = 100_000;

    [Description("Quickly samples a CSV or TSV file (up to 1000 rows): encoding, delimiter, column names and likely column types. Does not check the whole file.")]
    public Task<McpInspectResult> InspectFileAsync(
        [Description("File path; relative paths start at the first allowed directory")] string path,
        [Description("One character, or \\t for a tab; detected when omitted")] string? delimiter = null,
        CancellationToken cancellationToken = default)
        => new McpToolGuard(cancellationToken).RunAsync(async () =>
        {
            string file = ResolveCsv(path);
            var (sample, length) = CliFileFormat.ReadCsvSample(file);
            char used = McpToolGuard.ResolveDelimiter(delimiter, file);
            CsvDelimiterDetectionResult? detection = Detect(sample, length);
            int? confidence = string.IsNullOrEmpty(delimiter) && detection?.DetectedDelimiter == used ? detection.Confidence : null;

            await using var source = await CsvRowBatchSource.OpenAsync(file, used, MAX_COLUMNS).ConfigureAwait(false);
            var profiler = new DynamicProfiler(source.Headers);
            var rows = await source.ReadBatchAsync(INSPECT_ROWS).ConfigureAwait(false);
            foreach (string[] row in rows)
            {
                for (int i = 0; i < row.Length; i++)
                    profiler.ObserveCell(i, row[i]);
            }

            return new McpInspectResult(file, new FileInfo(file).Length, DescribeEncoding(sample, length), used.ToString(),
                confidence, rows.Count,
                [.. profiler.Columns.Select(c => new McpSampleColumn(c.Name, c.InferTypeName(), c.NullCount))]);
        });

    [Description("Checks the structure of a whole CSV or TSV file: consistent column counts and closed quotes. Returns the first 50 errors.")]
    public Task<McpValidateResult> ValidateFileAsync(
        [Description("File path; relative paths start at the first allowed directory")] string path,
        [Description("One character, or \\t for a tab; detected when omitted")] string? delimiter = null,
        CancellationToken cancellationToken = default)
        => new McpToolGuard(cancellationToken).RunAsync(async () =>
        {
            string file = ResolveCsv(path);
            char used = McpToolGuard.ResolveDelimiter(delimiter, file);
            var result = await Csv.ValidateFileAsync(file, new CsvValidationOptions
            {
                Delimiter = used,
                MaxRows = 0,
                ParseOptions = new CsvReadOptions
                {
                    Delimiter = used,
                    MaxColumnCount = MAX_COLUMNS,
                    MaxRowCount = int.MaxValue,
                    AllowNewlinesInsideQuotes = true
                }
            }, cancellationToken: cancellationToken).ConfigureAwait(false);

            return new McpValidateResult(file, result.IsValid, result.TotalRows, result.ColumnCount, used.ToString(),
                result.Errors.Count, result.StoppedEarly,
                [.. result.Errors.Take(MAX_REPORTED_ERRORS)
                    .Select(e => new McpValidationError(e.ErrorType.ToString(), e.Message, e.RowNumber, e.ColumnNumber))]);
        });

    [Description("Reads a whole CSV, TSV or Excel (.xlsx) file and returns statistics per column: type, empty values, range and most common values.")]
    public Task<McpProfileResult> ProfileFileAsync(
        [Description("File path; relative paths start at the first allowed directory")] string path,
        [Description("One character, or \\t for a tab; detected when omitted. CSV/TSV only")] string? delimiter = null,
        [Description("Excel sheet name; the first sheet when omitted")] string? sheet = null,
        CancellationToken cancellationToken = default)
        => new McpToolGuard(cancellationToken).RunAsync(async () =>
        {
            string file = files.ResolveInput(path);
            if (CliFileFormat.IsExcelInput(file))
            {
                var sheets = Excel.GetSheetNames(file);
                string used = SelectSheet(sheets, sheet);
                var (_, excelStats, excelRows, _) = CliCommands.ProfileExcel(file, used);
                return new McpProfileResult(file, used, sheets, excelRows, [.. excelStats.Select(DescribeColumn)]);
            }

            char usedDelimiter = McpToolGuard.ResolveDelimiter(delimiter, ResolveCsv(path));
            var (_, stats, rows) = await CliCommands.ProfileCsvAsync(file, usedDelimiter).ConfigureAwait(false);
            return new McpProfileResult(file, null, null, rows, [.. stats.Select(DescribeColumn)]);
        });

    [Description("Reads a page of data rows from a CSV, TSV or Excel (.xlsx) file. The first row of the file supplies the column names. When nextOffset is not null, pass it as offset to continue.")]
    public Task<McpReadRowsResult> ReadRowsAsync(
        [Description("File path; relative paths start at the first allowed directory")] string path,
        [Description("Number of data rows to skip")] long offset = 0,
        [Description("Maximum rows to return, 1 to 500; large rows can end the page earlier")] int limit = 50,
        [Description("One character, or \\t for a tab; detected when omitted. CSV/TSV only")] string? delimiter = null,
        [Description("Excel sheet name; the first sheet when omitted")] string? sheet = null,
        CancellationToken cancellationToken = default)
        => new McpToolGuard(cancellationToken).RunAsync(async () =>
        {
            if (offset < 0)
                throw new McpException("offset must not be negative.");
            if (limit is < 1 or > MAX_ROWS_PER_PAGE)
                throw new McpException($"limit must be from 1 to {MAX_ROWS_PER_PAGE}.");

            string file = files.ResolveInput(path);
            IReadOnlyList<string>? sheets = CliFileFormat.IsExcelInput(file) ? Excel.GetSheetNames(file) : null;
            string? usedSheet = sheets is null ? null : SelectSheet(sheets, sheet);
            await using IRowBatchSource source = usedSheet is null
                ? await CsvRowBatchSource.OpenAsync(file, McpToolGuard.ResolveDelimiter(delimiter, ResolveCsv(path)), MAX_COLUMNS).ConfigureAwait(false)
                : ExcelRowBatchSource.Open(file, usedSheet);

            await SkipAsync(source, offset, cancellationToken).ConfigureAwait(false);
            var (rows, more, shortened) = await ReadPageAsync(source, limit, cancellationToken).ConfigureAwait(false);
            return new McpReadRowsResult(file, usedSheet, sheets, source.Headers, offset, rows, more ? offset + rows.Count : null, shortened);
        });

    private string ResolveCsv(string path)
    {
        string file = files.ResolveInput(path);
        return CliFileFormat.IsCsvInput(file)
            ? file
            : throw new McpException($"Unsupported file type: {Path.GetFileName(file)}. Use .csv or .tsv (profile_file and read_rows also accept .xlsx).");
    }

    private static CsvDelimiterDetectionResult? Detect(byte[] sample, int length)
    {
        try
        {
            return CsvDelimiterDetector.Detect(EncodingBomSniffer.DecodeSample(sample.AsSpan(0, length)));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string DescribeEncoding(byte[] sample, int length)
    {
        DetectedBom bom = EncodingBomSniffer.Detect(sample.AsSpan(0, length));
        return bom.IsMultiByte || bom.Kind == BomKind.Utf8 ? $"{bom.Kind} (byte order mark)" : "Utf8 (assumed, no byte order mark)";
    }

    private static string SelectSheet(IReadOnlyList<string> sheets, string? requested)
    {
        if (sheets.Count == 0)
            throw new McpException("The workbook has no sheets.");
        if (requested is null)
            return sheets[0];
        return sheets.FirstOrDefault(name => name.Equals(requested, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"Sheet not found: {requested}. Available: {string.Join(", ", sheets)}");
    }

    private static async Task SkipAsync(IRowBatchSource source, long count, CancellationToken cancellationToken)
    {
        while (count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int batch = (int)Math.Min(count, 1000);
            if ((await source.ReadBatchAsync(batch).ConfigureAwait(false)).Count < batch)
                return;
            count -= batch;
        }
    }

    private static async Task<(List<string[]> Rows, bool More, int Shortened)> ReadPageAsync(
        IRowBatchSource source, int limit, CancellationToken cancellationToken)
    {
        var rows = new List<string[]>();
        int chars = 0;
        int shortened = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = await source.ReadBatchAsync(1).ConfigureAwait(false);
            if (next.Count == 0)
                return (rows, false, shortened);
            if (rows.Count == limit || chars >= MAX_PAGE_CHARS)
                return (rows, true, shortened);

            string[] row = next[0];
            for (int i = 0; i < row.Length; i++)
            {
                if (row[i].Length > MAX_VALUE_CHARS)
                {
                    row[i] = row[i][..MAX_VALUE_CHARS] + "...";
                    shortened++;
                }
                chars += row[i].Length;
            }
            rows.Add(row);
        }
    }

    private static McpProfileColumn DescribeColumn(DynamicColumnStats stats)
    {
        string type = stats.InferTypeName();
        bool numeric = type is "Integer" or "Decimal" && stats.NonNullCount > 0;
        McpValueCount[] top = numeric ? [] :
            [.. stats.ValueCounts.OrderByDescending(v => v.Value).Take(5).Select(v => new McpValueCount(Shorten(v.Key), v.Value))];
        return new McpProfileColumn(stats.Name, type, stats.NullCount,
            numeric ? FiniteOrNull(stats.Min) : null,
            numeric ? FiniteOrNull(stats.Max) : null,
            numeric ? FiniteOrNull(stats.Sum / stats.NonNullCount) : null,
            type == "String" ? stats.ValueCounts.Count : null, stats.CategoriesTruncated, top);
    }

    /// <summary>JSON has no NaN or infinity, and a file can contain both.</summary>
    private static double? FiniteOrNull(double value) => double.IsFinite(value) ? value : null;

    private static string Shorten(string value) => value.Length <= 200 ? value : value[..200] + "...";
}
