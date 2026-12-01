using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths;
using System.Globalization;

namespace HeroParser.FixedWidths.Streaming;

/// <summary>
/// Async fixed-width reader that streams from a file or stream without loading the entire payload into memory.
/// </summary>
public sealed partial class FixedWidthAsyncStreamReader : IAsyncDisposable
{
    // Absolute maximum buffer size (128 MB) to prevent unbounded memory growth
    internal const int ABSOLUTE_MAX_BUFFER_SIZE = 128 * 1024 * 1024;

    private const int LEASE_DISPOSED_BIT = 0x4000_0000;
    private const int LEASE_AWAITING_GET_RESULT_BIT = 0x2000_0000;
    private const int LEASE_ACTIVE_MASK = 0x1FFF_FFFF;

    private readonly ArrayPool<char> charPool;
    private readonly ArrayPool<byte> bytePool;
    private readonly CountingReadStream countingStream;
    private readonly FixedWidthReadOptions options;
    private readonly bool trackLineNumbers;
    private readonly int readChunkSize;
    private readonly int maxBufferSize;

    internal int GetMaxBufferSize() => maxBufferSize;
    internal bool HasRetainedStagedBuffer => stagedChars is not null;
    private readonly byte[] configuredPreamble;
    private Encoding activeEncoding;
    private Decoder decoder;
    private char[] buffer;
    private char[]? stagedChars;
    private int stagedOffset;
    private int stagedLength;
    private byte[] byteBuffer;
    private int leaseState;
    private int byteOffset;
    private int byteLength;
    private bool configuredPreambleSettled;
    private bool detectEncoding;
    private bool streamEof;
    private bool decoderFlushed;
    private int preambleMatched;
    private int offset;
    private int length;
    private int recordCount;
    // Keep track of fully skipped preamble records across canceled reads.
    private long initialRowsSkipped;
    private int sourceLineNumber;
    private bool previousRecordEndedWithCr;
    private bool endOfStream;
    private bool pendingCapCrConsumed;
    private bool hasCurrent;
    private int currentRowStart;
    private int currentRowLength;
    private int currentLineNumber;
    private int currentSourceLineNumber;
    private int lineScanned;
    private bool hasDeferredResult;
    private bool deferredResult;
    private bool suppressCleanupFailure;
    private SteadyStateRefillSource? steadyRefillSource;
    private RawByteReadSource? rawReadSource;

    internal void SuppressCleanupFailureOnDispose() => suppressCleanupFailure = true;

    private bool IsSteadyState =>
        configuredPreambleSettled
        && !detectEncoding
        && initialRowsSkipped >= (options.HasHeaderRow ? (long)options.SkipRows + 1 : options.SkipRows);

    /// <summary>The current row; valid until the next <see cref="MoveNextAsync"/> call.</summary>
    public FixedWidthCharSpanRow Current
    {
        get
        {
            ThrowIfDisposed();
            if (!hasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            return new FixedWidthCharSpanRow(
                buffer.AsSpan(currentRowStart, currentRowLength),
                currentLineNumber,
                currentSourceLineNumber,
                options);
        }
    }

    /// <summary>Gets the number of raw bytes consumed from the underlying stream.</summary>
    public long BytesRead => countingStream.BytesRead;

    internal FixedWidthAsyncStreamReader(
        Stream stream,
        FixedWidthReadOptions options,
        Encoding encoding,
        bool leaveOpen,
        int initialBufferSize,
        int maxBufferSize = ABSOLUTE_MAX_BUFFER_SIZE)
    {
        if (!stream.CanRead)
        {
            throw new ArgumentException("Stream was not readable.", nameof(stream));
        }

        this.options = options;
        trackLineNumbers = options.TrackSourceLineNumbers;
        this.maxBufferSize = maxBufferSize;
        int logicalReadSize = initialBufferSize > 0 ? Math.Max(initialBufferSize, 128) : 1024;
        readChunkSize = Math.Min(logicalReadSize, maxBufferSize);
        // Resolve the decoder and snapshot any configured preamble once before renting pooled arrays
        // so constructor failures never leak pooled buffers and fragmented reads avoid per-chunk allocations.
        activeEncoding = encoding;
        decoder = encoding.GetDecoder();
        try
        {
            var preambleSpan = encoding.Preamble;
            configuredPreamble = preambleSpan.IsEmpty ? [] : preambleSpan.ToArray();
        }
        catch (NotSupportedException)
        {
            configuredPreamble = [];
        }
        // Use shared pools for better memory efficiency - arrays are always cleared on return.
        charPool = ArrayPool<char>.Shared;
        bytePool = ArrayPool<byte>.Shared;
        countingStream = new CountingReadStream(stream, options, leaveOpen);
        long minCharCapacity = Math.Max(
            Math.Max(initialBufferSize, 4096),
            activeEncoding.GetMaxCharCount(readChunkSize));
        buffer = RentBuffer((int)Math.Min(minCharCapacity, maxBufferSize));
        try
        {
            byteBuffer = bytePool.Rent(readChunkSize);
        }
        catch
        {
            ReturnBuffer(buffer);
            buffer = null!;
            throw;
        }
        byteOffset = 0;
        byteLength = 0;
        configuredPreambleSettled = configuredPreamble.Length == 0;
        detectEncoding = true;
        streamEof = false;
        decoderFlushed = false;
        preambleMatched = 0;
        offset = 0;
        length = 0;
        recordCount = 0;
        initialRowsSkipped = 0;
        sourceLineNumber = 1;
        previousRecordEndedWithCr = false;
        endOfStream = false;
        leaseState = 0;
        hasCurrent = false;
        currentRowStart = 0;
        currentRowLength = 0;
        currentLineNumber = 0;
        currentSourceLineNumber = 1;
    }

    /// <summary>
    /// Advances to the next record, reading from the underlying stream asynchronously as needed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when another record was parsed; otherwise, <see langword="false"/>.</returns>
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            EnterActiveOperation();
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }

