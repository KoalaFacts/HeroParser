using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Records;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.Validation;
using CustomConverterDictionary = System.Collections.Generic.IReadOnlyDictionary<System.Type, HeroParser.FixedWidths.Records.InternalFixedWidthConverter>;

namespace HeroParser.FixedWidths.Records.Binding;

/// <summary>
/// Binds fixed-width row data to typed record instances.
/// </summary>
/// <typeparam name="T">The record type to bind to.</typeparam>
internal sealed partial class FixedWidthRecordBinder<T> : IFixedWidthSourceBinder<T> where T : new()
{
    private static readonly ConcurrentDictionary<Type, List<FixedWidthBindingTemplate>> bindingCache = new();

    private readonly IReadOnlyList<FixedWidthFieldBinding> bindings;
    private readonly CultureInfo culture;
    private readonly FixedWidthDeserializeErrorHandler? errorHandler;
    private readonly HashSet<string>? nullValues;
    private readonly CustomConverterDictionary? customConverters;

    [RequiresUnreferencedCode("Reflection-based binding may not work with trimming. Use [GenerateBinder] attribute for AOT/trimming support.")]
    [RequiresDynamicCode("Reflection-based binding requires dynamic code. Use [GenerateBinder] attribute for AOT support.")]
    private FixedWidthRecordBinder(
        CultureInfo culture,
        FixedWidthDeserializeErrorHandler? errorHandler,
        IReadOnlyList<FixedWidthBindingTemplate> templates,
        IReadOnlyList<string>? nullValues = null,
        CustomConverterDictionary? customConverters = null)
    {
        this.culture = culture;
        this.errorHandler = errorHandler;
        this.nullValues = nullValues is { Count: > 0 } ? new HashSet<string>(nullValues, StringComparer.Ordinal) : null;
        this.customConverters = customConverters;
        bindings = InstantiateBindings(templates);
    }

    /// <summary>
    /// Creates a reflection-based binder for types without [GenerateBinder].
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based binding may not work with trimming. Use [GenerateBinder] attribute for AOT/trimming support.")]
    [RequiresDynamicCode("Reflection-based binding requires dynamic code. Use [GenerateBinder] attribute for AOT support.")]
    public static FixedWidthRecordBinder<T> Create(
        CultureInfo? culture,
        FixedWidthDeserializeErrorHandler? errorHandler,
        IReadOnlyList<string>? nullValues = null,
        CustomConverterDictionary? customConverters = null)
    {
        var templates = CreateTemplatesFromReflection();
        var layouts = new FixedWidthFieldLayout[templates.Count];
        for (int i = 0; i < templates.Count; i++)
        {
            var template = templates[i];
            layouts[i] = new FixedWidthFieldLayout(template.MemberName, template.Start, template.Length);
        }
        new FixedWidthFieldLayoutValidator(layouts).Validate();

        return new FixedWidthRecordBinder<T>(
            culture ?? CultureInfo.InvariantCulture,
            errorHandler,
            templates,
            nullValues,
            customConverters);
    }

    /// <summary>
    /// Binds a fixed-width row to a new record instance.
    /// </summary>
    /// <param name="row">The row to bind.</param>
    /// <param name="result">The bound record when successful.</param>
    /// <param name="errors">Optional list to collect validation errors. Not used by the reflection-based binder.</param>
    /// <returns>True if binding succeeded; otherwise false if the row should be skipped.</returns>
    public bool TryBind(FixedWidthCharSpanRow row, out T result, List<ValidationError>? errors = null)
    {
        var instance = new T();
        if (!BindInto(ref instance, row, errors))
        {
            result = default!;
            return false;
        }

        result = instance;
        return true;
    }

