using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using HeroParser.Internal;
using HeroParser.Mapping;
using HeroParser.SeparatedValues.Mapping;
using HeroParser.Validation;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// Fluent builder for configuring and executing CSV writing operations.
/// </summary>
/// <typeparam name="T">The record type to write.</typeparam>
public sealed partial class CsvWriterBuilder<T>
{
    private char delimiter = ',';
    private char quote = '"';
    private string newLine = "\r\n";
    private QuoteStyle quoteStyle = QuoteStyle.WhenNeeded;
    private bool writeHeader = true;
    private bool excludeEmptyColumns;
    private CultureInfo culture = CultureInfo.InvariantCulture;
    private string nullValue = "";
    private string? dateTimeFormat;
    private string? dateOnlyFormat;
    private string? timeOnlyFormat;
    private string? timeSpanFormat;
    private string? numberFormat;
    private Encoding encoding = Encoding.UTF8;
    private int? maxRowCount;
    private CsvSerializeErrorHandler? onSerializeError;

    // Security and DoS protection
    private CsvInjectionProtection injectionProtection = CsvInjectionProtection.EscapeWithQuote;
    private IReadOnlySet<char>? additionalDangerousChars;
    private long? maxOutputSize;
    private int? maxFieldSize;
    private int? maxColumnCount;

    // Validation
    private ValidationMode validationMode = ValidationMode.Strict;

    // Progress reporting
    private IProgress<CsvWriteProgress>? writeProgress;
    private int writeProgressIntervalRows = 1000;

    // Cached options - invalidated when any setting changes
    private CsvWriteOptions? cachedOptions;

    // Map-based writing
    private ITabularWriteMapSource<T>? writeMapSource;

    internal CsvWriterBuilder() { }

