using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths;
using System.Globalization;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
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
}