    /// <summary>
    /// Binds a fixed-width row into an existing record instance.
    /// </summary>
    /// <param name="instance">The existing instance to bind into.</param>
    /// <param name="row">The row to bind.</param>
    /// <param name="errors">Optional list to collect validation errors. Not used by the reflection-based binder.</param>
    /// <returns>True if binding succeeded, false if the row should be skipped.</returns>
    public bool BindInto(ref T instance, FixedWidthCharSpanRow row, List<ValidationError>? errors = null)
    {
        if (typeof(T).IsValueType)
        {
            object boxed = instance!;
            var success = BindIntoObject(boxed, row);
            if (success)
            {
                instance = (T)boxed;
            }
            return success;
        }

        if (instance is null)
        {
            throw new ArgumentNullException(nameof(instance));
        }

        return BindIntoObject(instance!, row);
    }

    private bool BindIntoObject(object instance, FixedWidthCharSpanRow row)
    {
        foreach (var binding in bindings)
        {
            var column = row.GetField(
                binding.Start,
                binding.Length,
                binding.PadChar,
                binding.Alignment);

            // Check if value matches null values list
            if (nullValues is not null && IsNullValue(column.CharSpan))
            {
                binding.SetValue(instance, null);
                continue;
            }

            if (!binding.TryConvert(column, out var value))
            {
                var rawValue = column.ToString();

                if (errorHandler is not null)
                {
                    var context = new FixedWidthErrorContext
                    {
                        RecordNumber = row.RecordNumber,
                        SourceLineNumber = row.SourceLineNumber,
                        FieldName = binding.MemberName,
                        RawValue = rawValue,
                        TargetType = binding.TargetType
                    };

                    var action = errorHandler(context, new FormatException(
                        $"Failed to convert field '{binding.MemberName}' value '{rawValue}' to {binding.TargetType.Name}."));

                    if (action == FixedWidthDeserializeErrorAction.SkipRecord)
                        return false;
                }

                throw new FixedWidthException(
                    FixedWidthErrorCode.ParseError,
                    $"Failed to convert field '{binding.MemberName}' value '{rawValue}' to {binding.TargetType.Name}.",
                    row.RecordNumber,
                    row.SourceLineNumber);
            }

            binding.SetValue(instance, value);
        }

        return true;
    }

