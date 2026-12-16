using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Mapping;
using HeroParser.Validation;

namespace HeroParser.Excels.Writing;

public sealed partial class ExcelWriterBuilder<T> where T : new()
{
    /// <summary>
    /// Sets the culture used for formatting values.
    /// </summary>
    /// <param name="culture">The culture to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithCulture(CultureInfo culture)
    {
        this.culture = culture ?? CultureInfo.InvariantCulture;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the culture used for formatting values using a culture name.
    /// </summary>
    /// <param name="cultureName">The culture name (e.g., "en-US", "de-DE").</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithCulture(string cultureName)
    {
        culture = CultureInfo.GetCultureInfo(cultureName);
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the string written for null values.
    /// </summary>
    /// <param name="nullValue">The null representation.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithNullValue(string nullValue)
    {
        this.nullValue = nullValue ?? "";
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for <see cref="DateTime"/> values.
    /// </summary>
    /// <param name="format">The format string (e.g., "yyyy-MM-dd HH:mm:ss").</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithDateTimeFormat(string format)
    {
        dateTimeFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for <see cref="DateOnly"/> values.
    /// </summary>
    /// <param name="format">The format string (e.g., "yyyy-MM-dd").</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithDateOnlyFormat(string format)
    {
        dateOnlyFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for <see cref="TimeOnly"/> values.
    /// </summary>
    /// <param name="format">The format string (e.g., "HH:mm:ss").</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithTimeOnlyFormat(string format)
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
    public ExcelWriterBuilder<T> WithTimeSpanFormat(string format)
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
    public ExcelWriterBuilder<T> WithNumberFormat(string format)
    {
        numberFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of data rows to write.
    /// </summary>
    /// <param name="maxRows">The maximum number of rows, or <see langword="null"/> for unlimited.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the validation mode for write operations.
    /// </summary>
    /// <param name="mode">The validation mode to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithValidationMode(ValidationMode mode)
    {
        validationMode = mode;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Enables writing a header row with property names (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithHeader()
    {
        writeHeader = true;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Disables writing a header row.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithoutHeader()
    {
        writeHeader = false;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the name of the worksheet to create. Defaults to "Sheet1".
    /// </summary>
    /// <param name="name">The sheet name.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithSheetName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        sheetName = name;
        // sheetName is not part of ExcelWriteOptions, so no need to invalidate cachedOptions
        return this;
    }

    /// <summary>
    /// Registers a callback invoked when a serialization error occurs while writing a record.
    /// </summary>
    /// <remarks>
    /// This callback is only invoked for reflection-based writing. Source-generated writers
    /// (via <c>[GenerateBinder]</c>) bypass this handler for performance.
    /// </remarks>
    /// <param name="handler">
    /// A delegate that receives the error context and returns the action to take
    /// (<see cref="ExcelSerializeErrorAction.Throw"/>, <see cref="ExcelSerializeErrorAction.SkipRow"/>,
    /// or <see cref="ExcelSerializeErrorAction.WriteEmpty"/>).
    /// </param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> OnError(ExcelSerializeErrorHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        onSerializeError = handler;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of uncompressed worksheet XML bytes to write (DoS protection).
    /// </summary>
    /// <param name="maxBytes">
    /// The maximum size in bytes, or <see langword="null"/> to disable the limit (the default).
    /// </param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithMaxOutputSize(long? maxBytes)
    {
        maxOutputSize = maxBytes;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Enables progress reporting during writing.
    /// </summary>
    /// <param name="progress">The progress reporter to notify.</param>
    /// <param name="intervalRows">The interval in rows between progress reports. Defaults to 1000.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithProgress(IProgress<ExcelWriteProgress> progress, int intervalRows = 1000)
    {
        ArgumentNullException.ThrowIfNull(progress);
        writeProgress = progress;
        writeProgressIntervalRows = intervalRows > 0 ? intervalRows : 1000;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Overrides the property-to-column mapping using a fluent map source.
    /// </summary>
    /// <param name="mapSource">The map source that provides write templates.</param>
    /// <returns>This builder for method chaining.</returns>
    [RequiresUnreferencedCode("Fluent mapping uses reflection-based template building.")]
    [RequiresDynamicCode("Fluent mapping requires dynamic code for expression compilation.")]
    public ExcelWriterBuilder<T> WithMap(ITabularWriteMapSource<T> mapSource)
    {
        ArgumentNullException.ThrowIfNull(mapSource);
        writeMapSource = mapSource;
        return this;
    }

    /// <summary>
    /// Configures the header row styling.
    /// </summary>
    /// <param name="style">The styling configuration to apply.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithHeaderStyle(ExcelStyle style)
    {
        headerStyle = style;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures the header row styling using a builder delegate.
    /// </summary>
    /// <param name="configure">A delegate that configures the style.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithHeaderStyle(Func<ExcelStyle, ExcelStyle> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        headerStyle = configure(headerStyle ?? ExcelStyle.Create());
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures styling for a specific column/property.
    /// </summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="propertySelector">Expression selecting the property (e.g., p => p.Price).</param>
    /// <param name="style">The styling configuration to apply.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithColumnStyle<TProperty>(Expression<Func<T, TProperty>> propertySelector, ExcelStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        string propName = GetPropertyName(propertySelector);
        columnStyles[propName] = style;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures styling for a specific column/property using a builder delegate.
    /// </summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="propertySelector">Expression selecting the property (e.g., p => p.Price).</param>
    /// <param name="configure">A delegate that configures the style.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithColumnStyle<TProperty>(Expression<Func<T, TProperty>> propertySelector, Func<ExcelStyle, ExcelStyle> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        string propName = GetPropertyName(propertySelector);
        columnStyles[propName] = configure(columnStyles.TryGetValue(propName, out var existing) ? existing : ExcelStyle.Create());
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Explicitly merges a range of cells (e.g., "A1:B2") on the sheet.
    /// </summary>
    /// <param name="range">The cell range in A1 notation.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithMergeCells(string range)
    {
        ArgumentException.ThrowIfNullOrEmpty(range);
        mergedCellRanges.Add(new ExcelMergeRange(range));
        return this;
    }

    /// <summary>
    /// Explicitly merges a range of cells specified by 1-based start/end columns and rows.
    /// </summary>
    /// <param name="startColumn">The 1-based starting column index.</param>
    /// <param name="startRow">The 1-based starting row number.</param>
    /// <param name="endColumn">The 1-based ending column index.</param>
    /// <param name="endRow">The 1-based ending row number.</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithMergeCells(int startColumn, int startRow, int endColumn, int endRow)
    {
        if (startColumn <= 0 || startRow <= 0 || endColumn <= 0 || endRow <= 0)
            throw new ArgumentException("Column and row numbers must be 1-based and positive.");

        mergedCellRanges.Add(new ExcelMergeRange(startColumn, startRow, endColumn, endRow));
        return this;
    }

    /// <summary>
    /// Automatically merges duplicate contiguous values vertically in the column for the selected property.
    /// </summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="propertySelector">Expression selecting the property (e.g., p => p.Category).</param>
    /// <returns>This builder for method chaining.</returns>
    public ExcelWriterBuilder<T> WithMergeDuplicates<TProperty>(Expression<Func<T, TProperty>> propertySelector)
    {
        string propName = GetPropertyName(propertySelector);
        if (!autoMergeColumns.Contains(propName))
            autoMergeColumns.Add(propName);
        return this;
    }

    private static string GetPropertyName<TProperty>(Expression<Func<T, TProperty>> propertySelector)
    {
        ArgumentNullException.ThrowIfNull(propertySelector);

        Expression body = propertySelector.Body;
        if (body is UnaryExpression unaryExpr && unaryExpr.NodeType == ExpressionType.Convert)
        {
            body = unaryExpr.Operand;
        }

        if (body is MemberExpression memberExpr && memberExpr.Member is PropertyInfo propInfo)
        {
            return propInfo.Name;
        }

        throw new ArgumentException("Expression must select a property on the record type.", nameof(propertySelector));
    }

}
