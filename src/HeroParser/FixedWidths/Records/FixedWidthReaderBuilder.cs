using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipelines;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths.Mapping;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.Validation;
using FixedWidthFactory = HeroParser.FixedWidth;

namespace HeroParser.FixedWidths.Records;

/// <summary>
/// Fluent builder for configuring and executing fixed-width file reading operations.
/// </summary>
/// <typeparam name="T">The record type to deserialize.</typeparam>
public sealed partial class FixedWidthReaderBuilder<T> where T : new()
{
    // Parser options
    private int? recordLength = null;
    private char defaultPadChar = ' ';
    private FieldAlignment defaultAlignment = FieldAlignment.Left;
    private int maxRecordCount = 100_000;
    private bool trackSourceLineNumbers = false;
    private bool skipEmptyLines = true;
    private bool allowShortRows = false;
    private char? commentCharacter = null;
    private bool hasHeaderRow = false;
    private bool caseSensitiveHeaders = false;
    private int skipRows = 0;
    private long? maxInputSize = 100 * 1024 * 1024; // 100 MB default

    // Record options
    private CultureInfo culture = CultureInfo.InvariantCulture;
    private FixedWidthDeserializeErrorHandler? onDeserializeError = null;
    private IReadOnlyList<string>? nullValues = null;
    private IProgress<FixedWidthProgress>? progress = null;
    private int progressIntervalRows = 1000;
    private ValidationMode validationMode = ValidationMode.Strict;

    // Encoding for file/stream operations
    private Encoding encoding = Encoding.UTF8;

    // Custom converters
    private Dictionary<Type, InternalFixedWidthConverter>? customConverters;

    // Fluent map source (bridges constraint gap with FixedWidthMap<T> which requires class, new())
    private IFixedWidthReadMapSource<T>? readMapSource;

    // Cached options - invalidated when any setting changes
    private FixedWidthReadOptions? cachedOptions;

    internal FixedWidthReaderBuilder() { }