    /// <summary>
    /// Checks if the span matches any configured null value using span comparison (no allocation).
    /// </summary>
    private bool IsNullValue(ReadOnlySpan<char> span)
    {
        if (nullValues is null)
            return false;

        foreach (var nullValue in nullValues)
        {
            if (span.SequenceEqual(nullValue.AsSpan()))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Binds all rows from a reader to records.
    /// </summary>
    /// <remarks>
    /// This method collects all records in memory since the ref struct reader
    /// cannot be used with iterators. Prefers the source-generated descriptor
    /// binder for <typeparamref name="T"/>; falls back to the reflection-based
    /// <see cref="Create"/> when options require error callbacks or custom converters,
    /// or when no descriptor binder is registered. The generator preserves public
    /// property metadata for the options path.
    /// </remarks>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:Members attributed with RequiresUnreferencedCode may break when trimming",
        Justification = "Generated records preserve public property metadata for error-handler and custom-converter reflection fallback. Setters use PropertyInfo.SetValue, not runtime code generation. Ungenerated records require preserved reflection metadata.")]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
        Justification = "Generated records preserve public property metadata for error-handler and custom-converter reflection fallback. Setters use PropertyInfo.SetValue, not runtime code generation. Ungenerated records require preserved reflection metadata.")]
    public static FixedWidthReadResult<T> Bind(
        FixedWidthCharSpanReader reader,
        CultureInfo? culture,
        FixedWidthDeserializeErrorHandler? errorHandler,
        IReadOnlyList<string>? nullValues = null,
        CustomConverterDictionary? customConverters = null,
        IProgress<FixedWidthProgress>? progress = null,
        int progressIntervalRows = 1000,
        ValidationMode validationMode = ValidationMode.Strict)
    {
        // Estimate capacity to avoid List resizing allocations
        var estimatedCapacity = reader.EstimateRowCount();

        // Prefer generated binder for boxing-free parsing + validation support
        if (errorHandler is null && customConverters is null &&
            FixedWidthRecordBinderFactory.TryCreateGeneratedBinder<T>(culture, nullValues, out var generatedBinder))
        {
            var errors = new List<ValidationError>();
            var records = BindWithTypedBinder(reader, generatedBinder!, estimatedCapacity, progress, progressIntervalRows, errors);
            return new FixedWidthReadResult<T>(records, errors, validationMode);
        }

        // Fall back to descriptor binder when no error handler and no custom converters
        if (errorHandler is null && customConverters is null &&
            FixedWidthRecordBinderFactory.TryCreateDescriptorBinder<T>(culture, nullValues, out var descriptorBinder))
        {
            var records = BindWithTypedBinder(reader, descriptorBinder!, estimatedCapacity, progress, progressIntervalRows, null);
            return new FixedWidthReadResult<T>(records, [], validationMode);
        }

        // Fall back to reflection-based binder
        var reflectionBinder = Create(culture, errorHandler, nullValues, customConverters);
        var resultList = new List<T>(estimatedCapacity);
        int recordsProcessed = 0;

        foreach (var row in reader)
        {
            if (reflectionBinder.TryBind(row, out var record))
            {
                resultList.Add(record);
            }

            recordsProcessed++;

            // Report progress
            if (progress is not null && recordsProcessed % progressIntervalRows == 0)
            {
                progress.Report(new FixedWidthProgress
                {
                    RecordsProcessed = recordsProcessed
                });
            }
        }

        // Report final progress
        progress?.Report(new FixedWidthProgress
        {
            RecordsProcessed = recordsProcessed
        });

        return new FixedWidthReadResult<T>(resultList, [], validationMode);
    }

    /// <summary>
    /// Binds records using an externally-provided binder (e.g., from a fluent map).
    /// </summary>
    public static FixedWidthReadResult<T> Bind(
        FixedWidthCharSpanReader reader,
        IFixedWidthSourceBinder<T> binder,
        IProgress<FixedWidthProgress>? progress = null,
        int progressIntervalRows = 1000,
        ValidationMode validationMode = ValidationMode.Strict)
    {
        var errors = new List<ValidationError>();
        var records = BindWithTypedBinder(reader, binder, reader.EstimateRowCount(),
            progress, progressIntervalRows, errors);
        return new FixedWidthReadResult<T>(records, errors, validationMode);
    }

    private static List<T> BindWithTypedBinder(
        FixedWidthCharSpanReader reader,
        IFixedWidthSourceBinder<T> binder,
        int estimatedCapacity,
        IProgress<FixedWidthProgress>? progress,
        int progressIntervalRows,
        List<ValidationError>? errors)
    {
        var results = new List<T>(estimatedCapacity);
        int recordsProcessed = 0;

        foreach (var row in reader)
        {
            if (binder.TryBind(row, out var record, errors))
            {
                results.Add(record);
            }

            recordsProcessed++;

            // Report progress
            if (progress is not null && recordsProcessed % progressIntervalRows == 0)
            {
                progress.Report(new FixedWidthProgress
                {
                    RecordsProcessed = recordsProcessed
                });
            }
        }

        // Report final progress
        progress?.Report(new FixedWidthProgress
        {
            RecordsProcessed = recordsProcessed
        });

        return results;
    }

    /// <summary>
    /// Iterates over all records, calling the callback for each one.
    /// Reuses a single record instance to minimize allocations.
    /// </summary>
    /// <remarks>
    /// This method allocates only ONE record object which is reused for each row.
    /// String properties still allocate new strings per row.
    /// For true zero-allocation, use the span-based row API directly.
    /// WARNING: The callback receives the same instance each time - copy data if needed.
    /// </remarks>
    public static void ForEach(
        FixedWidthCharSpanReader reader,
        CultureInfo? culture,
        IReadOnlyList<string>? nullValues,
        CustomConverterDictionary? customConverters,
        Action<T> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        // Try generated binder first (supports validation + best performance)
        if (customConverters is null &&
            FixedWidthRecordBinderFactory.TryCreateGeneratedBinder<T>(culture, nullValues, out var generatedBinder))
        {
            ForEachWithTypedBinder(reader, generatedBinder!, callback);
            return;
        }

        // Try descriptor binder for best performance (only when no custom converters)
        if (customConverters is null &&
            FixedWidthRecordBinderFactory.TryCreateDescriptorBinder<T>(culture, nullValues, out var descriptorBinder))
        {
            ForEachWithTypedBinder(reader, descriptorBinder!, callback);
            return;
        }

        // Fall back to generic binder
        var binder = Create(culture, null, nullValues, customConverters);
        var instance = new T();

        foreach (var row in reader)
        {
            if (binder.BindInto(ref instance, row))
            {
                callback(instance);
            }
        }
    }

    private static void ForEachWithTypedBinder(
        FixedWidthCharSpanReader reader,
        IFixedWidthSourceBinder<T> binder,
        Action<T> callback)
    {
        var instance = new T();

        foreach (var row in reader)
        {
            if (binder.BindInto(ref instance, row))
            {
                callback(instance);
            }
        }
    }

    [RequiresUnreferencedCode("Uses runtime-discovered converters which may require reflection for enum and generic ISpanParsable binding.")]
    [RequiresDynamicCode("Uses MakeGenericMethod for generic ISpanParsable converters.")]
    private List<FixedWidthFieldBinding> InstantiateBindings(IReadOnlyList<FixedWidthBindingTemplate> templates)
    {
        var list = new List<FixedWidthFieldBinding>(templates.Count);

        foreach (var template in templates)
        {
            var factory = new FixedWidthFieldConverterFactory(culture, customConverters);
            var converter = factory.CreateConverter(template.TargetType, template.Format);
            list.Add(new FixedWidthFieldBinding(
                template.MemberName,
                template.TargetType,
                template.Start,
                template.Length,
                template.PadChar,
                template.Alignment,
                converter,
                template.Setter));
        }

        return list;
    }

    [RequiresUnreferencedCode("Uses reflection over T.GetProperties; only reached via the [RequiresUnreferencedCode] Create method.")]
    [RequiresDynamicCode("Uses runtime-discovered property setters and converters; only reached via the [RequiresDynamicCode] Create method.")]
    private static IReadOnlyList<FixedWidthBindingTemplate> CreateTemplatesFromReflection()
        => bindingCache.GetOrAdd(typeof(T), _ => BuildTemplates());

    [RequiresUnreferencedCode("Uses reflection over T.GetProperties; only reached via the [RequiresUnreferencedCode] Create method.")]
    [RequiresDynamicCode("Uses runtime-discovered property setters and converters; only reached via the [RequiresDynamicCode] Create method.")]
    private static List<FixedWidthBindingTemplate> BuildTemplates()
    {
        var members = typeof(T)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.SetMethod is { IsStatic: false })
            .Select(p => (Property: p, Attribute: p.GetCustomAttribute<PositionalMapAttribute>()))
            .Where(x => x.Attribute is not null)
            .OrderBy(x => x.Attribute!.Start);

        var bindings = new List<FixedWidthBindingTemplate>();

        foreach (var (property, attribute) in members)
        {
            Action<object, object?> setter = property.SetValue;
            var parseAttr = property.GetCustomAttribute<ParseAttribute>();

            bindings.Add(new FixedWidthBindingTemplate(
                property.Name,
                property.PropertyType,
                attribute!.Start,
                attribute.Length,
                attribute.PadChar == '\0' ? ' ' : attribute.PadChar,
                attribute.Alignment,
                parseAttr?.Format,
                setter));
        }

        return bindings;
    }
}
