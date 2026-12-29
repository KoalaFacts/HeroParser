using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.Validation;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// Interface for type-specific CSV record writers.
/// </summary>
/// <typeparam name="T">The record type to write.</typeparam>
internal interface ICsvRecordWriter<in T>
{
    /// <summary>
    /// Writes the header row for this record type.
    /// </summary>
    void WriteHeader(CsvStreamWriter writer);

    /// <summary>
    /// Writes a single record as a CSV row.
    /// </summary>
    void WriteRecord(CsvStreamWriter writer, T record);
}

/// <summary>
/// Reflection-based CSV record writer that extracts values from records.
/// </summary>
/// <typeparam name="T">The record type to write.</typeparam>
public sealed partial class CsvRecordWriter<T> : ICsvRecordWriter<T>
{
    private static readonly ConcurrentDictionary<Type, PropertyAccessor[]> propertyCache = new();

    private readonly PropertyAccessor[] accessors;
    private readonly CsvWriteOptions writerOptions;
    private readonly CsvEmptyColumnScanner emptyColumnScanner;
    private readonly bool needsEmptyColumnScan;

    // Reusable arrays to eliminate per-record allocations
    private readonly object?[] valuesBuffer;
    private readonly string?[] formatsBuffer;
    private readonly string[] headerBuffer;

    /// <summary>
    /// Creates a new reflection-based CSV record writer.
    /// </summary>
    /// <param name="options">Writer options, or null for defaults.</param>
    [RequiresUnreferencedCode("Reflection-based writing may not work with trimming. Use [GenerateBinder] attribute for AOT/trimming support.")]
    [RequiresDynamicCode("Reflection-based writing requires dynamic code. Use [GenerateBinder] attribute for AOT support.")]
    public CsvRecordWriter(CsvWriteOptions? options = null)
    {
        writerOptions = options ?? CsvWriteOptions.Default;
        accessors = propertyCache.GetOrAdd(typeof(T), BuildAccessors);
        emptyColumnScanner = CreateEmptyColumnScanner();
        needsEmptyColumnScan = emptyColumnScanner.NeedsScan;

        // Pre-allocate buffers based on accessor count
        int count = accessors.Length;
        valuesBuffer = new object?[count];
        formatsBuffer = new string?[count];
        headerBuffer = new string[count];

        // Pre-fill format buffer (formats don't change per-record)
        for (int i = 0; i < count; i++)
        {
            formatsBuffer[i] = accessors[i].Format;
            headerBuffer[i] = accessors[i].HeaderName;
        }
    }

    /// <summary>
    /// Constructor for source-generated writers using templates.
    /// </summary>
    private CsvRecordWriter(CsvWriteOptions options, IReadOnlyList<WriterTemplate> templates)
    {
        writerOptions = options;
        accessors = InstantiateAccessors(templates);
        emptyColumnScanner = CreateEmptyColumnScanner();
        needsEmptyColumnScan = emptyColumnScanner.NeedsScan;

        // Pre-allocate buffers based on accessor count
        int count = accessors.Length;
        valuesBuffer = new object?[count];
        formatsBuffer = new string?[count];
        headerBuffer = new string[count];

        // Pre-fill format buffer (formats don't change per-record)
        for (int i = 0; i < count; i++)
        {
            formatsBuffer[i] = accessors[i].Format;
            headerBuffer[i] = accessors[i].HeaderName;
        }
    }

    /// <summary>
    /// Creates a record writer from source-generated templates.
    /// </summary>
    /// <param name="options">Writer options.</param>
    /// <param name="templates">The generated templates.</param>
    /// <returns>A new record writer.</returns>
    public static CsvRecordWriter<T> CreateFromTemplates(
        CsvWriteOptions? options,
        IReadOnlyList<WriterTemplate> templates)
    {
        var resolvedOptions = options ?? CsvWriteOptions.Default;
        return new CsvRecordWriter<T>(resolvedOptions, templates);
    }