    /// <summary>
    /// Sets the field delimiter character.
    /// </summary>
    /// <param name="delimiter">The delimiter character (must be ASCII).</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithDelimiter(char delimiter)
    {
        this.delimiter = delimiter;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the quote character used for escaping.
    /// </summary>
    /// <param name="quote">The quote character (must be ASCII).</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithQuote(char quote)
    {
        this.quote = quote;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the newline sequence for row endings.
    /// </summary>
    /// <param name="newLine">The newline sequence (typically "\r\n" or "\n").</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithNewLine(string newLine)
    {
        this.newLine = newLine;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures quoting to always quote all fields.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> AlwaysQuote()
    {
        quoteStyle = QuoteStyle.Always;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures quoting to never quote fields. Use with caution.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> NeverQuote()
    {
        quoteStyle = QuoteStyle.Never;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures quoting to quote only when necessary (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> QuoteWhenNeeded()
    {
        quoteStyle = QuoteStyle.WhenNeeded;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Enables writing a header row with property names.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithHeader()
    {
        writeHeader = true;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Disables writing a header row.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithoutHeader()
    {
        writeHeader = false;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Excludes columns from the output where all records have empty (null or "") values.
    /// Whitespace values are not considered empty.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// Requires materializing all records before writing to determine which columns are empty.
    /// Not suitable for unbounded streaming scenarios.
    /// </remarks>
    public CsvWriterBuilder<T> WithoutEmptyColumns()
    {
        excludeEmptyColumns = true;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the culture for formatting values.
    /// </summary>
    /// <param name="culture">The culture to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithCulture(CultureInfo culture)
    {
        this.culture = culture ?? CultureInfo.InvariantCulture;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the culture for formatting values using a culture name.
    /// </summary>
    /// <param name="cultureName">The culture name (e.g., "en-US", "de-DE").</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithCulture(string cultureName)
    {
        culture = CultureInfo.GetCultureInfo(cultureName);
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the string to write for null values.
    /// </summary>
    /// <param name="nullValue">The null representation.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithNullValue(string nullValue)
    {
        this.nullValue = nullValue ?? "";
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for DateTime values.
    /// </summary>
    /// <param name="format">The format string (e.g., "yyyy-MM-dd HH:mm:ss").</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithDateTimeFormat(string format)
    {
        dateTimeFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for DateOnly values.
    /// </summary>
    /// <param name="format">The format string (e.g., "yyyy-MM-dd").</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithDateOnlyFormat(string format)
    {
        dateOnlyFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for TimeOnly values.
    /// </summary>
    /// <param name="format">The format string (e.g., "HH:mm:ss").</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithTimeOnlyFormat(string format)
    {
        timeOnlyFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for <see cref="TimeSpan"/> values.
    /// </summary>
    /// <param name="format">The format string (e.g., "c" or "g").</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithTimeSpanFormat(string format)
    {
        timeSpanFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for numeric values.
    /// </summary>
    /// <param name="format">The format string (e.g., "N2", "F4", "C").</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithNumberFormat(string format)
    {
        numberFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the encoding for file output.
    /// </summary>
    /// <param name="encoding">The encoding to use.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// Encoding is used only for file/stream output and is not part of <see cref="CsvWriteOptions"/>.
    /// </remarks>
    public CsvWriterBuilder<T> WithEncoding(Encoding encoding)
    {
        this.encoding = encoding ?? Encoding.UTF8;
        // Note: encoding is not part of CsvWriteOptions, so no need to invalidate cachedOptions
        return this;
    }

    /// <summary>
    /// Sets the maximum number of rows to write (DoS protection).
    /// </summary>
    /// <param name="maxRows">The maximum number of rows, or null for unlimited.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets a callback to handle serialization errors.
    /// </summary>
    /// <param name="handler">The error handler callback.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> OnError(CsvSerializeErrorHandler handler)
    {
        onSerializeError = handler;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the validation mode for write operations. Default is <see cref="ValidationMode.Strict"/>.
    /// </summary>
    /// <param name="mode">The validation mode to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithValidationMode(ValidationMode mode)
    {
        validationMode = mode;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Enables CSV injection protection with the specified mode.
    /// </summary>
    /// <param name="mode">The protection mode (default: EscapeWithQuote).</param>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// CSV injection occurs when user-supplied data begins with characters like <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>,
    /// tab, or carriage return that spreadsheet applications interpret as formulas.
    /// </remarks>
    public CsvWriterBuilder<T> WithInjectionProtection(CsvInjectionProtection mode = CsvInjectionProtection.EscapeWithQuote)
    {
        injectionProtection = mode;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Adds additional characters to treat as dangerous for injection protection.
    /// </summary>
    /// <param name="chars">Additional dangerous characters.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithDangerousChars(params char[] chars)
    {
        additionalDangerousChars = chars.ToHashSet();
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the maximum total output size in characters (DoS protection).
    /// </summary>
    /// <param name="maxSize">The maximum size, or null for unlimited.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithMaxOutputSize(long? maxSize)
    {
        maxOutputSize = maxSize;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the maximum size for a single field in characters (DoS protection).
    /// </summary>
    /// <param name="maxSize">The maximum size, or null for unlimited.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithMaxFieldSize(int? maxSize)
    {
        maxFieldSize = maxSize;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of columns per row (DoS protection).
    /// </summary>
    /// <param name="maxColumns">The maximum columns, or null for unlimited.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithMaxColumnCount(int? maxColumns)
    {
        maxColumnCount = maxColumns;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the progress reporter for receiving write progress updates.
    /// </summary>
    /// <param name="progress">The progress reporter.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithProgress(IProgress<CsvWriteProgress> progress)
    {
        writeProgress = progress;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the number of rows between progress updates.
    /// </summary>
    /// <param name="intervalRows">The interval in rows.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvWriterBuilder<T> WithProgressInterval(int intervalRows)
    {
        writeProgressIntervalRows = intervalRows;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures a fluent map to control column layout and property extraction for writing.
    /// </summary>
    /// <param name="map">The map providing write templates.</param>
    /// <returns>This builder for method chaining.</returns>
    [RequiresUnreferencedCode("Fluent mapping uses reflection. Use [GenerateBinder] attribute for AOT/trimming support.")]
    [RequiresDynamicCode("Fluent mapping uses expression compilation. Use [GenerateBinder] attribute for AOT/trimming support.")]
    public CsvWriterBuilder<T> WithMap(ITabularWriteMapSource<T> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        writeMapSource = map;
        return this;
    }
}
