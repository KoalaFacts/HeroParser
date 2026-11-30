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
/// Delegate for custom type conversion in fixed-width parsing.
/// </summary>
/// <typeparam name="T">The type to convert to.</typeparam>
/// <param name="value">The raw character span containing the field value.</param>
/// <param name="culture">The culture to use for parsing.</param>
/// <param name="format">Optional format string for parsing.</param>
/// <param name="result">The converted value when successful.</param>
/// <returns><see langword="true"/> if conversion succeeded; otherwise <see langword="false"/>.</returns>
public delegate bool FixedWidthTypeConverter<T>(ReadOnlySpan<char> value, CultureInfo culture, string? format, out T? result);

/// <summary>
/// Internal delegate for custom type conversion that works with the binder.
/// </summary>
internal delegate bool InternalFixedWidthConverter(ReadOnlySpan<char> value, CultureInfo culture, string? format, out object? result);

/// <summary>
/// Fluent builder for configuring and executing fixed-width file reading operations.
/// </summary>
/// <typeparam name="T">The record type to deserialize.</typeparam>
public sealed class FixedWidthReaderBuilder<T> where T : new()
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
    /// <param name="maxCount">The maximum record count.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder<T> WithMaxRecords(int maxCount)
    {
        maxRecordCount = maxCount;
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

    /// <summary>
    /// Reads records from a fixed-width string.
    /// </summary>
    /// <param name="text">The fixed-width content to parse.</param>
    /// <returns>A <see cref="FixedWidthReadResult{T}"/> containing successfully parsed records and any validation errors.</returns>
    public FixedWidthReadResult<T> FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var options = GetOptions();

        if (readMapSource is not null)
        {
            var descriptor = BuildDescriptorFromText(text, options);
            var binder = new FixedWidthDescriptorBinder<T>(descriptor, culture, nullValues);
            return FixedWidthRecordBinder<T>.Bind(
                FixedWidthFactory.ReadFromText(text, options), binder, progress, progressIntervalRows, validationMode);
        }

        return FixedWidthRecordBinder<T>.Bind(
            FixedWidthFactory.ReadFromText(text, options),
            culture,
            onDeserializeError,
            nullValues,
            customConverters,
            progress,
            progressIntervalRows,
            validationMode);
    }

    private FixedWidthRecordDescriptor<T> BuildDescriptorFromText(string text, FixedWidthReadOptions options)
    {
        if (readMapSource is InlineFixedWidthMapWrapper<T> inlineWrapper && inlineWrapper.HasHeaderNames && options.HasHeaderRow)
        {
            var headerRow = ExtractHeaderRowText(text, options);
            return inlineWrapper.BuildReadDescriptor(headerRow, options.CaseSensitiveHeaders);
        }

        return readMapSource!.BuildReadDescriptor();
    }

    private static string? ExtractHeaderRowText(string text, FixedWidthReadOptions options)
    {
        // Advance past SkipRows records/lines, then return the header row
        var span = text.AsSpan();
        if (options.RecordLength is { } fixedLength)
        {
            long skipChars = (long)options.SkipRows * fixedLength;
            if (skipChars >= span.Length)
            {
                return null;
            }

            int start = (int)skipChars;
            int headerLength = Math.Min(fixedLength, span.Length - start);
            return span.Slice(start, headerLength).ToString();
        }

        int pos = 0;

        for (int i = 0; i < options.SkipRows; i++)
        {
            pos = AdvancePastLine(span, pos);
            if (pos >= span.Length) return null;
        }

        if (pos >= span.Length) return null;

        // Extract the header line (without the line ending)
        int end = span[pos..].IndexOfAny('\n', '\r');
        return end < 0
            ? span[pos..].ToString()
            : span.Slice(pos, end).ToString();
    }

    private static int AdvancePastLine(ReadOnlySpan<char> span, int pos)
    {
        int newline = span[pos..].IndexOfAny('\n', '\r');
        if (newline < 0) return span.Length;

        pos += newline;
        // Handle \r\n
        if (pos + 1 < span.Length && span[pos] == '\r' && span[pos + 1] == '\n')
            pos += 2;
        else
            pos += 1;

        return pos;
    }

    /// <summary>
    /// Reads records from a fixed-width file.
    /// </summary>
    /// <param name="path">The file path to read from.</param>
    /// <returns>A <see cref="FixedWidthReadResult{T}"/> containing successfully parsed records and any validation errors.</returns>
    public FixedWidthReadResult<T> FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var options = GetOptions();
        var text = FixedWidthFactory.ReadFileText(path, options, encoding);
        return FromText(text);
    }

    /// <summary>
    /// Reads records from a stream.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <returns>A <see cref="FixedWidthReadResult{T}"/> containing successfully parsed records and any validation errors.</returns>
    public FixedWidthReadResult<T> FromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var options = GetOptions();
        if (stream.CanSeek)
        {
            options.ValidateInputSize(stream.Length);
        }

        using var reader = new StreamReader(stream, encoding, leaveOpen: true);
        var text = reader.ReadToEnd();
        return FromText(text);
    }

    /// <summary>
    /// Reads records from a fixed-width file asynchronously.
    /// </summary>
    /// <param name="path">The file path to read from.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of deserialized records.</returns>
    public async IAsyncEnumerable<T> FromFileAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        cancellationToken.ThrowIfCancellationRequested();

        var options = GetOptions();
        var streamReader = FixedWidthFactory.CreateDeserializationStreamReader(path, options, encoding);
        await using var streamReaderDisposal = streamReader.ConfigureAwait(false);
        IAsyncEnumerator<T> recordEnumerator;
        try
        {
            if (readMapSource is not null)
            {
                var descriptor = await BuildDescriptorAsync(streamReader, options, cancellationToken).ConfigureAwait(false);
                var binder = new FixedWidthDescriptorBinder<T>(descriptor, culture, nullValues);
                recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
                    streamReader,
                    binder,
                    progress,
                    progressIntervalRows,
                    cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
            else
            {
                recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
                    streamReader,
                    culture,
                    onDeserializeError,
                    nullValues,
                    customConverters,
                    progress,
                    progressIntervalRows,
                    cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
        }
        catch
        {
            streamReader.SuppressCleanupFailureOnDispose();
            throw;
        }

        await using (recordEnumerator.ConfigureAwait(false))
        {
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await recordEnumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch
                {
                    streamReader.SuppressCleanupFailureOnDispose();
                    throw;
                }

                if (!hasNext)
                {
                    break;
                }

                yield return recordEnumerator.Current;
            }
        }
    }

    /// <summary>
    /// Reads records from a stream asynchronously.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of deserialized records.</returns>
    public async IAsyncEnumerable<T> FromStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();

        var options = GetOptions();
        var streamReader = FixedWidthFactory.CreateDeserializationStreamReader(stream, options, encoding, leaveOpen: true);
        await using var streamReaderDisposal = streamReader.ConfigureAwait(false);
        IAsyncEnumerator<T> recordEnumerator;
        try
        {
            if (readMapSource is not null)
            {
                var descriptor = await BuildDescriptorAsync(streamReader, options, cancellationToken).ConfigureAwait(false);
                var binder = new FixedWidthDescriptorBinder<T>(descriptor, culture, nullValues);
                recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
                    streamReader,
                    binder,
                    progress,
                    progressIntervalRows,
                    cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
            else
            {
                recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
                    streamReader,
                    culture,
                    onDeserializeError,
                    nullValues,
                    customConverters,
                    progress,
                    progressIntervalRows,
                    cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
        }
        catch
        {
            streamReader.SuppressCleanupFailureOnDispose();
            throw;
        }

        await using (recordEnumerator.ConfigureAwait(false))
        {
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await recordEnumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch
                {
                    streamReader.SuppressCleanupFailureOnDispose();
                    throw;
                }

                if (!hasNext)
                {
                    break;
                }

                yield return recordEnumerator.Current;
            }
        }
    }

    private static bool IsAsciiNewlineCompatible(Encoding encoding)
    {
        if (Utf8SpanParser.IsUtf8Encoding(encoding) || encoding == Encoding.ASCII || encoding == Encoding.Latin1)
        {
            return true;
        }

        try
        {
            Span<byte> lf = stackalloc byte[4];
            Span<byte> cr = stackalloc byte[4];
            return encoding.GetMaxByteCount(1) <= 4
                && encoding.GetBytes("\n".AsSpan(), lf) == 1 && lf[0] == (byte)'\n'
                && encoding.GetBytes("\r".AsSpan(), cr) == 1 && cr[0] == (byte)'\r';
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return false;
        }
    }

    private async ValueTask<FixedWidthRecordDescriptor<T>> BuildDescriptorAsync(
        FixedWidthAsyncStreamReader streamReader,
        FixedWidthReadOptions options,
        CancellationToken cancellationToken)
    {
        if (readMapSource is InlineFixedWidthMapWrapper<T> inlineWrapper && inlineWrapper.HasHeaderNames && options.HasHeaderRow)
        {
            var headerRow = await streamReader.ReadHeaderRowTextAsync(cancellationToken).ConfigureAwait(false);
            return inlineWrapper.BuildReadDescriptor(headerRow, options.CaseSensitiveHeaders);
        }

        return readMapSource!.BuildReadDescriptor();
    }

    private static FixedWidthRecordDescriptor<T> BuildPipeHeaderDescriptor(
        InlineFixedWidthMapWrapper<T> inlineWrapper,
        ReadOnlySequence<byte> headerSequence,
        Encoding configuredEncoding,
        bool utf8BomDetected,
        bool configuredHasUtf8Preamble,
        bool caseSensitiveHeaders)
    {
        Encoding effectiveEncoding = FixedWidthRecordBinder<T>.ResolveEffectivePipeEncoding(configuredEncoding, utf8BomDetected, configuredHasUtf8Preamble);
        if (Utf8SpanParser.IsUtf8Encoding(configuredEncoding))
        {
            return inlineWrapper.BuildReadDescriptor(headerSequence, effectiveEncoding, caseSensitiveHeaders);
        }

        string decodedHeader = DecodeHeaderRow(headerSequence, effectiveEncoding);
        return inlineWrapper.BuildReadDescriptor(decodedHeader, caseSensitiveHeaders);
    }

    private static string DecodeHeaderRow(ReadOnlySequence<byte> headerSequence, Encoding encoding)
    {
        if (headerSequence.IsEmpty)
        {
            return string.Empty;
        }

        if (headerSequence.IsSingleSegment)
        {
            return encoding.GetString(headerSequence.FirstSpan);
        }

        int byteLength = checked((int)headerSequence.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(byteLength);
        try
        {
            headerSequence.CopyTo(rented);
            return encoding.GetString(rented.AsSpan(0, byteLength));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Reads records from a <see cref="PipeReader"/> asynchronously.
    /// </summary>
    /// <param name="reader">The pipe reader to read from.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of deserialized records.</returns>
    public async IAsyncEnumerable<T> FromPipeReaderAsync(
        PipeReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);

        bool readerOwnershipTransferred = false;
        try
        {
            var options = GetOptions();
            if (!options.RecordLength.HasValue && !IsAsciiNewlineCompatible(encoding))
            {
                await using var cleanupScope = new PipeStreamCleanupScope(reader);
                Stream pipeStream = cleanupScope.Open();
                readerOwnershipTransferred = true;
                IAsyncEnumerator<T> streamEnumerator;
                try
                {
                    streamEnumerator = FromStreamAsync(pipeStream, cancellationToken).GetAsyncEnumerator(cancellationToken);
                }
                catch
                {
                    cleanupScope.PrimaryFaulted = true;
                    throw;
                }

                await using (streamEnumerator.ConfigureAwait(false))
                {
                    while (true)
                    {
                        bool hasNext;
                        try
                        {
                            hasNext = await streamEnumerator.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                            cleanupScope.PrimaryFaulted = true;
                            throw;
                        }

                        if (!hasNext)
                        {
                            break;
                        }

                        yield return streamEnumerator.Current;
                    }
                }

                yield break;
            }

            var sequenceReader = new FixedWidthPipeSequenceReader(reader, options, encoding);
            readerOwnershipTransferred = true;
            await using var sequenceReaderDisposal = sequenceReader.ConfigureAwait(false);
            IAsyncEnumerator<T> recordEnumerator;
            try
            {
                if (readMapSource is not null)
                {
                    FixedWidthRecordDescriptor<T> descriptor = readMapSource is InlineFixedWidthMapWrapper<T> inlineWrapper
                        && inlineWrapper.HasHeaderNames
                        && options.HasHeaderRow
                        && await sequenceReader.TryReadHeaderRowAsync(cancellationToken).ConfigureAwait(false)
                        ? BuildPipeHeaderDescriptor(
                            inlineWrapper,
                            sequenceReader.ConsumeCapturedHeaderRow(),
                            encoding,
                            sequenceReader.Utf8BomDetected,
                            sequenceReader.ConfiguredHasUtf8Preamble,
                            options.CaseSensitiveHeaders)
                        : readMapSource.BuildReadDescriptor();

                    var binder = new FixedWidthDescriptorBinder<T>(descriptor, culture, nullValues);
                    recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
                        sequenceReader,
                        binder,
                        options,
                        encoding,
                        progress,
                        progressIntervalRows,
                        cancellationToken).GetAsyncEnumerator(cancellationToken);
                }
                else
                {
                    recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
                        sequenceReader,
                        options,
                        encoding,
                        culture,
                        onDeserializeError,
                        nullValues,
                        customConverters,
                        progress,
                        progressIntervalRows,
                        cancellationToken).GetAsyncEnumerator(cancellationToken);
                }
            }
            catch
            {
                sequenceReader.SuppressCleanupFailureOnDispose();
                throw;
            }

            await using (recordEnumerator.ConfigureAwait(false))
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await recordEnumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        sequenceReader.SuppressCleanupFailureOnDispose();
                        throw;
                    }

                    if (!hasNext)
                    {
                        break;
                    }

                    yield return recordEnumerator.Current;
                }
            }
        }
        finally
        {
            if (!readerOwnershipTransferred)
            {
                await CompletePipeOnExitAsync(reader, suppressCleanupFailure: true).ConfigureAwait(false);
            }
        }
    }

    private sealed class PipeStreamCleanupScope(PipeReader reader) : IAsyncDisposable
    {
        private Stream? pipeStream;
        public bool OwnershipTransferred { get; private set; }
        public bool PrimaryFaulted { get; set; }

        public Stream Open()
        {
            Stream stream = reader.AsStream(leaveOpen: true);
            pipeStream = stream;
            OwnershipTransferred = true;
            return stream;
        }

        public async ValueTask DisposeAsync()
        {
            Exception? streamDisposeError = null;
            if (pipeStream is { } stream)
            {
                pipeStream = null;
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    if (!PrimaryFaulted)
                    {
                        streamDisposeError = ex;
                    }
                }
            }

            if (OwnershipTransferred)
            {
                await CompletePipeOnExitAsync(
                    reader,
                    suppressCleanupFailure: PrimaryFaulted || streamDisposeError is not null).ConfigureAwait(false);
            }

            if (streamDisposeError is not null)
            {
                ExceptionDispatchInfo.Capture(streamDisposeError).Throw();
            }
        }
    }

    private static async ValueTask CompletePipeOnExitAsync(PipeReader reader, bool suppressCleanupFailure)
    {
        if (!suppressCleanupFailure)
        {
            await reader.CompleteAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            // Preserve the primary failure when cleanup also faults.
        }
    }

    /// <summary>
    /// Iterates over records from fixed-width text using a callback, reusing a single instance for minimal allocation.
    /// </summary>
    /// <remarks>
    /// <para><b>IMPORTANT:</b> This method uses object reuse to minimize allocations. The same record instance is passed to each callback invocation.
    /// Do not store the record instance directly - copy any needed values within the callback.</para>
    /// <para>String properties will still allocate new strings for each row.</para>
    /// </remarks>
    /// <param name="text">The fixed-width content to parse.</param>
    /// <param name="callback">The callback to invoke for each record.</param>
    public void ForEachFromText(string text, Action<T> callback)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(callback);

        if (readMapSource is not null)
            throw new NotSupportedException("ForEach methods are not supported with fluent maps. Use FromText() instead.");

        var options = GetOptions();
        var reader = FixedWidthFactory.ReadFromText(text, options);
        FixedWidthRecordBinder<T>.ForEach(reader, culture, nullValues, customConverters, callback);
    }

    /// <summary>
    /// Iterates over records from a file using a callback, reusing a single instance for minimal allocation.
    /// </summary>
    /// <remarks>
    /// <para><b>IMPORTANT:</b> This method uses object reuse to minimize allocations. The same record instance is passed to each callback invocation.
    /// Do not store the record instance directly - copy any needed values within the callback.</para>
    /// <para>String properties will still allocate new strings for each row.</para>
    /// </remarks>
    /// <param name="path">The file path to read from.</param>
    /// <param name="callback">The callback to invoke for each record.</param>
    public void ForEachFromFile(string path, Action<T> callback)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(callback);

        if (readMapSource is not null)
            throw new NotSupportedException("ForEach methods are not supported with fluent maps. Use FromFile() instead.");

        var options = GetOptions();
        var text = FixedWidthFactory.ReadFileText(path, options, encoding);
        ForEachFromText(text, callback);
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