    /// <summary>
    /// Template for source-generated writers.
    /// </summary>
    /// <param name="MemberName">The property name.</param>
    /// <param name="SourceType">The property type.</param>
    /// <param name="HeaderName">The CSV column header name.</param>
    /// <param name="AttributeIndex">Optional explicit column index.</param>
    /// <param name="Format">Optional format string for the value.</param>
    /// <param name="Getter">The getter delegate for extracting the value.</param>
    /// <param name="ExcludeFromWriteIfAllEmpty">Whether to exclude this column from output when all values are empty.</param>
    /// <param name="Validation">Optional write-side validation rules derived from <see cref="ValidateAttribute"/>.</param>
    public sealed record WriterTemplate(
        string MemberName,
        Type SourceType,
        string HeaderName,
        int? AttributeIndex,
        string? Format,
        Func<T, object?> Getter,
        bool ExcludeFromWriteIfAllEmpty = false,
        WritePropertyValidation? Validation = null);

    private static PropertyAccessor[] InstantiateAccessors(IReadOnlyList<WriterTemplate> templates)
    {
        var result = new PropertyAccessor[templates.Count];
        for (int i = 0; i < templates.Count; i++)
        {
            var template = templates[i];
            result[i] = new PropertyAccessor(
                template.MemberName,
                template.HeaderName,
                template.Format,
                template.ExcludeFromWriteIfAllEmpty,
                obj => template.Getter((T)obj),
                template.Validation,
                isFormattedEnum: template.Format is not null &&
                    (Nullable.GetUnderlyingType(template.SourceType) ?? template.SourceType).IsEnum,
                template.Validation is { HasAnyRule: true } rules ? rules.GetUnboxedRangeCheck(template.SourceType) : null);
        }
        return result;
    }

    /// <inheritdoc/>
    public void WriteHeader(CsvStreamWriter writer)
    {
        writer.WriteRow(headerBuffer);
    }

    /// <inheritdoc/>
    public void WriteRecord(CsvStreamWriter writer, T record)
    {
        WriteRecordInternal(writer, record, rowNumber: 1);
    }

    /// <summary>
    /// Writes multiple records.
    /// </summary>
    public void WriteRecords(CsvStreamWriter writer, IEnumerable<T> records, bool includeHeader = true)
    {
        if (needsEmptyColumnScan)
        {
            var materialized = MaterializeRecords(records, writerOptions.MaxRowCount);
            WriteRecordsFiltered(writer, materialized, includeHeader);
            return;
        }

        int rowNumber = 0;
        int dataRowCount = 0;
        var maxRows = writerOptions.MaxRowCount;
        var progress = writerOptions.WriteProgress;
        var progressInterval = writerOptions.WriteProgressIntervalRows;

        if (includeHeader && writerOptions.WriteHeader)
        {
            WriteHeaderRow(writer);
            rowNumber++;
        }

        if (TryGetSpan(records, out var span))
        {
            WriteRecordsFromSpan(writer, span, rowNumber + 1);
            dataRowCount = span.Length;
        }
        else
        {
            foreach (var record in records)
            {
                rowNumber++;
                dataRowCount++;

                // Check MaxRowCount before writing
                if (maxRows.HasValue && dataRowCount > maxRows.Value)
                    throw CreateTooManyRowsException(maxRows.Value);

                WriteRecordInternal(writer, record, rowNumber);

                if (progress is not null && dataRowCount % progressInterval == 0)
                {
                    progress.Report(new CsvWriteProgress
                    {
                        RowsWritten = dataRowCount,
                        BytesWritten = writer.CharsWritten,
                    });
                }
            }
        }

        // Report final progress
        progress?.Report(new CsvWriteProgress
        {
            RowsWritten = dataRowCount,
            BytesWritten = writer.CharsWritten,
        });
    }

