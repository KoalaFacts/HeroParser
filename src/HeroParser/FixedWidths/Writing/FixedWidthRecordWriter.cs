using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.Internal;
using HeroParser.Validation;

namespace HeroParser.FixedWidths.Writing;

/// <summary>
/// Writes typed records to fixed-width format using column attributes.
/// </summary>
/// <typeparam name="T">The record type to write.</typeparam>
public sealed partial class FixedWidthRecordWriter<T>
{
    private readonly FieldDefinition[] fields;
    private readonly FixedWidthWriteOptions options;
    private readonly FixedWidthFieldFormatter formatter;

    /// <summary>
    /// Creates a new record writer with reflection-based field discovery.
    /// </summary>
    /// <param name="options">The writer options.</param>
    [RequiresUnreferencedCode("Reflection-based writing may not work with trimming. Use [GenerateBinder] attribute for AOT/trimming support.")]
    [RequiresDynamicCode("Reflection-based writing requires dynamic code. Use [GenerateBinder] attribute for AOT support.")]
    public FixedWidthRecordWriter(FixedWidthWriteOptions options)
    {
        this.options = options;
        formatter = new FixedWidthFieldFormatter(options);
        fields = BuildFieldDefinitions();
        PreferGeneratedWriter();

        // Calculate total record length from field definitions
        RecordLength = fields.Length > 0
            ? fields.Max(f => f.Start + f.Length)
            : 0;
    }

    /// <summary>
    /// Constructor for source-generated writers using templates.
    /// </summary>
    private FixedWidthRecordWriter(FixedWidthWriteOptions options, IReadOnlyList<WriterTemplate> templates)
    {
        this.options = options;
        formatter = new FixedWidthFieldFormatter(options);
        fields = InstantiateFieldDefinitions(templates);

        // Calculate total record length from field definitions
        RecordLength = fields.Length > 0
            ? fields.Max(f => f.Start + f.Length)
            : 0;
    }

    /// <summary>
    /// Creates a record writer from source-generated templates.
    /// </summary>
    /// <param name="options">Writer options.</param>
    /// <param name="templates">The generated templates.</param>
    /// <returns>A new record writer.</returns>
    public static FixedWidthRecordWriter<T> CreateFromTemplates(
        FixedWidthWriteOptions options,
        IReadOnlyList<WriterTemplate> templates)
    {
        return new FixedWidthRecordWriter<T>(options, templates);
    }

    /// <summary>
    /// Template for source-generated writers.
    /// </summary>
    /// <param name="MemberName">The property name.</param>
    /// <param name="SourceType">The property type.</param>
    /// <param name="Start">The 0-based start position in the record.</param>
    /// <param name="Length">The field width.</param>
    /// <param name="Alignment">The field alignment.</param>
    /// <param name="PadChar">The padding character.</param>
    /// <param name="Format">Optional format string for the value.</param>
    /// <param name="Getter">The getter delegate for extracting the value.</param>
    /// <param name="Validation">Optional write-side validation rules derived from <see cref="ValidateAttribute"/>.</param>
    public sealed record WriterTemplate(
        string MemberName,
        Type SourceType,
        int Start,
        int Length,
        FieldAlignment Alignment,
        char PadChar,
        string? Format,
        Func<T, object?> Getter,
        WritePropertyValidation? Validation = null);

    private static FieldDefinition[] InstantiateFieldDefinitions(IReadOnlyList<WriterTemplate> templates)
    {
        var layouts = new FixedWidthFieldLayout[templates.Count];
        for (int i = 0; i < templates.Count; i++)
        {
            var template = templates[i];
            layouts[i] = new FixedWidthFieldLayout(template.MemberName, template.Start, template.Length);
        }
        new FixedWidthFieldLayoutValidator(layouts).Validate();

        var result = new FieldDefinition[templates.Count];
        for (int i = 0; i < templates.Count; i++)
        {
            var template = templates[i];
            result[i] = new FieldDefinition
            {
                Name = template.MemberName,
                PropertyType = template.SourceType,
                Start = template.Start,
                Length = template.Length,
                Alignment = template.Alignment,
                PadChar = template.PadChar == '\0' ? ' ' : template.PadChar,
                UsesFallbackPadding = template.PadChar == '\0',
                Format = template.Format,
                Getter = template.Getter,
                Validation = template.Validation
            };
        }
        return result;
    }

    /// <summary>
    /// Gets the total record length calculated from field definitions.
    /// </summary>
    public int RecordLength { get; }

