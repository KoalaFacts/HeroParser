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

public sealed partial class FixedWidthReaderBuilder<T>
{
    /// <summary>
    /// Reads records from a fixed-width string.
    /// </summary>
    /// <param name="text">The fixed-width content to parse.</param>
    /// <returns>A <see cref="FixedWidthReadResult{T}"/> containing successfully parsed records and any validation errors.</returns>
    public FixedWidthReadResult<T> FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        return FromText(text.AsSpan());
    }

    private FixedWidthReadResult<T> FromText(ReadOnlySpan<char> text)
    {
        var options = GetOptions();

        if (readMapSource is not null)
        {
            var descriptor = BuildDescriptorFromText(text, options);
            var binder = new FixedWidthDescriptorBinder<T>(descriptor, culture, nullValues);
            return FixedWidthRecordBinder<T>.Bind(
                FixedWidthFactory.ReadFromCharSpan(text, options), binder, progress, progressIntervalRows, validationMode);
        }

        return Bind(FixedWidthFactory.ReadFromCharSpan(text, options));
    }

    // Reads and binds block by block, for records that are not described by a map: a map may need the header row first.
    private FixedWidthReadResult<T> FromBlocks(Stream stream, FixedWidthReadOptions options)
    {
        options.Validate();
        using var text = PooledText.FromStreamInBlocks(stream, encoding);
        return Bind(new FixedWidthCharSpanReader(text, options));
    }

    private FixedWidthReadResult<T> Bind(FixedWidthCharSpanReader reader)
        => FixedWidthRecordBinder<T>.Bind(
            reader,
            culture,
            onDeserializeError,
            nullValues,
            customConverters,
            progress,
            progressIntervalRows,
            validationMode);

    private FixedWidthRecordDescriptor<T> BuildDescriptorFromText(ReadOnlySpan<char> text, FixedWidthReadOptions options)
    {
        if (readMapSource is InlineFixedWidthMapWrapper<T> inlineWrapper && inlineWrapper.HasHeaderNames && options.HasHeaderRow)
        {
            var headerRow = ExtractHeaderRowText(text, options);
            return inlineWrapper.BuildReadDescriptor(headerRow, options.CaseSensitiveHeaders);
        }

        return readMapSource!.BuildReadDescriptor();
    }

    private static string? ExtractHeaderRowText(ReadOnlySpan<char> span, FixedWidthReadOptions options)
    {
        // Advance past SkipRows records/lines, then return the header row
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
        using var file = readMapSource is null ? FixedWidthFactory.OpenFileForBlocks(path, options) : null;
        if (file is not null)
            return FromBlocks(file, options);

        using var text = FixedWidthFactory.ReadFilePooledText(path, options, encoding);
        return FromText(text.Span);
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

        if (readMapSource is null)
            return FromBlocks(stream, options);

        using var text = PooledText.FromStream(stream, encoding);
        return FromText(text.Span);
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
            if (!options.RecordLength.HasValue && !FixedWidth.IsAsciiNewlineCompatible(encoding))
            {
                var cleanupScope = new PipeStreamCleanupScope(reader);
                await using var cleanupScopeDisposal = cleanupScope.ConfigureAwait(false);
                await PipeAbandonedReadRegistry.WaitOrThrowBeforeReadAsync(reader, cancellationToken).ConfigureAwait(false);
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

    private static ValueTask CompletePipeOnExitAsync(PipeReader reader, bool suppressCleanupFailure)
        => PipeAbandonedReadRegistry.CompletePipeSafelyAsync(reader, suppressCleanupFailure);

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

        ForEachFromText(text.AsSpan(), callback);
    }

    private void ForEachFromText(ReadOnlySpan<char> text, Action<T> callback)
        => ForEach(FixedWidthFactory.ReadFromCharSpan(text, GetOptions()), callback);

    private void ForEach(FixedWidthCharSpanReader reader, Action<T> callback)
        => FixedWidthRecordBinder<T>.ForEach(reader, culture, nullValues, customConverters, callback);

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
        using var file = FixedWidthFactory.OpenFileForBlocks(path, options);
        if (file is not null)
        {
            options.Validate();
            using var blocks = PooledText.FromStreamInBlocks(file, encoding);
            ForEach(new FixedWidthCharSpanReader(blocks, options), callback);
            return;
        }

        using var text = FixedWidthFactory.ReadFilePooledText(path, options, encoding);
        ForEachFromText(text.Span, callback);
    }
}
