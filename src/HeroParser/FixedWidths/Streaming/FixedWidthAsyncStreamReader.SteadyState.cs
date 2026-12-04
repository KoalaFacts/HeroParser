using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths;
using System.Globalization;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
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
}
