using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths;
using System.Globalization;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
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
}