    /// <summary>
    /// Asynchronously writes multiple records using a sync writer (for backward compatibility).
    /// </summary>
    public async ValueTask WriteRecordsAsync(
        CsvStreamWriter writer,
        IAsyncEnumerable<T> records,
        bool includeHeader = true,
        CancellationToken cancellationToken = default)
    {
        if (needsEmptyColumnScan)
        {
            var materialized = await MaterializeRecordsAsync(records, writerOptions.MaxRowCount, cancellationToken).ConfigureAwait(false);
            WriteRecordsFiltered(writer, materialized, includeHeader);
            return;
        }

        int rowNumber = 0;
        int dataRowCount = 0;
        var maxRows = writerOptions.MaxRowCount;
        var progress = writerOptions.WriteProgress;
        var progressInterval = writerOptions.WriteProgressIntervalRows;

        if (includeHeader && writerOptions.WriteHeader)
        {
            WriteHeaderRow(writer);
            rowNumber++;
        }

        await foreach (var record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            rowNumber++;
            dataRowCount++;

            // Check MaxRowCount before writing
            if (maxRows.HasValue && dataRowCount > maxRows.Value)
                throw CreateTooManyRowsException(maxRows.Value);

            WriteRecordInternal(writer, record, rowNumber);

            if (progress is not null && dataRowCount % progressInterval == 0)
            {
                progress.Report(new CsvWriteProgress
                {
                    RowsWritten = dataRowCount,
                    BytesWritten = writer.CharsWritten,
                });
            }
        }

        progress?.Report(new CsvWriteProgress
        {
            RowsWritten = dataRowCount,
            BytesWritten = writer.CharsWritten,
        });
    }

    /// <summary>
    /// Asynchronously writes multiple records using a true async writer.
    /// This is the preferred method for high-performance async scenarios.
    /// </summary>
    public async ValueTask WriteRecordsAsync(
        CsvAsyncStreamWriter writer,
        IAsyncEnumerable<T> records,
        bool includeHeader = true,
        CancellationToken cancellationToken = default)
    {
        if (needsEmptyColumnScan)
        {
            var materialized = await MaterializeRecordsAsync(records, writerOptions.MaxRowCount, cancellationToken).ConfigureAwait(false);
            await WriteRecordsFilteredAsync(writer, materialized, includeHeader, cancellationToken).ConfigureAwait(false);
            return;
        }

        int rowNumber = 0;
        int dataRowCount = 0;
        var maxRows = writerOptions.MaxRowCount;
        var progress = writerOptions.WriteProgress;
        var progressInterval = writerOptions.WriteProgressIntervalRows;

        if (includeHeader && writerOptions.WriteHeader)
        {
            await writer.WriteRowAsync(headerBuffer, cancellationToken).ConfigureAwait(false);
            rowNumber++;
        }

        await foreach (var record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            rowNumber++;
            dataRowCount++;

            // Check MaxRowCount before writing
            if (maxRows.HasValue && dataRowCount > maxRows.Value)
                throw CreateTooManyRowsException(maxRows.Value);

            await WriteRecordInternalAsync(writer, record, rowNumber, cancellationToken).ConfigureAwait(false);

            if (progress is not null && dataRowCount % progressInterval == 0)
            {
                progress.Report(new CsvWriteProgress
                {
                    RowsWritten = dataRowCount,
                    BytesWritten = writer.CharsWritten,
                });
            }
        }

        progress?.Report(new CsvWriteProgress
        {
            RowsWritten = dataRowCount,
            BytesWritten = writer.CharsWritten,
        });
    }