/// <summary>
/// Non-generic builder for manual row-by-row fixed-width file reading.
/// </summary>
public sealed class FixedWidthReaderBuilder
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
    private int skipRows = 0;
    private long? maxInputSize = 100 * 1024 * 1024; // 100 MB default

    // Encoding for file/stream operations
    private Encoding encoding = Encoding.UTF8;

    // Cached options - invalidated when any setting changes
    private FixedWidthReadOptions? cachedOptions;

    internal FixedWidthReaderBuilder() { }

    /// <summary>
    /// Sets the fixed record length for non-line-based parsing.
    /// </summary>
    /// <param name="length">The record length in characters.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithRecordLength(int length)
    {
        recordLength = length;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets line-based parsing mode where each line is a record (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder LineBased()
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
    public FixedWidthReaderBuilder WithDefaultPadChar(char padChar)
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
    public FixedWidthReaderBuilder WithDefaultAlignment(FieldAlignment alignment)
    {
        defaultAlignment = alignment;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the maximum number of records to parse.
    /// </summary>
    /// <param name="maxCount">The maximum record count.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithMaxRecords(int maxCount)
    {
        maxRecordCount = maxCount;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Enables source line number tracking for error reporting.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder TrackLineNumbers()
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
    public FixedWidthReaderBuilder SkipEmptyLines(bool skip = true)
    {
        skipEmptyLines = skip;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Includes empty lines as records (only applies to line-based parsing).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder IncludeEmptyLines()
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
    public FixedWidthReaderBuilder AllowShortRows(bool allow = true)
    {
        allowShortRows = allow;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets whether to allow rows that are shorter than expected.
    /// This is an alias for <see cref="AllowShortRows(bool)"/> to mirror CSV naming conventions.
    /// </summary>
    public FixedWidthReaderBuilder AllowMissingColumns(bool allow = true)
        => AllowShortRows(allow);

    /// <summary>
    /// Sets the comment character. Lines starting with this character are skipped.
    /// Only applies to line-based parsing.
    /// </summary>
    /// <param name="commentChar">The comment character (e.g., '#').</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithCommentCharacter(char commentChar)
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
    public FixedWidthReaderBuilder WithHeader()
    {
        hasHeaderRow = true;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Indicates that the data does not include a header row (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithoutHeader()
    {
        hasHeaderRow = false;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Skips the specified number of rows before parsing data.
    /// The header row (if <see cref="WithHeader"/> was called) is expected after the skipped rows.
    /// </summary>
    /// <param name="rowCount">The number of rows to skip.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder SkipRows(int rowCount)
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
    public FixedWidthReaderBuilder WithMaxInputSize(long? maxBytes)
    {
        maxInputSize = maxBytes;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the encoding for file and stream operations.
    /// </summary>
    /// <param name="encoding">The encoding to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithEncoding(Encoding encoding)
    {
        this.encoding = encoding ?? Encoding.UTF8;
        return this;
    }

    /// <summary>
    /// Creates a reader from fixed-width text for manual row-by-row reading.
    /// </summary>
    /// <param name="text">The fixed-width content to parse.</param>
    /// <returns>A configured FixedWidthCharSpanReader.</returns>
    public FixedWidthCharSpanReader FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return FixedWidthFactory.ReadFromText(text, GetOptions());
    }

    /// <summary>
    /// Reads text from a file and returns a reader for manual row-by-row reading.
    /// </summary>
    /// <param name="path">The file path to read from.</param>
    /// <returns>The file content and a configured FixedWidthCharSpanReader.</returns>
    /// <remarks>
    /// Note: This method reads the entire file into memory. For large files,
    /// consider using streaming approaches.
    /// </remarks>
    public FixedWidthCharSpanReader FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var options = GetOptions();
        var text = FixedWidthFactory.ReadFileText(path, options, encoding);
        return FromText(text);
    }

    /// <summary>
    /// Reads text from a stream and returns a reader for manual row-by-row reading.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <returns>A configured FixedWidthCharSpanReader.</returns>
    /// <remarks>
    /// Note: This method reads the entire stream into memory. For large streams,
    /// consider using streaming approaches.
    /// </remarks>
    public FixedWidthCharSpanReader FromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var options = GetOptions();
        if (stream.CanSeek)
        {
            options.ValidateInputSize(stream.Length);
        }

        using var reader = new StreamReader(stream, encoding, leaveOpen: true);
        var text = reader.ReadToEnd();
        return FromText(text);
    }

    /// <summary>
    /// Creates an async streaming reader from a file without loading the entire payload into memory.
    /// </summary>
    /// <param name="path">The file path to read from.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    /// <remarks>
    /// Unlike <see cref="FromFile"/>, this method does not load the entire file into memory.
    /// Use this for large files that need to be processed record-by-record.
    /// </remarks>
    public FixedWidthAsyncStreamReader FromFileAsync(string path, int bufferSize = 16 * 1024)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return FixedWidthFactory.CreateAsyncStreamReader(path, GetOptions(), encoding, bufferSize);
    }

    /// <summary>
    /// Creates an async streaming reader from a stream without loading the entire payload into memory.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream remains open after the reader is disposed.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    /// <remarks>
    /// Unlike <see cref="FromStream"/>, this method does not load the entire stream into memory.
    /// Use this for large streams that need to be processed record-by-record.
    /// </remarks>
    public FixedWidthAsyncStreamReader FromStreamAsync(Stream stream, bool leaveOpen = true, int bufferSize = 16 * 1024)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return FixedWidthFactory.CreateAsyncStreamReader(stream, GetOptions(), encoding, leaveOpen, bufferSize);
    }

    /// <summary>
    /// Creates an async row stream from a <see cref="PipeReader"/> without buffering the entire payload into memory.
    /// </summary>
    /// <param name="reader">The pipe reader to read from.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of fixed-width rows.</returns>
    public IAsyncEnumerable<FixedWidthPipeRow> FromPipeReaderAsync(
        PipeReader reader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return FixedWidthFactory.ReadFromPipeReaderAsync(reader, GetOptions(), cancellationToken);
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
            SkipRows = skipRows,
            MaxInputSize = maxInputSize
        };
    }
}

/// <summary>
/// Reports progress during fixed-width parsing.
/// </summary>
public readonly record struct FixedWidthProgress
{
    /// <summary>Gets the number of records processed so far.</summary>
    public int RecordsProcessed { get; init; }
}

/// <summary>
/// Delegate for handling deserialization errors in fixed-width parsing.
/// </summary>
/// <param name="context">Context about the error.</param>
/// <param name="exception">The exception that was thrown.</param>
/// <returns>The action to take (skip or throw).</returns>
public delegate FixedWidthDeserializeErrorAction FixedWidthDeserializeErrorHandler(
    FixedWidthErrorContext context,
    Exception exception);

/// <summary>
/// Action to take when a deserialization error occurs.
/// </summary>
public enum FixedWidthDeserializeErrorAction
{
    /// <summary>Skip the current record and continue.</summary>
    SkipRecord,
    /// <summary>Rethrow the exception.</summary>
    Throw
}

/// <summary>
/// Context information for deserialization errors.
/// </summary>
public readonly record struct FixedWidthErrorContext
{
    /// <summary>Gets the 1-based record number where the error occurred.</summary>
    public int RecordNumber { get; init; }

    /// <summary>Gets the 1-based source line number (if tracking is enabled).</summary>
    public int SourceLineNumber { get; init; }

    /// <summary>Gets the field name that failed to parse (if available).</summary>
    public string? FieldName { get; init; }

    /// <summary>Gets the raw value that failed to parse.</summary>
    public string? RawValue { get; init; }

    /// <summary>Gets the target property type.</summary>
    public Type? TargetType { get; init; }
}