    /// <summary>
    /// Sets the fixed record length for non-line-based parsing.
    /// When specified, records are read as fixed-length blocks without regard to line endings.
    /// </summary>
    /// <param name="length">The record length in characters.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithRecordLength(int length)
    {
        recordLength = length;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets line-based parsing mode where each line is a record (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> LineBased()
    {
        recordLength = null;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the default padding character for all fields.
    /// </summary>
    /// <param name="padChar">The padding character (default: space).</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithDefaultPadChar(char padChar)
    {
        defaultPadChar = padChar;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the default field alignment for all fields.
    /// </summary>
    /// <param name="alignment">The alignment determining which side to trim.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithDefaultAlignment(FieldAlignment alignment)
    {
        defaultAlignment = alignment;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the maximum number of records to parse.
    /// </summary>
    /// <param name="maxRows">The maximum record count.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithMaxRows(int maxRows)
    {
        maxRecordCount = maxRows;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Enables source line number tracking for error reporting.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> TrackLineNumbers()
    {
        trackSourceLineNumbers = true;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets whether to skip empty lines (only applies to line-based parsing).
    /// </summary>
    /// <param name="skip">True to skip empty lines (default), false to include them.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> SkipEmptyLines(bool skip = true)
    {
        skipEmptyLines = skip;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Includes empty lines as records (only applies to line-based parsing).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> IncludeEmptyLines()
    {
        skipEmptyLines = false;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets whether to allow rows that are shorter than expected.
    /// When enabled, fields that extend beyond the row's actual length return empty values.
    /// </summary>
    /// <param name="allow">True to allow short rows (default when called), false to throw on short rows.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// This is useful when parsing files where trailing fields may be omitted if empty,
    /// similar to how CSV parsers handle missing columns at the end of rows.
    /// </remarks>
    public FixedWidthReaderBuilder<T> AllowShortRows(bool allow = true)
    {
        allowShortRows = allow;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets whether to allow rows that are shorter than expected.
    /// This is an alias for <see cref="AllowShortRows(bool)"/> to mirror CSV naming conventions.
    /// </summary>
    public FixedWidthReaderBuilder<T> AllowMissingColumns(bool allow = true)
        => AllowShortRows(allow);

    /// <summary>
    /// Sets the comment character. Lines starting with this character are skipped.
    /// Only applies to line-based parsing.
    /// </summary>
    /// <param name="commentChar">The comment character (e.g., '#').</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithCommentCharacter(char commentChar)
    {
        commentCharacter = commentChar;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Indicates that the first data row (after any skipped rows) is a header row that should be discarded.
    /// Unlike CSV, fixed-width columns are positional, so the header is not used for column resolution.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithHeader()
    {
        hasHeaderRow = true;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Indicates that the data does not include a header row (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithoutHeader()
    {
        hasHeaderRow = false;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Enables case-sensitive header name matching when inline <c>Map&lt;TProperty&gt;()</c>
    /// with <c>WithHeaderName</c> is used alongside <see cref="WithHeader"/>.
    /// By default, header name matching is case-insensitive.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> CaseSensitiveHeaders()
    {
        caseSensitiveHeaders = true;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Skips the specified number of rows before parsing data.
    /// The header row (if <see cref="WithHeader"/> was called) is expected after the skipped rows.
    /// </summary>
    /// <param name="rowCount">The number of rows to skip.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> SkipRows(int rowCount)
    {
        skipRows = rowCount;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the maximum input size in bytes for file and stream operations.
    /// </summary>
    /// <param name="maxBytes">The maximum size in bytes, or null to disable the limit.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithMaxInputSize(long? maxBytes)
    {
        maxInputSize = maxBytes;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the culture for parsing values.
    /// </summary>
    /// <param name="culture">The culture to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithCulture(CultureInfo culture)
    {
        this.culture = culture ?? CultureInfo.InvariantCulture;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the culture for parsing values using a culture name.
    /// </summary>
    /// <param name="cultureName">The culture name (e.g., "en-US", "de-DE").</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithCulture(string cultureName)
    {
        culture = CultureInfo.GetCultureInfo(cultureName);
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the error handler for deserialization errors.
    /// </summary>
    /// <param name="handler">The error handler delegate.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> OnError(FixedWidthDeserializeErrorHandler handler)
    {
        onDeserializeError = handler;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets values that should be treated as null during parsing.
    /// </summary>
    /// <param name="values">The string values to treat as null.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithNullValues(params string[] values)
    {
        nullValues = values;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the progress reporter for receiving parsing progress updates.
    /// </summary>
    /// <param name="progressReporter">The progress reporter.</param>
    /// <param name="intervalRows">Rows between progress updates (default 1000).</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithProgress(IProgress<FixedWidthProgress> progressReporter, int intervalRows = 1000)
    {
        progress = progressReporter;
        progressIntervalRows = intervalRows;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets how validation errors are surfaced during record reading.
    /// </summary>
    /// <param name="mode">
    /// Use <see cref="ValidationMode.Strict"/> (default) to throw a <see cref="ValidationException"/> when errors are found,
    /// or <see cref="ValidationMode.Lenient"/> to collect errors silently and exclude invalid rows.
    /// </param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithValidationMode(ValidationMode mode)
    {
        validationMode = mode;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the encoding for file and stream operations.
    /// </summary>
    /// <param name="encoding">The encoding to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithEncoding(Encoding encoding)
    {
        this.encoding = encoding ?? Encoding.UTF8;
        return this;
    }

    /// <summary>
    /// Registers a custom type converter for a specific type.
    /// </summary>
    /// <typeparam name="TValue">The type to convert to.</typeparam>
    /// <param name="converter">The converter delegate.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// Custom converters take precedence over built-in converters. Use this to handle domain-specific
    /// types like Money, Address, or other value objects that are not natively supported.
    /// <para>
    /// The converter receives the column value, the culture from <see cref="WithCulture(CultureInfo)"/>, and the format
    /// string from <see cref="ParseAttribute.Format"/> if specified.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var builder = FixedWidth.Read&lt;Transaction&gt;()
    ///     .RegisterConverter&lt;Money&gt;((value, culture, format, out result) =>
    ///     {
    ///         if (decimal.TryParse(value, NumberStyles.Currency, culture, out var amount))
    ///         {
    ///             result = new Money(amount);
    ///             return true;
    ///         }
    ///         result = default;
    ///         return false;
    ///     });
    /// </code>
    /// </example>
    public FixedWidthReaderBuilder<T> RegisterConverter<TValue>(FixedWidthTypeConverter<TValue> converter)
    {
        ArgumentNullException.ThrowIfNull(converter);

        customConverters ??= [];
        customConverters[typeof(TValue)] = WrapConverter(converter);
        InvalidateCache();
        return this;
    }

    private static InternalFixedWidthConverter WrapConverter<TValue>(FixedWidthTypeConverter<TValue> converter)
    {
        return WrapperImpl;

        bool WrapperImpl(ReadOnlySpan<char> value, CultureInfo culture, string? format, out object? result)
        {
            if (converter(value, culture, format, out var typedResult))
            {
                result = typedResult;
                return true;
            }
            result = null;
            return false;
        }
    }

    /// <summary>
    /// Configures a fluent map to control field layout and property binding for reading.
    /// </summary>
    /// <param name="map">The map providing read descriptors.</param>
    /// <returns>This builder for method chaining.</returns>
    [RequiresUnreferencedCode("Fluent mapping uses reflection. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Fluent mapping uses expression compilation. Use [GenerateBinder] for AOT/trimming support.")]
    public FixedWidthReaderBuilder<T> WithMap(IFixedWidthReadMapSource<T> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        readMapSource = map;
        return this;
    }

    /// <summary>
    /// Maps a property to a fixed-width field using inline fluent configuration.
    /// </summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="property">An expression selecting the property to map (e.g., <c>t =&gt; t.Name</c>).</param>
    /// <param name="configure">Optional configuration action. When null, uses field defaults with no position set.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// Cannot be combined with <see cref="WithMap"/>. Calling both throws <see cref="InvalidOperationException"/>.
    /// </remarks>
    [RequiresUnreferencedCode("Inline mapping uses reflection and expression compilation. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Inline mapping uses expression compilation. Use [GenerateBinder] for AOT/trimming support.")]
    public FixedWidthReaderBuilder<T> Map<TProperty>(
        Expression<Func<T, TProperty>> property,
        Action<FixedWidthFieldBuilder>? configure = null)
    {
        if (readMapSource is not null and not InlineFixedWidthMapWrapper<T>)
            throw new InvalidOperationException("Cannot call Map() after WithMap(). Use one approach or the other.");

        var wrapper = (readMapSource as InlineFixedWidthMapWrapper<T>) ?? CreateInlineWrapper();
        wrapper.Map(property, configure);
        return this;
    }

    [RequiresUnreferencedCode("Inline mapping uses reflection and expression compilation.")]
    [RequiresDynamicCode("Inline mapping uses expression compilation.")]
    private InlineFixedWidthMapWrapper<T> CreateInlineWrapper()
    {
        var wrapper = new InlineFixedWidthMapWrapper<T>();
        readMapSource = wrapper;
        return wrapper;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateCache()
    {
        cachedOptions = null;
    }

    private FixedWidthReadOptions GetOptions()
    {
        return cachedOptions ??= new FixedWidthReadOptions
        {
            RecordLength = recordLength,
            DefaultPadChar = defaultPadChar,
            DefaultAlignment = defaultAlignment,
            MaxRecordCount = maxRecordCount,
            TrackSourceLineNumbers = trackSourceLineNumbers,
            SkipEmptyLines = skipEmptyLines,
            AllowShortRows = allowShortRows,
            CommentCharacter = commentCharacter,
            HasHeaderRow = hasHeaderRow,
            CaseSensitiveHeaders = caseSensitiveHeaders,
            SkipRows = skipRows,
            MaxInputSize = maxInputSize,
            ValidationMode = validationMode
        };
    }
}
