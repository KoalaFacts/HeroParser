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

        return DeserializeRecords<T>(data.AsSpan(), options ?? FixedWidthReadOptions.Default, culture ?? CultureInfo.InvariantCulture, onError);
    }

    private static FixedWidthReadResult<T> DeserializeRecords<T>(
        ReadOnlySpan<char> data,
        FixedWidthReadOptions options,
        CultureInfo culture,
        FixedWidthDeserializeErrorHandler? onError)
        where T : new()
    {
        // Validate input size for DoS protection (string length * 2 bytes per char)
        options.ValidateInputSize((long)data.Length * sizeof(char));

        var reader = ReadFromCharSpan(data, options);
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

        using var text = ReadFilePooledText(path, options, encoding);
        return DeserializeRecords<T>(text.Span, options, culture, onError);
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
                        leaveOpen: true,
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

}
