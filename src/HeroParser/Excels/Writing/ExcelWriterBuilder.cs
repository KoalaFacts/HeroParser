using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Mapping;
using HeroParser.Validation;

namespace HeroParser.Excels.Writing;

/// <summary>
/// Fluent builder for configuring and executing Excel (.xlsx) writing operations.
/// </summary>
/// <typeparam name="T">The record type to write.</typeparam>
public sealed partial class ExcelWriterBuilder<T> where T : new()
{
    private CultureInfo culture = CultureInfo.InvariantCulture;
    private string nullValue = "";
    private string? dateTimeFormat;
    private string? dateOnlyFormat;
    private string? timeOnlyFormat;
    private string? timeSpanFormat;
    private string? numberFormat;
    private int? maxRowCount;
    private ValidationMode validationMode = ValidationMode.Strict;
    private bool writeHeader = true;
    private string sheetName = "Sheet1";

    private ExcelSerializeErrorHandler? onSerializeError;
    private long? maxOutputSize;
    private IProgress<ExcelWriteProgress>? writeProgress;
    private int writeProgressIntervalRows = 1000;
    private ITabularWriteMapSource<T>? writeMapSource;
    private ExcelStyle? headerStyle;
    private readonly Dictionary<string, ExcelStyle> columnStyles = new(StringComparer.Ordinal);
    private readonly List<ExcelMergeRange> mergedCellRanges = [];
    private readonly List<string> autoMergeColumns = [];

    // Cached options — invalidated when any setting changes
    private ExcelWriteOptions? cachedOptions;

    internal ExcelWriterBuilder() { }

    /// <summary>Gets the current options, building them if not already cached.</summary>
    internal ExcelWriteOptions GetOptions()
    {
        return cachedOptions ??= new ExcelWriteOptions
        {
            Culture = culture,
            NullValue = nullValue,
            DateTimeFormat = dateTimeFormat,
            DateOnlyFormat = dateOnlyFormat,
            TimeOnlyFormat = timeOnlyFormat,
            TimeSpanFormat = timeSpanFormat,
            NumberFormat = numberFormat,
            MaxRowCount = maxRowCount,
            ValidationMode = validationMode,
            WriteHeader = writeHeader,
            OnSerializeError = onSerializeError,
            MaxOutputSize = maxOutputSize,
            WriteProgress = writeProgress,
            WriteProgressIntervalRows = writeProgressIntervalRows,
        };
    }

    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    private ExcelRecordWriter<T> GetRecordWriter(ExcelWriteOptions options)
    {
        if (writeMapSource is null)
            return ExcelRecordWriterFactory.GetWriter<T>(options);

        // Convert format-agnostic TabularWriteColumn[] → Excel WriterTemplate[]
        var columns = writeMapSource.BuildWriteColumns();
        var excelTemplates = new ExcelRecordWriter<T>.WriterTemplate[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            var col = columns[i];
            excelTemplates[i] = new ExcelRecordWriter<T>.WriterTemplate(
                col.MemberName,
                col.SourceType,
                col.HeaderName,
                col.Format,
                col.Getter,
                col.Validation);
        }
        return ExcelRecordWriter<T>.CreateFromTemplates(options, excelTemplates);
    }

    private static async Task<List<T>> MaterializeAsync(IAsyncEnumerable<T> records, CancellationToken ct)
    {
        var list = new List<T>();
        await foreach (var record in records.WithCancellation(ct).ConfigureAwait(false))
            list.Add(record);
        return list;
    }
}

internal readonly record struct ExcelMergeRange
{
    public string? RangeString { get; }
    public int StartColumn { get; }
    public int StartRow { get; }
    public int EndColumn { get; }
    public int EndRow { get; }
    public bool IsCoordinate { get; }

    public ExcelMergeRange(string rangeString)
    {
        RangeString = rangeString;
        IsCoordinate = false;
        StartColumn = 0;
        StartRow = 0;
        EndColumn = 0;
        EndRow = 0;
    }

    public ExcelMergeRange(int startColumn, int startRow, int endColumn, int endRow)
    {
        RangeString = null;
        StartColumn = startColumn;
        StartRow = startRow;
        EndColumn = endColumn;
        EndRow = endRow;
        IsCoordinate = true;
    }
}
