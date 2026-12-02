using System.Globalization;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Validation;

namespace HeroParser.Excels.Reading;

/// <summary>
/// Builder for reading all sheets in an Excel workbook as the same record type.
/// </summary>
/// <typeparam name="T">The record type to deserialize rows into.</typeparam>
public sealed class ExcelAllSheetsBuilder<T> where T : new()
{
    private readonly bool hasHeaderRow;
    private readonly bool caseSensitiveHeaders;
    private readonly bool allowMissingColumns;
    private readonly IReadOnlyList<string>? nullValues;
    private readonly CultureInfo culture;
    private readonly int? maxRows;
    private readonly int skipRows;
    private readonly IProgress<ExcelProgress>? progress;
    private readonly ValidationMode validationMode;
    private readonly ExcelDeserializeErrorHandler? onDeserializeError;

    internal ExcelAllSheetsBuilder(
        bool hasHeaderRow,
        bool caseSensitiveHeaders,
        bool allowMissingColumns,
        IReadOnlyList<string>? nullValues,
        CultureInfo culture,
        int? maxRows,
        int skipRows,
        IProgress<ExcelProgress>? progress,
        ValidationMode validationMode = ValidationMode.Strict,
        ExcelDeserializeErrorHandler? onDeserializeError = null)
    {
        this.hasHeaderRow = hasHeaderRow;
        this.caseSensitiveHeaders = caseSensitiveHeaders;
        this.allowMissingColumns = allowMissingColumns;
        this.nullValues = nullValues;
        this.culture = culture;
        this.maxRows = maxRows;
        this.skipRows = skipRows;
        this.progress = progress;
        this.validationMode = validationMode;
        this.onDeserializeError = onDeserializeError;
    }

    /// <summary>
    /// Sets the validation mode for record reading. Default is <see cref="ValidationMode.Strict"/>.
    /// </summary>
    /// <param name="mode">The validation mode to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelAllSheetsBuilder<T> WithValidationMode(ValidationMode mode)
    {
        return new ExcelAllSheetsBuilder<T>(hasHeaderRow, caseSensitiveHeaders, allowMissingColumns, nullValues, culture, maxRows, skipRows, progress, mode, onDeserializeError);
    }

    /// <summary>
    /// Reads all sheets from an Excel file on disk.
    /// </summary>
    /// <param name="path">The path to the .xlsx file.</param>
    /// <returns>A dictionary mapping sheet names to lists of deserialized records.</returns>
    public Dictionary<string, List<T>> FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return FromStream(stream);
    }

    /// <summary>
    /// Reads all sheets from a stream containing .xlsx data.
    /// </summary>
    /// <param name="stream">A seekable stream containing .xlsx data.</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves <paramref name="stream"/> open after reading.</param>
    /// <returns>A dictionary mapping sheet names to lists of deserialized records.</returns>
    public Dictionary<string, List<T>> FromStream(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var xlsxReader = new XlsxReader(stream, leaveOpen);
        var results = new Dictionary<string, List<T>>(StringComparer.Ordinal);

        foreach (var sheet in xlsxReader.Workbook.Sheets)
        {
            using var sheetReader = xlsxReader.OpenSheet(sheet);

            var perSheetBuilder = new ExcelRecordReaderBuilder<T>();
            ConfigureBuilder(perSheetBuilder);

            var records = perSheetBuilder.ReadRecords(sheetReader, sheet.Name);
            results[sheet.Name] = records;
        }

        return results;
    }

    private void ConfigureBuilder(ExcelRecordReaderBuilder<T> builder)
    {
        if (!hasHeaderRow)
            builder.WithoutHeader();
        if (caseSensitiveHeaders)
            builder.CaseSensitiveHeaders();
        if (allowMissingColumns)
            builder.AllowMissingColumns();
        if (nullValues is not null)
            builder.WithNullValues([.. nullValues]);
        builder.WithCulture(culture);
        if (maxRows.HasValue)
            builder.WithMaxRows(maxRows.Value);
        builder.SkipRows(skipRows);
        if (progress is not null)
            builder.WithProgress(progress);
        builder.WithValidationMode(validationMode);
        if (onDeserializeError is not null)
            builder.OnError(onDeserializeError);
    }
}