        bool handedOff = false;
        try
        {
            hasCurrent = false;
            if (cancellationToken.IsCancellationRequested)
            {
                return FromCanceledException(new OperationCanceledException(cancellationToken));
            }

            if (options.MaxInputSize is not null)
            {
                options.ValidateInputSize(countingStream.BytesRead);
            }

            if (hasDeferredResult)
            {
                hasDeferredResult = false;
                hasCurrent = deferredResult;
                return ValueTask.FromResult(deferredResult);
            }

            if (!IsSteadyState)
            {
                handedOff = true;
                return MoveNextInitialAsync(cancellationToken);
            }

            if (TryMoveNextSteadyState(cancellationToken, allowStreamRead: false, out bool hasRow, out _, out bool useCapFallback))
            {
                return ValueTask.FromResult(hasRow);
            }

            handedOff = true;
            return MoveNextSteadySlow(cancellationToken, useCapFallback);
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            if (!handedOff)
            {
                ExitActiveOperation();
            }
        }
    }

    private ValueTask<bool> MoveNextSteadySlow(CancellationToken cancellationToken, bool startWithCapFallback)
    {
        var scope = new MoveNextSteadySlowScope(this, cancellationToken, startWithCapFallback);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSteadySlowCore(CancellationToken cancellationToken, bool startWithCapFallback)
    {
        bool handedOff = false;
        try
        {
            if (startWithCapFallback)
            {
                lineScanned = 0;
                handedOff = true;
                return MoveNextCapFallbackAsync(cancellationToken);
            }

            while (true)
            {
                if (TryMoveNextSteadyState(cancellationToken, allowStreamRead: true, out bool hasRow, out ValueTask<int> pendingRead, out bool useCapFallback))
                {
                    return ValueTask.FromResult(hasRow);
                }

                if (useCapFallback)
                {
                    lineScanned = 0;
                    handedOff = true;
                    return MoveNextCapFallbackAsync(cancellationToken);
                }

                if (pendingRead.IsCompleted)
                {
                    CompleteSteadyByteRead(pendingRead.GetAwaiter().GetResult(), cancellationToken);
                    continue;
                }

                SteadyStateRefillSource source;
                if (Volatile.Read(ref steadyRefillSource) is { CanReuse: true } reusable)
                {
                    source = reusable;
                }
                else
                {
                    source = new SteadyStateRefillSource(this);
                    Volatile.Write(ref steadyRefillSource, source);
                }
                handedOff = true;
                return source.Start(pendingRead, cancellationToken);
            }
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            if (!handedOff)
            {
                ExitActiveOperation();
            }
        }
    }

    private struct MoveNextSteadySlowScope(
        FixedWidthAsyncStreamReader owner,
        CancellationToken cancellationToken,
        bool startWithCapFallback) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSteadySlowCore(cancellationToken, startWithCapFallback);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
    {
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.SetException(oce);
        return builder.Task;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> MoveNextInitialAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Use a widened sum and resume any partial skip after cancellation.
            if (recordCount == 0)
            {
                if (initialRowsSkipped < options.SkipRows)
                {
                    await SkipInitialRowsAsync(options.SkipRows, cancellationToken).ConfigureAwait(false);
                }

                if (options.HasHeaderRow && initialRowsSkipped == options.SkipRows)
                {
                    await SkipHeaderRowAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (options.RecordLength is { } fixedLength)
            {
                return await MoveNextFixedLengthAsync(fixedLength, cancellationToken).ConfigureAwait(false);
            }

            return await MoveNextLineBasedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitActiveOperation();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> MoveNextCapFallbackAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await MoveNextLineBasedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitActiveOperation();
        }
    }

    private bool TryMoveNextSteadyState(
        CancellationToken cancellationToken,
        bool allowStreamRead,
        out bool hasRow,
        out ValueTask<int> pendingRead,
        out bool useCapFallback)
    {
        if (options.RecordLength is { } fixedLength)
        {
            return TryMoveNextFixedLengthSteady(fixedLength, cancellationToken, allowStreamRead, out hasRow, out pendingRead, out useCapFallback);
        }

        return TryMoveNextLineBasedSteady(cancellationToken, allowStreamRead, out hasRow, out pendingRead, out useCapFallback);
    }

    private bool TryMoveNextFixedLengthSteady(
        int recordLength,
        CancellationToken cancellationToken,
        bool allowStreamRead,
        out bool hasRow,
        out ValueTask<int> pendingRead,
        out bool useCapFallback)
    {
        useCapFallback = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var available = length - offset;

            if (available >= recordLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (recordCount >= options.MaxRecordCount)
                {
                    throw new FixedWidthException(
                        FixedWidthErrorCode.TooManyRecords,
                        $"Maximum record count of {options.MaxRecordCount} exceeded.");
                }

                recordCount++;

                int rowStartLine = trackLineNumbers ? sourceLineNumber : 0;
                currentRowStart = offset;
                currentRowLength = recordLength;
                currentLineNumber = recordCount;
                currentSourceLineNumber = rowStartLine;

                if (trackLineNumbers)
                {
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(buffer.AsSpan(offset, recordLength), ref previousRecordEndedWithCr);
                }

                offset += recordLength;
                ThrowIfDisposed();
                hasCurrent = true;
                hasRow = true;
                pendingRead = default;
                return true;
            }

            if (endOfStream)
            {
                if (available > 0)
                {
                    if (recordCount >= options.MaxRecordCount)
                    {
                        throw new FixedWidthException(
                            FixedWidthErrorCode.TooManyRecords,
                            $"Maximum record count of {options.MaxRecordCount} exceeded.");
                    }

                    throw new FixedWidthException(
                        FixedWidthErrorCode.InvalidRecordLength,
                        $"Expected record length of {recordLength}, but only {available} characters remaining.",
                        recordCount + 1);
                }

                hasRow = false;
                pendingRead = default;
                return true;
            }

            if (!TryFillBufferSteadySyncOrStartRead(allowStreamRead, cancellationToken, out pendingRead))
            {
                hasRow = false;
                return false;
            }
        }
    }

    private bool TryMoveNextLineBasedSteady(
        CancellationToken cancellationToken,
        bool allowStreamRead,
        out bool hasRow,
        out ValueTask<int> pendingRead,
        out bool useCapFallback)
    {
        useCapFallback = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int available = length - offset;
            if (available == 0 && endOfStream)
            {
                lineScanned = 0;
                hasRow = false;
                pendingRead = default;
                return true;
            }

            int lineEnd = -1;
            if (lineScanned < available)
            {
                int relativeEnd = new FixedWidthLineScanner().FindLineEnd(buffer.AsSpan(offset + lineScanned, available - lineScanned));
                if (relativeEnd >= 0)
                {
                    lineEnd = lineScanned + relativeEnd;
                }
            }

            int stagedTerminatorChars = 0;
            if (lineEnd == -1)
            {
                if (!endOfStream)
                {
                    if (available >= maxBufferSize)
                    {
                        useCapFallback = true;
                        hasRow = false;
                        pendingRead = default;
                        return false;
                    }

                    lineScanned = available;
                    if (!TryFillBufferSteadySyncOrStartRead(allowStreamRead, cancellationToken, out pendingRead))
                    {
                        hasRow = false;
                        return false;
                    }

                    continue;
                }
            }
            else if (!endOfStream && lineEnd == available - 1 && buffer[offset + lineEnd] == '\r')
            {
                if (TryPeekTrailingCrFromStaged(out int stagedCharsToConsume))
                {
                    stagedTerminatorChars = stagedCharsToConsume;
                }
                else if (available >= maxBufferSize)
                {
                    useCapFallback = true;
                    hasRow = false;
                    pendingRead = default;
                    return false;
                }
                else
                {
                    lineScanned = lineEnd;
                    if (!TryFillBufferSteadySyncOrStartRead(allowStreamRead, cancellationToken, out pendingRead))
                    {
                        hasRow = false;
                        return false;
                    }

                    continue;
                }
            }

            var span = buffer.AsSpan(offset, available);
            ReadOnlySpan<char> line;
            int consumed;

            if (lineEnd == -1)
            {
                line = span;
                consumed = span.Length;
            }
            else
            {
                line = span[..lineEnd];
                consumed = lineEnd + 1;
                if (lineEnd < span.Length - 1 && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n')
                {
                    consumed++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            CommitStagedTerminator(stagedTerminatorChars);
            int rowStartLine = trackLineNumbers ? sourceLineNumber : 0;
            offset += consumed;
            lineScanned = 0;

            if (line.IsEmpty && options.SkipEmptyLines)
            {
                if (trackLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            if (options.CommentCharacter is { } commentChar && line.Length > 0 && line[0] == commentChar)
            {
                if (trackLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            if (recordCount >= options.MaxRecordCount)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRecords,
                    $"Maximum record count of {options.MaxRecordCount} exceeded.");
            }

            recordCount++;

            currentRowStart = offset - consumed;
            currentRowLength = line.Length;
            currentLineNumber = recordCount;
            currentSourceLineNumber = rowStartLine;

            if (trackLineNumbers)
                sourceLineNumber++;

            ThrowIfDisposed();
            hasCurrent = true;
            hasRow = true;
            pendingRead = default;
            return true;
        }
    }

    private bool TryFillBufferSteadySyncOrStartRead(bool allowStreamRead, CancellationToken cancellationToken, out ValueTask<int> pendingRead)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (offset > 0)
        {
            var remaining = buffer.AsSpan(offset, length - offset);
            remaining.CopyTo(buffer);
            length = remaining.Length;
            offset = 0;
        }

        while (true)
        {
            if (stagedOffset < stagedLength)
            {
                CopyStagedToBuffer(Math.Min(buffer.Length, maxBufferSize));
                pendingRead = default;
                return true;
            }

            if (streamEof && decoderFlushed)
            {
                endOfStream = true;
                pendingRead = default;
                return true;
            }

            if (!allowStreamRead)
            {
                pendingRead = default;
                return false;
            }

            if (byteOffset < byteLength)
            {
                int availableBytes = byteLength - byteOffset;
                int charCapacity = Math.Min(buffer.Length, maxBufferSize);
                int availableChars = charCapacity - length;

                int maxCharsNeeded = activeEncoding.GetMaxCharCount(availableBytes);
                if (maxCharsNeeded > availableChars)
                {
                    if (availableChars == 0 && buffer.Length < maxBufferSize)
                    {
                        GrowCharBuffer();
                        continue;
                    }

                    EnsureStagedBuffer(maxCharsNeeded);

                    bool isFinalSliceAtStage = streamEof;
                    int decoded = decoder.GetChars(byteBuffer, byteOffset, availableBytes, stagedChars!, 0, flush: isFinalSliceAtStage);
                    ThrowIfDisposed();
                    byteOffset += availableBytes;
                    if (isFinalSliceAtStage)
                    {
                        decoderFlushed = true;
                    }

                    if (decoded == 0)
                    {
                        ReleaseStagedBuffer();
                        continue;
                    }

                    if (decoded <= availableChars)
                    {
                        stagedChars.AsSpan(0, decoded).CopyTo(buffer.AsSpan(length));
                        length += decoded;
                        ReleaseStagedBuffer();
                        pendingRead = default;
                        return true;
                    }

                    stagedOffset = 0;
                    stagedLength = decoded;
                    CopyStagedToBuffer(charCapacity);
                    pendingRead = default;
                    return true;
                }

                bool isFinalSlice = streamEof;
                int charsUsed = decoder.GetChars(byteBuffer, byteOffset, availableBytes, buffer, length, flush: isFinalSlice);
                ThrowIfDisposed();
                byteOffset += availableBytes;
                length += charsUsed;
                if (isFinalSlice)
                {
                    decoderFlushed = true;
                }

                if (charsUsed > 0)
                {
                    pendingRead = default;
                    return true;
                }

                continue;
            }

            if (streamEof)
            {
                int maxFlushChars = Math.Max(activeEncoding.GetMaxCharCount(2), activeEncoding.GetMaxCharCount(0) * 2);
                int charCapacity = Math.Min(buffer.Length, maxBufferSize);
                if (charCapacity - length >= maxFlushChars)
                {
                    int flushedChars = decoder.GetChars(byteBuffer, 0, 0, buffer, length, flush: true);
                    length += flushedChars;
                    decoderFlushed = true;
                    if (flushedChars == 0)
                    {
                        endOfStream = true;
                    }
                }
                else
                {
                    EnsureStagedBuffer(maxFlushChars);
                    int flushedChars = decoder.GetChars(byteBuffer, 0, 0, stagedChars!, 0, flush: true);
                    decoderFlushed = true;
                    if (flushedChars == 0)
                    {
                        endOfStream = true;
                        pendingRead = default;
                        return true;
                    }

                    stagedOffset = 0;
                    stagedLength = flushedChars;
                    CopyStagedToBuffer(charCapacity);
                }

                pendingRead = default;
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            byteOffset = 0;
            byteLength = 0;
            ValueTask<int> readTask = countingStream.ReadInnerAsync(byteBuffer.AsMemory(0, readChunkSize), cancellationToken);
            if (readTask.IsCompletedSuccessfully)
            {
                CompleteSteadyByteRead(readTask.Result, cancellationToken);
                continue;
            }

            if (readTask.IsCompleted)
            {
                CompleteSteadyByteRead(readTask.GetAwaiter().GetResult(), cancellationToken);
                continue;
            }

            pendingRead = countingStream.IsWindowsFileStream
                ? CountingReadStream.BridgePendingFileStreamReadAsync(readTask)
                : readTask;
            return false;
        }
    }

    private void CompleteSteadyByteRead(int read, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        countingStream.TrackBytesRead(read);
        if (read == 0)
        {
            streamEof = true;
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        byteLength = read;
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal async ValueTask<string?> ReadHeaderRowTextAsync(CancellationToken cancellationToken)
    {
        EnterActiveOperation();
        try
        {
            hasCurrent = false;
            cancellationToken.ThrowIfCancellationRequested();

            if (options.MaxInputSize is not null)
            {
                options.ValidateInputSize(countingStream.BytesRead);
            }

            if (options.SkipRows > 0 && initialRowsSkipped < options.SkipRows)
            {
                await SkipInitialRowsAsync(options.SkipRows, cancellationToken).ConfigureAwait(false);
            }

            if (options.RecordLength is { } fixedLength)
            {
                while (length - offset < fixedLength && !endOfStream)
                {
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                }

                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();

                if (length - offset == 0)
                {
                    offset = length;
                    initialRowsSkipped = (long)options.SkipRows + 1;
                    return null;
                }

                int headerLength = Math.Min(fixedLength, length - offset);
                ReadOnlySpan<char> headerSpan = buffer.AsSpan(offset, headerLength);
                int lineDelta = 0;
                bool nextPreviousRecordEndedWithCr = previousRecordEndedWithCr;
                if (trackLineNumbers)
                {
                    lineDelta = new FixedWidthLineScanner().CountNewlines(headerSpan, ref nextPreviousRecordEndedWithCr);
                }

                cancellationToken.ThrowIfCancellationRequested();
                string header = new(headerSpan);
                if (trackLineNumbers)
                {
                    sourceLineNumber += lineDelta;
                    previousRecordEndedWithCr = nextPreviousRecordEndedWithCr;
                }

                offset += headerLength;
                initialRowsSkipped = (long)options.SkipRows + 1;
                return header;
            }

            return await ConsumeHeaderLineAsync(cancellationToken, allocateString: true).ConfigureAwait(false);
        }
        finally
        {
            ExitActiveOperation();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SkipHeaderRowAsync(CancellationToken cancellationToken)
    {
        if (options.RecordLength is { } fixedLength)
        {
            await SkipInitialFixedLengthRowsAsync((long)options.SkipRows + 1, fixedLength, cancellationToken).ConfigureAwait(false);
            return;
        }

        _ = await ConsumeHeaderLineAsync(cancellationToken, allocateString: false).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<string?> ConsumeHeaderLineAsync(CancellationToken cancellationToken, bool allocateString)
    {
        int scanned = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int available = length - offset;
            if (available == 0 && endOfStream)
            {
                initialRowsSkipped = (long)options.SkipRows + 1;
                return null;
            }

            int lineEnd = -1;
            if (scanned < available)
            {
                int relativeEnd = new FixedWidthLineScanner().FindLineEnd(buffer.AsSpan(offset + scanned, available - scanned));
                if (relativeEnd >= 0)
                {
                    lineEnd = scanned + relativeEnd;
                }
            }

            int stagedTerminatorChars = 0;
            if (lineEnd == -1)
            {
                if (!endOfStream)
                {
                    if (available >= maxBufferSize)
                    {
                        stagedTerminatorChars = await ResolveStagedTerminatorAtCapAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        scanned = available;
                        await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
            }
            else if (!endOfStream && lineEnd == available - 1 && buffer[offset + lineEnd] == '\r')
            {
                int resolvedStagedChars = await TryResolveTrailingCrAsync(available, cancellationToken).ConfigureAwait(false);
                if (resolvedStagedChars < 0)
                {
                    scanned = lineEnd;
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                stagedTerminatorChars = resolvedStagedChars;
            }

            var span = buffer.AsSpan(offset, available);
            ReadOnlySpan<char> lineSpan;
            int consumed;
            if (lineEnd == -1)
            {
                lineSpan = span;
                consumed = span.Length;
            }
            else
            {
                lineSpan = span[..lineEnd];
                consumed = lineEnd + 1;
                if (lineEnd < span.Length - 1 && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n')
                {
                    consumed++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            CommitStagedTerminator(stagedTerminatorChars);
            offset += consumed;
            if (trackLineNumbers)
                sourceLineNumber++;

            ThrowIfDisposed();
            initialRowsSkipped = (long)options.SkipRows + 1;
            return allocateString ? lineSpan.ToString() : null;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SkipInitialRowsAsync(long rowsToSkip, CancellationToken cancellationToken)
    {
        if (options.RecordLength is { } fixedLength)
        {
            await SkipInitialFixedLengthRowsAsync(rowsToSkip, fixedLength, cancellationToken).ConfigureAwait(false);
            return;
        }

        int scanned = 0;
        while (initialRowsSkipped < rowsToSkip)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int available = length - offset;
            int lineEnd = -1;
            if (scanned < available)
            {
                int relativeEnd = new FixedWidthLineScanner().FindLineEnd(buffer.AsSpan(offset + scanned, available - scanned));
                if (relativeEnd >= 0)
                {
                    lineEnd = scanned + relativeEnd;
                }
            }

            int stagedTerminatorChars = 0;
            if (lineEnd == -1)
            {
                if (endOfStream)
                {
                    offset = length;
                    return;
                }

                if (available >= maxBufferSize)
                {
                    stagedTerminatorChars = await ResolveStagedTerminatorAtCapAsync(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    CommitStagedTerminator(stagedTerminatorChars);
                    offset = length;
                    scanned = 0;
                    if (trackLineNumbers)
                        sourceLineNumber++;
                    initialRowsSkipped++;
                    continue;
                }

                scanned = available;
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            // A split CRLF is one terminator, not a CR record followed by an empty LF record.
            if (!endOfStream && lineEnd == available - 1 && buffer[offset + lineEnd] == '\r')
            {
                int resolvedStagedChars = await TryResolveTrailingCrAsync(available, cancellationToken).ConfigureAwait(false);
                if (resolvedStagedChars < 0)
                {
                    scanned = lineEnd;
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                stagedTerminatorChars = resolvedStagedChars;
            }

            int consumed = lineEnd + 1;
            if (lineEnd < available - 1 && buffer[offset + lineEnd] == '\r' && buffer[offset + lineEnd + 1] == '\n')
            {
                consumed++;
            }

            cancellationToken.ThrowIfCancellationRequested();
            CommitStagedTerminator(stagedTerminatorChars);
            offset += consumed;
            scanned = 0;

            if (trackLineNumbers)
                sourceLineNumber++;

            initialRowsSkipped++;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SkipInitialFixedLengthRowsAsync(long rowsToSkip, int recordLength, CancellationToken cancellationToken)
    {
        while (initialRowsSkipped < rowsToSkip)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var available = length - offset;
            if (available < recordLength)
            {
                if (endOfStream)
                {
                    offset = length;
                    return;
                }
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            int lineDelta = 0;
            bool nextPreviousRecordEndedWithCr = previousRecordEndedWithCr;
            if (trackLineNumbers)
            {
                lineDelta = new FixedWidthLineScanner().CountNewlines(buffer.AsSpan(offset, recordLength), ref nextPreviousRecordEndedWithCr);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (trackLineNumbers)
            {
                sourceLineNumber += lineDelta;
                previousRecordEndedWithCr = nextPreviousRecordEndedWithCr;
            }

            offset += recordLength;
            initialRowsSkipped++;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> MoveNextFixedLengthAsync(int recordLength, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var available = length - offset;

            // Check if we have enough data for a record
            if (available >= recordLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (recordCount >= options.MaxRecordCount)
                {
                    throw new FixedWidthException(
                        FixedWidthErrorCode.TooManyRecords,
                        $"Maximum record count of {options.MaxRecordCount} exceeded.");
                }

                recordCount++;

                int rowStartLine = trackLineNumbers ? sourceLineNumber : 0;
                currentRowStart = offset;
                currentRowLength = recordLength;
                currentLineNumber = recordCount;
                currentSourceLineNumber = rowStartLine;

                // Count newlines in the record for source line tracking
                if (trackLineNumbers)
                {
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(buffer.AsSpan(offset, recordLength), ref previousRecordEndedWithCr);
                }

                offset += recordLength;
                ThrowIfDisposed();
                hasCurrent = true;
                return true;
            }

            if (endOfStream)
            {
                // Handle partial record at end
                if (available > 0)
                {
                    if (recordCount >= options.MaxRecordCount)
                    {
                        throw new FixedWidthException(
                            FixedWidthErrorCode.TooManyRecords,
                            $"Maximum record count of {options.MaxRecordCount} exceeded.");
                    }

                    throw new FixedWidthException(
                        FixedWidthErrorCode.InvalidRecordLength,
                        $"Expected record length of {recordLength}, but only {available} characters remaining.",
                        recordCount + 1);
                }
                return false;
            }

            await FillBufferAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> MoveNextLineBasedAsync(CancellationToken cancellationToken)
    {
        int scanned = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int available = length - offset;
            if (available == 0 && endOfStream)
            {
                return false;
            }

            int lineEnd = -1;
            if (scanned < available)
            {
                int relativeEnd = new FixedWidthLineScanner().FindLineEnd(buffer.AsSpan(offset + scanned, available - scanned));
                if (relativeEnd >= 0)
                {
                    lineEnd = scanned + relativeEnd;
                }
            }

            int stagedTerminatorChars = 0;
            if (lineEnd == -1)
            {
                if (!endOfStream)
                {
                    if (available >= maxBufferSize)
                    {
                        stagedTerminatorChars = await ResolveStagedTerminatorAtCapAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        scanned = available;
                        await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
            }
            else if (!endOfStream && lineEnd == available - 1 && buffer[offset + lineEnd] == '\r')
            {
                // Back up one character so the trailing CR is paired with any incoming LF.
                int resolvedStagedChars = await TryResolveTrailingCrAsync(available, cancellationToken).ConfigureAwait(false);
                if (resolvedStagedChars < 0)
                {
                    scanned = lineEnd;
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                stagedTerminatorChars = resolvedStagedChars;
            }

            var span = buffer.AsSpan(offset, available);
            ReadOnlySpan<char> line;
            int consumed;

            if (lineEnd == -1)
            {
                // Last line without newline
                line = span;
                consumed = span.Length;
            }
            else
            {
                line = span[..lineEnd];
                consumed = lineEnd + 1;
                if (lineEnd < span.Length - 1 && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n')
                {
                    consumed++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            CommitStagedTerminator(stagedTerminatorChars);
            int rowStartLine = trackLineNumbers ? sourceLineNumber : 0;
            offset += consumed;
            scanned = 0;

            // Handle empty lines
            if (line.IsEmpty && options.SkipEmptyLines)
            {
                if (trackLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            // Handle comment lines
            if (options.CommentCharacter is { } commentChar && line.Length > 0 && line[0] == commentChar)
            {
                if (trackLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            if (recordCount >= options.MaxRecordCount)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRecords,
                    $"Maximum record count of {options.MaxRecordCount} exceeded.");
            }

            recordCount++;

            // Store the row data (need to ensure it's before the offset adjustment)
            currentRowStart = offset - consumed;
            currentRowLength = line.Length;
            currentLineNumber = recordCount;
            currentSourceLineNumber = rowStartLine;

            if (trackLineNumbers)
                sourceLineNumber++;

            ThrowIfDisposed();
            hasCurrent = true;
            return true;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FillBufferAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (offset > 0)
        {
            var remaining = buffer.AsSpan(offset, length - offset);
            remaining.CopyTo(buffer);
            length = remaining.Length;
            offset = 0;
        }

        while (true)
        {
            if (stagedOffset < stagedLength)
            {
                CopyStagedToBuffer(Math.Min(buffer.Length, maxBufferSize));
                return;
            }

            if (!configuredPreambleSettled)
            {
                if (byteOffset == byteLength && !streamEof)
                {
                    byteOffset = 0;
                    byteLength = 0;
                    cancellationToken.ThrowIfCancellationRequested();
                    int firstRead = await ReadIntoByteBufferAsync(0, readChunkSize, cancellationToken).ConfigureAwait(false);
                    if (firstRead == 0)
                    {
                        streamEof = true;
                        configuredPreambleSettled = true;
                        detectEncoding = false;
                        cancellationToken.ThrowIfCancellationRequested();
                        continue;
                    }

                    byteLength = firstRead;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                bool prefixMatches = MatchConfiguredPreambleIncrementally();
                while (prefixMatches && preambleMatched < configuredPreamble.Length && !streamEof)
                {
                    if (byteOffset > 0)
                    {
                        var unread = byteBuffer.AsSpan(byteOffset, byteLength - byteOffset);
                        unread.CopyTo(byteBuffer);
                        byteLength = unread.Length;
                        byteOffset = 0;
                    }

                    if (byteLength == byteBuffer.Length)
                    {
                        GrowByteBuffer();
                    }

                    int preambleTarget = Math.Max(readChunkSize, configuredPreamble.Length);
                    int remainingTarget = preambleTarget - byteLength;
                    int bytesToRead = Math.Min(remainingTarget, Math.Min(readChunkSize, byteBuffer.Length - byteLength));
                    cancellationToken.ThrowIfCancellationRequested();
                    int bomRead = await ReadIntoByteBufferAsync(
                        byteLength,
                        bytesToRead,
                        cancellationToken).ConfigureAwait(false);
                    if (bomRead == 0)
                    {
                        streamEof = true;
                        cancellationToken.ThrowIfCancellationRequested();
                        break;
                    }

                    byteLength += bomRead;
                    cancellationToken.ThrowIfCancellationRequested();
                    prefixMatches = MatchConfiguredPreambleIncrementally();
                }

                configuredPreambleSettled = true;
                if (prefixMatches && preambleMatched == configuredPreamble.Length)
                {
                    byteOffset += configuredPreamble.Length;
                    detectEncoding = false;
                }
                else if (prefixMatches)
                {
                    // EOF arrived mid-preamble; keep the configured decoder so EOF flushing runs its fallback.
                    detectEncoding = false;
                }
            }

            if (detectEncoding && byteOffset < byteLength)
            {
                await ResolveStandardBomAsync(cancellationToken).ConfigureAwait(false);
            }

            if (byteOffset < byteLength)
            {
                int availableBytes = byteLength - byteOffset;
                int charCapacity = Math.Min(buffer.Length, maxBufferSize);
                int availableChars = charCapacity - length;

                int maxCharsNeeded = activeEncoding.GetMaxCharCount(availableBytes);
                if (maxCharsNeeded > availableChars)
                {
                    if (availableChars == 0 && buffer.Length < maxBufferSize)
                    {
                        GrowCharBuffer();
                        continue;
                    }

                    EnsureStagedBuffer(maxCharsNeeded);

                    bool isFinalSliceAtStage = streamEof;
                    int decoded = decoder.GetChars(byteBuffer, byteOffset, availableBytes, stagedChars!, 0, flush: isFinalSliceAtStage);
                    ThrowIfDisposed();
                    byteOffset += availableBytes;
                    if (isFinalSliceAtStage)
                    {
                        decoderFlushed = true;
                    }

                    if (decoded == 0)
                    {
                        ReleaseStagedBuffer();
                        continue;
                    }

                    if (decoded <= availableChars)
                    {
                        stagedChars.AsSpan(0, decoded).CopyTo(buffer.AsSpan(length));
                        length += decoded;
                        ReleaseStagedBuffer();
                        return;
                    }

                    stagedOffset = 0;
                    stagedLength = decoded;
                    CopyStagedToBuffer(charCapacity);
                    return;
                }

                bool isFinalSlice = streamEof;
                int charsUsed = decoder.GetChars(byteBuffer, byteOffset, availableBytes, buffer, length, flush: isFinalSlice);
                ThrowIfDisposed();
                byteOffset += availableBytes;
                length += charsUsed;
                if (isFinalSlice)
                {
                    decoderFlushed = true;
                }

                if (charsUsed > 0)
                {
                    return;
                }

                continue;
            }

            if (streamEof)
            {
                if (decoderFlushed)
                {
                    endOfStream = true;
                    return;
                }

                // Avoid GetCharCount(..., flush: true) + GetChars(..., flush: true) so custom DecoderFallbacks
                // execute only once at EOF. Reserve enough space for multi-unit EOF flushes (e.g. UTF-16LE
                // pending high surrogate + odd byte) and stage EOF output across record boundaries near cap.
                int maxFlushChars = Math.Max(activeEncoding.GetMaxCharCount(2), activeEncoding.GetMaxCharCount(0) * 2);
                int charCapacity = Math.Min(buffer.Length, maxBufferSize);
                if (charCapacity - length >= maxFlushChars)
                {
                    int flushedChars = decoder.GetChars(byteBuffer, 0, 0, buffer, length, flush: true);
                    length += flushedChars;
                    decoderFlushed = true;
                    if (flushedChars == 0)
                    {
                        endOfStream = true;
                    }
                }
                else
                {
                    EnsureStagedBuffer(maxFlushChars);
                    int flushedChars = decoder.GetChars(byteBuffer, 0, 0, stagedChars!, 0, flush: true);
                    decoderFlushed = true;
                    if (flushedChars == 0)
                    {
                        endOfStream = true;
                        return;
                    }

                    stagedOffset = 0;
                    stagedLength = flushedChars;
                    CopyStagedToBuffer(charCapacity);
                }

                return;
            }

            await ReadNextByteChunkAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private ValueTask<int> TryResolveTrailingCrAsync(int available, CancellationToken cancellationToken)
    {
        if (TryPeekTrailingCrFromStaged(out int stagedCharsToConsume))
        {
            return ValueTask.FromResult(stagedCharsToConsume);
        }

        if (available < maxBufferSize)
        {
            return ValueTask.FromResult(-1);
        }

        return TryResolveTrailingCrAtCapAsync(cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> TryResolveTrailingCrAtCapAsync(CancellationToken cancellationToken)
    {
        await FillStagedForLookaheadAsync(cancellationToken).ConfigureAwait(false);
        if (TryPeekTrailingCrFromStaged(out int stagedCharsToConsume))
        {
            return stagedCharsToConsume;
        }

        return endOfStream ? 0 : -1;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ResolveStagedTerminatorAtCapAsync(CancellationToken cancellationToken)
    {
        if (pendingCapCrConsumed)
        {
            await FillStagedForLookaheadAsync(cancellationToken).ConfigureAwait(false);
            return stagedOffset < stagedLength && stagedChars![stagedOffset] == '\n' ? 1 : 0;
        }

        await FillStagedForLookaheadAsync(cancellationToken).ConfigureAwait(false);
        if (endOfStream)
        {
            return 0;
        }

        char next = stagedChars![stagedOffset];
        if (next == '\n')
        {
            return 1;
        }

        if (next == '\r')
        {
            if (stagedOffset + 1 < stagedLength)
            {
                return stagedChars[stagedOffset + 1] == '\n' ? 2 : 1;
            }

            cancellationToken.ThrowIfCancellationRequested();
            ConsumeStagedChar();
            pendingCapCrConsumed = true;
            await FillStagedForLookaheadAsync(cancellationToken).ConfigureAwait(false);
            return stagedOffset < stagedLength && stagedChars[stagedOffset] == '\n' ? 1 : 0;
        }

        // Next character belongs to the same record beyond maxBufferSize; reuse the standard exception.
        GrowCharBuffer();
        return 0;
    }

    private void CommitStagedTerminator(int stagedTerminatorChars)
    {
        pendingCapCrConsumed = false;
        if (stagedTerminatorChars > 0)
        {
            stagedOffset += stagedTerminatorChars;
            if (stagedOffset >= stagedLength)
            {
                stagedOffset = 0;
                stagedLength = 0;
                ReleaseStagedBuffer();
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FillStagedForLookaheadAsync(CancellationToken cancellationToken)
    {
        while (stagedOffset >= stagedLength && !endOfStream)
        {
            if (detectEncoding && byteOffset < byteLength)
            {
                await ResolveStandardBomAsync(cancellationToken).ConfigureAwait(false);
            }

            if (byteOffset < byteLength)
            {
                int availableBytes = byteLength - byteOffset;
                EnsureStagedBuffer(activeEncoding.GetMaxCharCount(availableBytes));

                bool isFinalSlice = streamEof;
                int decoded = decoder.GetChars(byteBuffer, byteOffset, availableBytes, stagedChars!, 0, flush: isFinalSlice);
                ThrowIfDisposed();
                byteOffset += availableBytes;
                if (isFinalSlice)
                {
                    decoderFlushed = true;
                }

                if (decoded > 0)
                {
                    stagedOffset = 0;
                    stagedLength = decoded;
                    return;
                }

                ReleaseStagedBuffer();
                continue;
            }

            if (streamEof)
            {
                if (decoderFlushed)
                {
                    endOfStream = true;
                    return;
                }

                int maxFlushChars = Math.Max(activeEncoding.GetMaxCharCount(2), activeEncoding.GetMaxCharCount(0) * 2);
                EnsureStagedBuffer(maxFlushChars);
                int flushedChars = decoder.GetChars(byteBuffer, 0, 0, stagedChars!, 0, flush: true);
                decoderFlushed = true;
                if (flushedChars == 0)
                {
                    endOfStream = true;
                    return;
                }

                stagedOffset = 0;
                stagedLength = flushedChars;
                return;
            }

            await ReadNextByteChunkAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadNextByteChunkAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byteOffset = 0;
        byteLength = 0;
        int read = await ReadIntoByteBufferAsync(0, readChunkSize, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            streamEof = true;
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        byteLength = read;
        cancellationToken.ThrowIfCancellationRequested();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadIntoByteBufferAsync(int destinationOffset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        ValueTask<int> readTask = countingStream.ReadInnerAsync(byteBuffer.AsMemory(destinationOffset, count), cancellationToken);
        if (readTask.IsCompletedSuccessfully)
        {
            int syncRead = readTask.Result;
            ThrowIfDisposed();
            countingStream.TrackBytesRead(syncRead);
            return syncRead;
        }

        if (readTask.IsCompleted)
        {
            int completedRead = readTask.GetAwaiter().GetResult();
            ThrowIfDisposed();
            countingStream.TrackBytesRead(completedRead);
            return completedRead;
        }

        if (countingStream.IsWindowsFileStream)
        {
            readTask = CountingReadStream.BridgePendingFileStreamReadAsync(readTask);
        }

        RawByteReadSource source;
        if (Volatile.Read(ref rawReadSource) is { CanReuse: true } reusable)
        {
            source = reusable;
        }
        else
        {
            source = new RawByteReadSource(this);
            Volatile.Write(ref rawReadSource, source);
        }
        int asyncRead = await source.Start(readTask, destinationOffset).ConfigureAwait(false);
        ThrowIfDisposed();
        countingStream.TrackBytesRead(asyncRead);
        return asyncRead;
    }

    private void CommitAbortedRawRead(int destinationOffset, int read)
    {
        countingStream.TrackBytesRead(read);
        if (read == 0)
        {
            streamEof = true;
            return;
        }

        byteLength = destinationOffset + read;
    }

    private bool TryPeekTrailingCrFromStaged(out int stagedCharsToConsume)
    {
        if (stagedOffset >= stagedLength)
        {
            stagedCharsToConsume = 0;
            return false;
        }

        stagedCharsToConsume = stagedChars![stagedOffset] == '\n' ? 1 : 0;
        return true;
    }

    private void ConsumeStagedChar()
    {
        stagedOffset++;
        if (stagedOffset == stagedLength)
        {
            stagedOffset = 0;
            stagedLength = 0;
            ReleaseStagedBuffer();
        }
    }

    private void EnsureStagedBuffer(int requiredChars)
    {
        if (stagedChars is not null && stagedChars.Length >= requiredChars)
        {
            return;
        }

        if (stagedChars is { } previousStaged)
        {
            stagedChars = null;
            ReturnBuffer(previousStaged);
        }

        char[] rented = RentBuffer(requiredChars);
        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
        {
            ReturnBuffer(rented);
            ThrowIfDisposed();
        }

        stagedChars = rented;
    }

    private void ReleaseStagedBuffer()
    {
        if (stagedChars is { } toReturn)
        {
            stagedChars = null;
            ReturnBuffer(toReturn);
        }
    }

    private void CopyStagedToBuffer(int charCapacity)
    {
        int availableChars = charCapacity - length;
        if (availableChars == 0)
        {
            GrowCharBuffer();
            availableChars = Math.Min(buffer.Length, maxBufferSize) - length;
        }

        int toCopy = Math.Min(stagedLength - stagedOffset, availableChars);
        stagedChars.AsSpan(stagedOffset, toCopy).CopyTo(buffer.AsSpan(length));
        stagedOffset += toCopy;
        length += toCopy;
        if (stagedOffset == stagedLength)
        {
            stagedOffset = 0;
            stagedLength = 0;
            ReleaseStagedBuffer();
        }
    }

    private void GrowCharBuffer()
    {
        // Check to prevent unbounded buffer growth (DoS protection)
        if (buffer.Length >= maxBufferSize)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.ParseError,
                string.Create(CultureInfo.InvariantCulture, $"Record exceeds maximum size of {maxBufferSize:N0} characters. ") +
                "Ensure records have proper line endings.");
        }

        int nextSize = (int)Math.Min((long)buffer.Length * 2, maxBufferSize);
        var newBuffer = RentBuffer(nextSize);
        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
        {
            ReturnBuffer(newBuffer);
            ThrowIfDisposed();
        }

        buffer.AsSpan(0, length).CopyTo(newBuffer);
        ReturnBuffer(buffer);
        buffer = newBuffer;
    }

    private bool MatchConfiguredPreambleIncrementally()
    {
        int available = byteLength - byteOffset;
        int remainingToCompare = Math.Min(available, configuredPreamble.Length) - preambleMatched;
        if (remainingToCompare <= 0)
        {
            return true;
        }

        ReadOnlySpan<byte> bufferedSlice = byteBuffer.AsSpan(byteOffset + preambleMatched, remainingToCompare);
        ReadOnlySpan<byte> expectedSlice = configuredPreamble.AsSpan(preambleMatched, remainingToCompare);
        if (!bufferedSlice.SequenceEqual(expectedSlice))
        {
            return false;
        }

        preambleMatched += remainingToCompare;
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ResolveStandardBomAsync(CancellationToken cancellationToken)
    {
        while (detectEncoding && byteOffset < byteLength)
        {
            DetectStandardBom(streamEof);
            if (!detectEncoding)
            {
                return;
            }

            if (streamEof)
            {
                detectEncoding = false;
                return;
            }

            if (!IsAmbiguousStandardBomPrefix(byteBuffer.AsSpan(byteOffset, byteLength - byteOffset)))
            {
                // Initial bytes cannot start any standard BOM; stop detection before payload reaches the decoder.
                detectEncoding = false;
                return;
            }

            if (byteOffset > 0)
            {
                var unread = byteBuffer.AsSpan(byteOffset, byteLength - byteOffset);
                unread.CopyTo(byteBuffer);
                byteLength = unread.Length;
                byteOffset = 0;
            }

            if (byteLength == byteBuffer.Length)
            {
                GrowByteBuffer();
            }

            int bytesToRead = Math.Min(readChunkSize, byteBuffer.Length - byteLength);
            cancellationToken.ThrowIfCancellationRequested();
            int moreRead = await ReadIntoByteBufferAsync(byteLength, bytesToRead, cancellationToken).ConfigureAwait(false);
            if (moreRead == 0)
            {
                streamEof = true;
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }

            byteLength += moreRead;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static bool IsAmbiguousStandardBomPrefix(ReadOnlySpan<byte> available)
    {
        return available.Length switch
        {
            1 => available[0] is 0xEF or 0xFE or 0xFF or 0x00,
            2 => IsAmbiguousTwoByteBomPrefix(available[0], available[1]),
            3 => IsAmbiguousThreeByteBomPrefix(available[0], available[1], available[2]),
            _ => false
        };
    }

    private static bool IsAmbiguousTwoByteBomPrefix(byte b0, byte b1) => (b0, b1) switch
    {
        (0xEF, 0xBB) => true,
        (0xFF, 0xFE) => true,
        (0x00, 0x00) => true,
        _ => false
    };

    private static bool IsAmbiguousThreeByteBomPrefix(byte b0, byte b1, byte b2) => (b0, b1, b2) switch
    {
        (0xFF, 0xFE, 0x00) => true,
        (0x00, 0x00, 0xFE) => true,
        _ => false
    };

    private void DetectStandardBom(bool isEof)
    {
        int count = byteLength - byteOffset;
        if (count < 2)
        {
            if (isEof || !IsAmbiguousStandardBomPrefix(byteBuffer.AsSpan(byteOffset, count)))
            {
                detectEncoding = false;
            }

            return;
        }

        var available = byteBuffer.AsSpan(byteOffset, count);

        if (available[0] == 0xFE && available[1] == 0xFF)
        {
            SwitchEncoding(Encoding.BigEndianUnicode);
            byteOffset += 2;
            detectEncoding = false;
            return;
        }

        if (available[0] == 0xFF && available[1] == 0xFE)
        {
            if (count >= 4 && available[2] == 0x00 && available[3] == 0x00)
            {
                SwitchEncoding(Encoding.UTF32);
                byteOffset += 4;
                detectEncoding = false;
                return;
            }

            if (!isEof && (count == 2 || (count == 3 && available[2] == 0x00)))
            {
                return;
            }

            SwitchEncoding(Encoding.Unicode);
            byteOffset += 2;
            detectEncoding = false;
            return;
        }

        if (count >= 3 && available[0] == 0xEF && available[1] == 0xBB && available[2] == 0xBF)
        {
            SwitchEncoding(Encoding.UTF8);
            byteOffset += 3;
            detectEncoding = false;
            return;
        }

        if (count >= 4 && available[0] == 0x00 && available[1] == 0x00 && available[2] == 0xFE && available[3] == 0xFF)
        {
            SwitchEncoding(new UTF32Encoding(bigEndian: true, byteOrderMark: true));
            byteOffset += 4;
            detectEncoding = false;
            return;
        }

        if (count == 2 && !isEof && IsAmbiguousStandardBomPrefix(available))
        {
            return;
        }

        if (count == 3 && !isEof && IsAmbiguousStandardBomPrefix(available))
        {
            return;
        }

        detectEncoding = false;
    }

    private void GrowByteBuffer()
    {
        if (byteBuffer.Length >= maxBufferSize)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.ParseError,
                string.Create(CultureInfo.InvariantCulture, $"Record exceeds maximum size of {maxBufferSize:N0} characters. ") +
                "Ensure records have proper line endings.");
        }

        int nextSize = (int)Math.Min((long)byteBuffer.Length * 2, maxBufferSize);
        var newBuffer = bytePool.Rent(nextSize);
        byteBuffer.AsSpan(0, byteLength).CopyTo(newBuffer);
        bytePool.Return(byteBuffer, clearArray: true);
        byteBuffer = newBuffer;
    }

    private void SwitchEncoding(Encoding detected)
    {
        // Always adopt the auto-detected BOM encoding and its decoder/fallback behavior
        // when the configured encoding's own preamble did not match (e.g., UTF8Encoding(false, true)).
        activeEncoding = detected;
        decoder = detected.GetDecoder();
    }

    internal void Dispose()
    {
        var scope = new DisposeSyncScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
    }

    private void DisposeCore()
    {
        if (!TryBeginDispose())
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            return;
        }

        try
        {
            countingStream.Dispose();
        }
        finally
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        }
    }

    /// <summary>
    /// Asynchronously releases resources used by the reader.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    /// <remarks>
    /// The underlying stream is only closed if <c>leaveOpen</c> was <see langword="false"/> when the reader was created.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        var scope = new DisposeAsyncScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeAsyncCore()
    {
        if (!TryBeginDispose())
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            return ValueTask.CompletedTask;
        }

        ValueTask disposeTask;
        try
        {
            disposeTask = countingStream.DisposeAsync();
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            if (suppressCleanupFailure)
            {
                return ValueTask.CompletedTask;
            }

            throw;
        }

        if (disposeTask.IsCompletedSuccessfully)
        {
            try
            {
                disposeTask.GetAwaiter().GetResult();
            }
            finally
            {
                Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
                Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            }

            return ValueTask.CompletedTask;
        }

        return DisposeStreamSlowAsync(this, disposeTask);
    }

    private static async ValueTask DisposeStreamSlowAsync(FixedWidthAsyncStreamReader owner, ValueTask disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StackOverflowException && owner.suppressCleanupFailure)
        {
            // Preserve the primary read or setup failure when cleanup also faults.
        }
        finally
        {
            Volatile.Read(ref owner.rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref owner.steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        }
    }

    private readonly struct DisposeSyncScope(FixedWidthAsyncStreamReader owner) : IAsyncStateMachine
    {
        public void MoveNext() => owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private struct DisposeAsyncScope(FixedWidthAsyncStreamReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeAsyncCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private void EnterActiveOperation()
    {
        Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
        Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
            {
                throw new ObjectDisposedException(nameof(FixedWidthAsyncStreamReader));
            }

            if ((state & (LEASE_ACTIVE_MASK | LEASE_AWAITING_GET_RESULT_BIT)) != 0)
            {
                throw new InvalidOperationException("Concurrent reads on FixedWidthAsyncStreamReader are not supported.");
            }

            if (Interlocked.CompareExchange(ref leaseState, state + 1, state) == state)
            {
                return;
            }
        }
    }

    private void IncrementActiveLease() => Interlocked.Increment(ref leaseState);

    private bool TryCompleteActiveOperationAwaitingGetResult()
    {
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            bool disposed = (state & LEASE_DISPOSED_BIT) != 0;
            int next = disposed
                ? state - 1
                : ((state - 1) | LEASE_AWAITING_GET_RESULT_BIT);
            if (Interlocked.CompareExchange(ref leaseState, next, state) == state)
            {
                if ((next & (LEASE_DISPOSED_BIT | LEASE_ACTIVE_MASK)) == LEASE_DISPOSED_BIT)
                {
                    hasCurrent = false;
                    hasDeferredResult = false;
                    deferredResult = false;
                    ReturnAllPooledBuffers();
                }

                return !disposed;
            }
        }
    }

    private void ClearAwaitingGetResult()
        => _ = Interlocked.And(ref leaseState, ~LEASE_AWAITING_GET_RESULT_BIT);

    private void ExitActiveOperation()
    {
        int remaining = Interlocked.Decrement(ref leaseState);
        if ((remaining & (LEASE_DISPOSED_BIT | LEASE_ACTIVE_MASK)) == LEASE_DISPOSED_BIT)
        {
            hasCurrent = false;
            hasDeferredResult = false;
            deferredResult = false;
            ReturnAllPooledBuffers();
        }
    }

    private bool TryBeginDispose()
    {
        Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
        Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref leaseState, (state & ~LEASE_AWAITING_GET_RESULT_BIT) | LEASE_DISPOSED_BIT, state) == state)
            {
                hasCurrent = false;
                hasDeferredResult = false;
                deferredResult = false;
                if ((state & LEASE_ACTIVE_MASK) == 0)
                {
                    ReturnAllPooledBuffers();
                }

                Volatile.Read(ref rawReadSource)?.StartFallbackDrainPollIfNeeded();
                Volatile.Read(ref steadyRefillSource)?.StartFallbackDrainPollIfNeeded();
                return true;
            }
        }
    }

    private void ReturnAllPooledBuffers()
    {
        char[]? charBuffer = Interlocked.Exchange(ref buffer, null!);
        if (charBuffer is not null)
        {
            ReturnBuffer(charBuffer);
        }

        stagedOffset = 0;
        stagedLength = 0;
        if (Interlocked.Exchange(ref stagedChars, null) is { } staged)
        {
            ReturnBuffer(staged);
        }

        if (Interlocked.Exchange(ref byteBuffer, null!) is { } bBuf)
        {
            bytePool.Return(bBuf, clearArray: true);
        }
    }

    private char[] RentBuffer(int minimumLength)
    {
        return charPool.Rent(minimumLength);
    }

    private void ReturnBuffer(char[] toReturn)
    {
        charPool.Return(toReturn, clearArray: true);
    }

    private void ThrowIfDisposed()
    {
        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
        {
            throw new ObjectDisposedException(nameof(FixedWidthAsyncStreamReader));
        }
    }
}
