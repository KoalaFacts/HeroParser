using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Records;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser;

public static partial class FixedWidth
{
    /// <summary>
    /// Creates a reader that iterates over fixed-width records stored in a managed <see cref="string"/>.
    /// </summary>
    /// <param name="data">Complete fixed-width payload encoded as UTF-16.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> that enumerates the parsed records.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="data"/> is <see langword="null"/>.</exception>
    /// <exception cref="FixedWidthException">Thrown when the payload violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromText(string data, FixedWidthReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        return ReadFromCharSpan(data.AsSpan(), options);
    }

    /// <summary>
    /// Creates a reader over a UTF-16 span (e.g., a substring or memory-mapped buffer).
    /// </summary>
    /// <param name="data">Span containing the fixed-width content.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A streaming reader that exposes each record as a <see cref="FixedWidthCharSpanRow"/>.</returns>
    /// <exception cref="FixedWidthException">Thrown when the input violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromCharSpan(ReadOnlySpan<char> data, FixedWidthReadOptions? options = null)
    {
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        return new FixedWidthCharSpanReader(data, options);
    }

    /// <summary>
    /// Creates a reader over a UTF-8 byte span.
    /// </summary>
    /// <param name="data">Span containing the fixed-width content encoded as UTF-8.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A streaming reader that exposes each record as a <see cref="FixedWidthCharSpanRow"/>.</returns>
    /// <remarks>
    /// This method decodes the UTF-8 bytes to UTF-16 before parsing.
    /// For large files, consider using <see cref="ReadFromStream"/> or <see cref="ReadFromFile"/> instead.
    /// </remarks>
    /// <exception cref="FixedWidthException">Thrown when the input violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromByteSpan(ReadOnlySpan<byte> data, FixedWidthReadOptions? options = null)
    {
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        // Encoding.UTF8.GetString preserves the BOM as U+FEFF; the direct UTF-8 and
        // stream readers consume it before parsing header or fixed-length offsets.
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            data = data[3..];

        // Decode UTF-8 to UTF-16
        var text = Encoding.UTF8.GetString(data);
        return new FixedWidthCharSpanReader(text.AsSpan(), options);
    }

    /// <summary>
    /// Creates a reader over a UTF-8 byte span for direct byte-level parsing without UTF-16 conversion.
    /// </summary>
    /// <param name="data">Span containing the fixed-width content encoded as UTF-8.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A streaming reader that exposes each record as a <see cref="FixedWidthByteSpanRow"/>.</returns>
    /// <remarks>
    /// This method works directly on UTF-8 bytes without decoding to UTF-16, which can be more efficient
    /// for scenarios where you're primarily parsing numeric or ASCII data. Use this when you need to avoid
    /// the overhead of UTF-8 to UTF-16 conversion.
    /// </remarks>
    /// <exception cref="FixedWidthException">Thrown when the input violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthByteSpanReader ReadFromUtf8ByteSpan(ReadOnlySpan<byte> data, FixedWidthReadOptions? options = null)
    {
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        return new FixedWidthByteSpanReader(data, options);
    }

    /// <summary>
    /// Creates a reader from a fixed-width file on disk using UTF-8 encoding by default.
    /// </summary>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> that reads the file contents.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="IOException">Propagates file system errors encountered while reading.</exception>
    public static FixedWidthCharSpanReader ReadFromFile(string path, FixedWidthReadOptions? options = null, Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        var text = ReadFileText(path, options, encoding);
        return ReadFromText(text, options);
    }

    /// <summary>
    /// Creates a reader from a <see cref="Stream"/>.
    /// </summary>
    /// <param name="stream">Readable stream containing fixed-width data.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the provided <paramref name="stream"/> remains open after reading.</param>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> that reads the stream contents.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is <see langword="null"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromStream(Stream stream, FixedWidthReadOptions? options = null, Encoding? encoding = null, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        // Check stream size before reading (if seekable)
        if (stream.CanSeek)
        {
            options.ValidateInputSize(stream.Length - stream.Position);
        }

        using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen);
        var text = reader.ReadToEnd();
        return ReadFromText(text, options);
    }

    /// <summary>
    /// Asynchronously reads fixed-width data from a file on disk.
    /// </summary>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="cancellationToken">Token to cancel I/O.</param>
    /// <returns>A <see cref="FixedWidthTextSource"/> that can produce a <see cref="FixedWidthCharSpanReader"/>.</returns>
    public static async Task<FixedWidthTextSource> ReadFromFileAsync(
        string path,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        var text = await ReadFileTextAsync(path, options, encoding, cancellationToken).ConfigureAwait(false);
        return new FixedWidthTextSource(text, options);
    }

    /// <summary>
    /// Asynchronously reads fixed-width data from a stream.
    /// </summary>
    /// <param name="stream">Readable stream containing fixed-width data.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the provided <paramref name="stream"/> remains open after reading.</param>
    /// <param name="cancellationToken">Token to cancel I/O.</param>
    /// <returns>A <see cref="FixedWidthTextSource"/> that can produce a <see cref="FixedWidthCharSpanReader"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is <see langword="null"/>.</exception>
    public static async Task<FixedWidthTextSource> ReadFromStreamAsync(
        Stream stream,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        // Check stream size before reading (if seekable)
        if (stream.CanSeek)
        {
            options.ValidateInputSize(stream.Length - stream.Position);
        }

        using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        return new FixedWidthTextSource(text, options);
    }

    /// <summary>
    /// Creates an async streaming reader from a fixed-width file without loading the entire payload into memory.
    /// </summary>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">Parser configuration; defaults to <see cref="FixedWidthReadOptions.Default"/>.</param>
    /// <param name="encoding">Text encoding; defaults to UTF-8 with BOM detection.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    public static FixedWidthAsyncStreamReader CreateAsyncStreamReader(
        string path,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        int bufferSize = 16 * 1024)
        => CreateAsyncStreamReaderCore(
            path,
            options,
            encoding,
            bufferSize,
            FixedWidthAsyncStreamReader.ABSOLUTE_MAX_BUFFER_SIZE);

    internal static FixedWidthAsyncStreamReader CreateDeserializationStreamReader(
        string path,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        int bufferSize = 16 * 1024)
        => CreateAsyncStreamReaderCore(
            path,
            options,
            encoding,
            bufferSize,
            Array.MaxLength);

    private static FixedWidthAsyncStreamReader CreateAsyncStreamReaderCore(
        string path,
        FixedWidthReadOptions? options,
        Encoding? encoding,
        int bufferSize,
        int maxBufferSize)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        var file = new CompressedFile(path);
        if (!file.IsCompressed)
            options.ValidateInputSize(new FileInfo(path).Length);

        var stream = file.OpenAsyncSequentialRead();

        try
        {
            return new FixedWidthAsyncStreamReader(
                stream,
                options,
                encoding,
                leaveOpen: false,
                initialBufferSize: bufferSize,
                maxBufferSize: maxBufferSize);
        }
        catch
        {
            // Only a successfully created reader owns the file; a failed construction must close it here.
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates an async streaming reader from a <see cref="Stream"/> without loading the entire payload into memory.
    /// </summary>
    /// <param name="stream">Readable stream containing fixed-width data.</param>
    /// <param name="options">Parser configuration; defaults to <see cref="FixedWidthReadOptions.Default"/>.</param>
    /// <param name="encoding">Text encoding; defaults to UTF-8 with BOM detection.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the provided <paramref name="stream"/> remains open after parsing.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    public static FixedWidthAsyncStreamReader CreateAsyncStreamReader(
        Stream stream,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        int bufferSize = 16 * 1024)
        => CreateAsyncStreamReaderCore(
            stream,
            options,
            encoding,
            leaveOpen,
            bufferSize,
            FixedWidthAsyncStreamReader.ABSOLUTE_MAX_BUFFER_SIZE);

    internal static FixedWidthAsyncStreamReader CreateDeserializationStreamReader(
        Stream stream,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        int bufferSize = 16 * 1024)
        => CreateAsyncStreamReaderCore(
            stream,
            options,
            encoding,
            leaveOpen,
            bufferSize,
            Array.MaxLength);

    private static FixedWidthAsyncStreamReader CreateAsyncStreamReaderCore(
        Stream stream,
        FixedWidthReadOptions? options,
        Encoding? encoding,
        bool leaveOpen,
        int bufferSize,
        int maxBufferSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        if (stream.CanSeek)
        {
            options.ValidateInputSize(stream.Length - stream.Position);
        }

        return new FixedWidthAsyncStreamReader(
            stream,
            options,
            encoding,
            leaveOpen,
            initialBufferSize: bufferSize,
            maxBufferSize: maxBufferSize);
    }

    /// <summary>
    /// Deserializes fixed-width data into strongly typed records.
    /// </summary>
    /// <typeparam name="T">The record type to deserialize.</typeparam>
    /// <param name="data">The fixed-width content to parse.</param>
    /// <param name="options">Optional parser configuration.</param>
    /// <param name="culture">Culture for parsing values; defaults to <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <param name="onError">Optional error handler for deserialization errors.</param>
    /// <returns>A <see cref="FixedWidthReadResult{T}"/> containing successfully parsed records and any validation errors.</returns>
    public static FixedWidthReadResult<T> DeserializeRecords<T>(
        string data,
        FixedWidthReadOptions? options = null,
        CultureInfo? culture = null,
        FixedWidthDeserializeErrorHandler? onError = null)
        where T : new()
    {
        ArgumentNullException.ThrowIfNull(data);
        options ??= FixedWidthReadOptions.Default;
        culture ??= CultureInfo.InvariantCulture;

        // Validate input size for DoS protection (string length * 2 bytes per char)
        options.ValidateInputSize(data.Length * sizeof(char));

        var reader = ReadFromText(data, options);
        return FixedWidthRecordBinder<T>.Bind(reader, culture, onError, validationMode: options.ValidationMode);
    }

    /// <summary>
    /// Deserializes fixed-width data from a file into strongly typed records.
    /// </summary>
    /// <typeparam name="T">The record type to deserialize.</typeparam>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">Optional parser configuration.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="culture">Culture for parsing values; defaults to <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <param name="onError">Optional error handler for deserialization errors.</param>
    /// <returns>A <see cref="FixedWidthReadResult{T}"/> containing successfully parsed records and any validation errors.</returns>
    public static FixedWidthReadResult<T> DeserializeRecords<T>(
        string path,
        FixedWidthReadOptions? options,
        Encoding? encoding,
        CultureInfo? culture = null,
        FixedWidthDeserializeErrorHandler? onError = null)
        where T : new()
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        culture ??= CultureInfo.InvariantCulture;

        var text = ReadFileText(path, options, encoding);
        return DeserializeRecords<T>(text, options, culture, onError);
    }

    /// <summary>
    /// Asynchronously deserializes fixed-width data from a file into strongly typed records.
    /// </summary>
    /// <typeparam name="T">The record type to deserialize.</typeparam>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">Optional parser configuration.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="culture">Culture for parsing values; defaults to <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <param name="onError">Optional error handler for deserialization errors.</param>
    /// <param name="cancellationToken">Token to cancel I/O.</param>
    /// <returns>An async enumerable of deserialized records.</returns>
    public static async IAsyncEnumerable<T> DeserializeRecordsAsync<T>(
        string path,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        CultureInfo? culture = null,
        FixedWidthDeserializeErrorHandler? onError = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : new()
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        culture ??= CultureInfo.InvariantCulture;

        var streamReader = CreateDeserializationStreamReader(path, options, encoding);
        await using var streamReaderDisposal = streamReader.ConfigureAwait(false);
        var recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
            streamReader,
            culture,
            onError,
            cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using var recordEnumeratorDisposal = recordEnumerator.ConfigureAwait(false);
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

    /// <summary>
    /// Asynchronously deserializes fixed-width data from a stream into strongly typed records.
    /// </summary>
    /// <typeparam name="T">The record type to deserialize.</typeparam>
    /// <param name="stream">Readable stream containing fixed-width data.</param>
    /// <param name="options">Optional parser configuration.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="culture">Culture for parsing values; defaults to <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <param name="onError">Optional error handler for deserialization errors.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the provided <paramref name="stream"/> remains open after reading.</param>
    /// <param name="cancellationToken">Token to cancel I/O.</param>
    /// <returns>An async enumerable of deserialized records.</returns>
    public static async IAsyncEnumerable<T> DeserializeRecordsAsync<T>(
        Stream stream,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        CultureInfo? culture = null,
        FixedWidthDeserializeErrorHandler? onError = null,
        bool leaveOpen = true,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : new()
    {
        ArgumentNullException.ThrowIfNull(stream);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        culture ??= CultureInfo.InvariantCulture;

        var streamReader = CreateDeserializationStreamReader(stream, options, encoding, leaveOpen);
        await using var streamReaderDisposal = streamReader.ConfigureAwait(false);
        var recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
            streamReader,
            culture,
            onError,
            cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using var recordEnumeratorDisposal = recordEnumerator.ConfigureAwait(false);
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

    /// <summary>
    /// Asynchronously deserializes fixed-width data from a <see cref="PipeReader"/> into strongly typed records.
    /// </summary>
    /// <typeparam name="T">The record type to deserialize.</typeparam>
    /// <param name="reader">The pipe reader containing fixed-width data.</param>
    /// <param name="options">Optional parser configuration.</param>
    /// <param name="encoding">Optional text encoding for decoding each record; defaults to UTF-8.</param>
    /// <param name="culture">Culture for parsing values; defaults to <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <param name="onError">Optional error handler for deserialization errors.</param>
    /// <param name="cancellationToken">Token to cancel I/O.</param>
    /// <returns>An async enumerable of deserialized records.</returns>
    /// <remarks>
    /// This method streams records directly from <see cref="System.IO.Pipelines"/> sources without buffering
    /// the entire payload in memory. Line-delimited inputs decode record boundaries using <paramref name="encoding"/>,
    /// while fixed-length inputs frame records by byte count after optional preamble stripping.
    /// </remarks>
    public static async IAsyncEnumerable<T> DeserializeRecordsAsync<T>(
        PipeReader reader,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        CultureInfo? culture = null,
        FixedWidthDeserializeErrorHandler? onError = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : new()
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= FixedWidthReadOptions.Default;
        encoding ??= Encoding.UTF8;
        culture ??= CultureInfo.InvariantCulture;

        bool readerOwnershipTransferred = false;
        try
        {
            if (!options.RecordLength.HasValue && !IsAsciiNewlineCompatible(encoding))
            {
                var cleanupScope = new PipeStreamCleanupScope(reader);
                await using var cleanupScopeDisposal = cleanupScope.ConfigureAwait(false);
                await PipeAbandonedReadRegistry.WaitOrThrowBeforeReadAsync(reader, cancellationToken).ConfigureAwait(false);
                Stream pipeStream = cleanupScope.Open();
                readerOwnershipTransferred = true;
                IAsyncEnumerator<T> streamEnumerator;
                try
                {
                    streamEnumerator = DeserializeRecordsAsync<T>(
                        pipeStream,
                        options,
                        encoding,
                        culture,
                        onError,
                        leaveOpen: false,
                        cancellationToken).GetAsyncEnumerator(cancellationToken);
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
            var recordEnumerator = FixedWidthRecordBinder<T>.BindAsync(
                sequenceReader,
                options,
                encoding,
                culture,
                onError,
                cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using var recordEnumeratorDisposal = recordEnumerator.ConfigureAwait(false);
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
        finally
        {
            if (!readerOwnershipTransferred)
            {
                await CompletePipeOnExitAsync(reader, suppressCleanupFailure: true).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsAsciiNewlineCompatible(Encoding encoding)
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

    private static ValueTask CompletePipeOnExitAsync(System.IO.Pipelines.PipeReader reader, bool suppressCleanupFailure)
        => PipeAbandonedReadRegistry.CompletePipeSafelyAsync(reader, suppressCleanupFailure);

    internal static string ReadFileText(string path, FixedWidthReadOptions options, Encoding encoding)
    {
        var file = new CompressedFile(path);
        if (!file.IsCompressed)
        {
            options.ValidateInputSize(new FileInfo(path).Length);
            return File.ReadAllText(path, encoding);
        }

        using var stream = file.OpenRead(bufferSize: 4096, FileOptions.SequentialScan);
        using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen: true);
        return reader.ReadToEnd();
    }

    internal static async Task<string> ReadFileTextAsync(
        string path,
        FixedWidthReadOptions options,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        var file = new CompressedFile(path);
        if (!file.IsCompressed)
        {
            options.ValidateInputSize(new FileInfo(path).Length);
            return await File.ReadAllTextAsync(path, encoding, cancellationToken).ConfigureAwait(false);
        }

        var stream = file.OpenRead(bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static StreamReader CreateBufferedTextReader(
        Stream stream,
        FixedWidthReadOptions options,
        Encoding encoding,
        bool leaveOpen)
    {
        // Enforce MaxInputSize while buffering from non-seekable streams.
        var countingStream = new CountingReadStream(stream, options, leaveOpen);
        return new StreamReader(countingStream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: false);
    }
}

/// <summary>
/// Represents a buffered fixed-width text source for creating readers.
/// </summary>
public sealed class FixedWidthTextSource
{
    /// <summary>
    /// Gets the raw text content.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Gets the parser options.
    /// </summary>
    public FixedWidthReadOptions Options { get; }

    internal FixedWidthTextSource(string text, FixedWidthReadOptions options)
    {
        Text = text;
        Options = options;
    }

    /// <summary>
    /// Creates a reader from the buffered text.
    /// </summary>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> for parsing the text.</returns>
    public FixedWidthCharSpanReader CreateReader()
        => FixedWidth.ReadFromCharSpan(Text.AsSpan(), Options);
}