    /// <summary>
    /// Asynchronously writes multiple records from an IEnumerable using a true async writer.
    /// Avoids IAsyncEnumerable overhead for in-memory collections.
    /// </summary>
    public async ValueTask WriteRecordsAsync(
        CsvAsyncStreamWriter writer,
        IEnumerable<T> records,
        bool includeHeader = true,
        CancellationToken cancellationToken = default)
    {
        if (needsEmptyColumnScan)
        {
            var materialized = MaterializeRecords(records, writerOptions.MaxRowCount);
            await WriteRecordsFilteredAsync(writer, materialized, includeHeader, cancellationToken).ConfigureAwait(false);
            return;
        }

        int rowNumber = 0;
        int dataRowCount = 0;
        var maxRows = writerOptions.MaxRowCount;
        var progress = writerOptions.WriteProgress;
        var progressInterval = writerOptions.WriteProgressIntervalRows;

        if (includeHeader && writerOptions.WriteHeader)
        {
            await writer.WriteRowAsync(headerBuffer, cancellationToken).ConfigureAwait(false);
            rowNumber++;
        }

        if (TryGetSpan(records, out _))
        {
            dataRowCount = await WriteRecordsFromSpanAsync(writer, records, rowNumber + 1, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rowNumber++;
                dataRowCount++;

                // Check MaxRowCount before writing
                if (maxRows.HasValue && dataRowCount > maxRows.Value)
                    throw CreateTooManyRowsException(maxRows.Value);

                await WriteRecordInternalAsync(writer, record, rowNumber, cancellationToken).ConfigureAwait(false);

                if (progress is not null && dataRowCount % progressInterval == 0)
                {
                    progress.Report(new CsvWriteProgress
                    {
                        RowsWritten = dataRowCount,
                        BytesWritten = writer.CharsWritten,
                    });
                }
            }
        }

        // Report final progress
        progress?.Report(new CsvWriteProgress
        {
            RowsWritten = dataRowCount,
            BytesWritten = writer.CharsWritten,
        });
    }

    [RequiresUnreferencedCode("Uses reflection over T.GetProperties; only reached via the [RequiresUnreferencedCode] constructor.")]
    [RequiresDynamicCode("Compiles property getters with Expression.Compile; only reached via the [RequiresDynamicCode] constructor.")]
    private static PropertyAccessor[] BuildAccessors(Type type)
    {
        var properties = type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetMethod is { IsStatic: false })
            .OrderBy(p => p.MetadataToken)
            .ToList();

        var accessors = new PropertyAccessor[properties.Count];
        for (int i = 0; i < properties.Count; i++)
        {
            var property = properties[i];
            var tabularMap = property.GetCustomAttribute<TabularMapAttribute>();
            var parseAttr = property.GetCustomAttribute<ParseAttribute>();
            var formatAttr = property.GetCustomAttribute<FormatAttribute>();
            var headerName = !string.IsNullOrWhiteSpace(tabularMap?.Name) ? tabularMap.Name : property.Name;
            var format = formatAttr?.WriteFormat ?? parseAttr?.Format;

            var validateAttr = property.GetCustomAttribute<ValidateAttribute>();
            var validation = WritePropertyValidation.FromAttribute(validateAttr);

            accessors[i] = new PropertyAccessor(
                property.Name,
                headerName,
                format,
                formatAttr?.ExcludeIfAllEmpty ?? false,
                new PropertyAccessorCompiler(property).CompileBoxedGetter(),
                validation);
        }

        return accessors;
    }

    private sealed class PropertyAccessor(string memberName, string headerName, string? format, bool excludeFromWriteIfAllEmpty, Func<object, object?> getter, WritePropertyValidation? validation = null, bool isFormattedEnum = false, NumericRangeCheck? range = null)
    {
        public string MemberName { get; } = memberName;
        public string HeaderName { get; } = headerName;
        public string? Format { get; } = format;
        public bool ExcludeFromWriteIfAllEmpty { get; } = excludeFromWriteIfAllEmpty;
        public WritePropertyValidation? Validation { get; } = validation;
        public bool IsFormattedEnum { get; } = isFormattedEnum;
        public NumericRangeCheck? Range { get; } = range;
        private readonly Func<object, object?> getter = getter;

        public object? GetValue(object instance) => getter(instance);
    }
}