    /// <summary>
    /// Writes records to the stream writer.
    /// </summary>
    public void WriteRecords(FixedWidthStreamWriter writer, IEnumerable<T> records)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(records);

        if (options.WriteHeader)
        {
            WriteHeaderRow(writer);
        }

        int rowCount = 0;
        foreach (var record in records)
        {
            if (record is null) continue;

            if (options.MaxRowCount.HasValue && rowCount >= options.MaxRowCount.Value)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRowsWritten,
                    $"Maximum row count of {options.MaxRowCount.Value} exceeded");
            }

            if (WriteRecord(writer, record, rowCount + 1))
            {
                writer.EndRow();
            }
            rowCount++;
        }
    }

    /// <summary>
    /// Writes records asynchronously.
    /// </summary>
    public async ValueTask WriteRecordsAsync(
        FixedWidthStreamWriter writer,
        IAsyncEnumerable<T> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();

        if (options.WriteHeader)
        {
            WriteHeaderRow(writer);
        }

        int rowCount = 0;
        await foreach (var record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (record is null) continue;

            if (options.MaxRowCount.HasValue && rowCount >= options.MaxRowCount.Value)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRowsWritten,
                    $"Maximum row count of {options.MaxRowCount.Value} exceeded");
            }

            await writer.MakeRoomAsync(RecordLength, cancellationToken).ConfigureAwait(false);
            if (WriteRecord(writer, record, rowCount + 1))
            {
                writer.EndRow();
            }
            rowCount++;
        }
    }

    /// <summary>
    /// Writes records from IEnumerable asynchronously.
    /// </summary>
    public ValueTask WriteRecordsAsync(
        FixedWidthStreamWriter writer,
        IEnumerable<T> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();
        return WriteRecordsCoreAsync(writer, records, cancellationToken);
    }

    private async ValueTask WriteRecordsCoreAsync(
        FixedWidthStreamWriter writer,
        IEnumerable<T> records,
        CancellationToken cancellationToken)
    {
        if (options.WriteHeader)
        {
            WriteHeaderRow(writer);
        }

        int rowCount = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (record is null) continue;

            if (options.MaxRowCount.HasValue && rowCount >= options.MaxRowCount.Value)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRowsWritten,
                    $"Maximum row count of {options.MaxRowCount.Value} exceeded");
            }

            await writer.MakeRoomAsync(RecordLength, cancellationToken).ConfigureAwait(false);
            if (WriteRecord(writer, record, rowCount + 1))
            {
                writer.EndRow();
            }
            rowCount++;
        }
    }

    private void WriteHeaderRow(FixedWidthStreamWriter writer)
    {
        if (fields.Length == 0)
            return;

        char[]? rentedBuffer = null;
        Span<char> recordBuffer = RecordLength <= 256
            ? stackalloc char[RecordLength]
            : (rentedBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(RecordLength));

        try
        {
            var recordSpan = recordBuffer[..RecordLength];
            recordSpan.Fill(options.DefaultPadChar);

            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                var fieldSpan = recordSpan.Slice(field.Start, field.Length);
                fieldSpan.Fill(field.PadChar);
                formatter.WriteAligned(fieldSpan, field.Name.AsSpan(), field.Alignment, field.PadChar);
            }

            writer.WriteField(recordSpan, RecordLength);
            writer.EndRow();
        }
        finally
        {
            if (rentedBuffer is not null)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(rentedBuffer);
            }
        }
    }

    private bool WriteRecord(FixedWidthStreamWriter writer, T record, int rowNumber)
    {
        // The generated writer formats with the options of the output, so they have to be the same ones.
        if (directWriter is not null && ReferenceEquals(writer.Options, options) &&
            TryWriteRecordDirect(directWriter, writer, record, rowNumber))
        {
            return true;
        }

        // Rent or stackalloc buffer for the entire record
        char[]? rentedBuffer = null;
        Span<char> recordBuffer = RecordLength <= 256
            ? stackalloc char[RecordLength]
            : (rentedBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(RecordLength));

        try
        {
            var recordSpan = recordBuffer[..RecordLength];

            // Fill with default pad char
            recordSpan.Fill(options.DefaultPadChar);

            // Write each field into the buffer
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                var value = field.GetValue(record);

                // Validate field value before writing
                if (options.ValidationMode == ValidationMode.Strict && field.Validation is { HasAnyRule: true } rules)
                {
                    List<ValidationError> validationErrors = [];
                    rules.Validate(value, field.Name, rowNumber, i, validationErrors, options.Culture);
                    if (validationErrors.Count > 0)
                        throw new ValidationException(validationErrors);
                }

                try
                {
                    WriteFieldToBuffer(recordSpan, field, value);
                }
                catch (Exception ex) when (options.OnSerializeError is not null)
                {
                    var context = new FixedWidthSerializeErrorContext
                    {
                        Row = rowNumber,
                        Column = i,
                        MemberName = field.Name,
                        SourceType = field.PropertyType,
                        Value = value,
                        Exception = ex
                    };

                    var action = options.OnSerializeError(context);
                    if (action == FixedWidthSerializeErrorAction.Throw)
                        throw;
                    if (action == FixedWidthSerializeErrorAction.SkipRow)
                        return false; // Don't write this row
                    // FixedWidthSerializeErrorAction.WriteEmpty: Already filled with pad chars
                }
            }

            // Write the complete record buffer
            writer.WriteField(recordSpan, RecordLength);
            return true;
        }
        finally
        {
            if (rentedBuffer is not null)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(rentedBuffer);
            }
        }
    }

    private void WriteFieldToBuffer(Span<char> recordBuffer, FieldDefinition field, object? value)
    {
        var fieldSpan = recordBuffer.Slice(field.Start, field.Length);

        // Fill with field's pad char (may differ from default)
        fieldSpan.Fill(field.PadChar);

        if (value is null)
        {
            var nullText = options.NullValue.AsSpan();
            formatter.WriteAligned(fieldSpan, nullText, field.Alignment, field.PadChar);
            return;
        }

        // Format the value
        Span<char> formatted = stackalloc char[256];

        if (!formatter.TryFormatValue(value, formatted, field.Format, out int charsWritten))
        {
            // Fallback to string allocation
            var str = formatter.FormatValueToString(value, field.Format);
            formatter.WriteAligned(fieldSpan, str.AsSpan(), field.Alignment, field.PadChar);
            return;
        }

        formatter.WriteAligned(fieldSpan, formatted[..charsWritten], field.Alignment, field.PadChar);
    }

    [RequiresUnreferencedCode("Uses typeof(T).GetProperties; only reached via the [RequiresUnreferencedCode] constructor.")]
    [RequiresDynamicCode("Compiles property getters with Expression.Compile; only reached via the [RequiresDynamicCode] constructor.")]
    private static FieldDefinition[] BuildFieldDefinitions()
    {
        var type = typeof(T);
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => (Property: p, Attr: p.GetCustomAttribute<PositionalMapAttribute>()))
            .Where(x => x.Attr is not null)
            .OrderBy(x => x.Attr!.Start)
            .ToArray();

        var layouts = new FixedWidthFieldLayout[props.Length];
        for (int i = 0; i < props.Length; i++)
        {
            var (prop, attr) = props[i];
            layouts[i] = new FixedWidthFieldLayout(prop.Name, attr!.Start, attr.Length);
        }
        new FixedWidthFieldLayoutValidator(layouts).Validate();

        var fields = new FieldDefinition[props.Length];
        for (int i = 0; i < props.Length; i++)
        {
            var (prop, attr) = props[i];
            var parseAttr = prop.GetCustomAttribute<ParseAttribute>();
            var formatAttr = prop.GetCustomAttribute<FormatAttribute>();
            var validateAttr = prop.GetCustomAttribute<ValidateAttribute>();
            var validation = WritePropertyValidation.FromAttribute(validateAttr, requireAnyRule: true);
            fields[i] = new FieldDefinition
            {
                Name = prop.Name,
                PropertyType = prop.PropertyType,
                Start = attr!.Start,
                Length = attr.Length,
                Alignment = attr.Alignment,
                PadChar = attr.PadChar == '\0' ? ' ' : attr.PadChar,
                UsesFallbackPadding = attr.PadChar == '\0',
                Format = formatAttr?.WriteFormat ?? parseAttr?.Format,
                Getter = new PropertyAccessorCompiler(prop).CompileTypedGetter<T>(),
                Validation = validation
            };
        }

        return fields;
    }

    private readonly struct FieldDefinition
    {
        public required string Name { get; init; }
        public required Type PropertyType { get; init; }
        public required int Start { get; init; }
        public required int Length { get; init; }
        public required FieldAlignment Alignment { get; init; }
        public required char PadChar { get; init; }
        public required bool UsesFallbackPadding { get; init; }
        public required string? Format { get; init; }
        public required Func<T, object?> Getter { get; init; }
        public WritePropertyValidation? Validation { get; init; }

        public object? GetValue(T record) => Getter(record);
    }
}

