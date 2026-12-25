using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Streaming;

public sealed partial class CsvAsyncStreamReader
{
    private bool TryMoveNextOrStartRead(CancellationToken cancellationToken, out bool hasRow, out ValueTask<int> pendingRead)
    {
        while (true)
        {
            // Per-row hot path: rows already scanned are handed out before the buffer is touched again
            // (a refill compacts the buffer, and pending batch rows point into the current window).
            if (cursor is not null && cursor.TryTake(out var pendingRow))
            {
                if (EmitBatchRow(pendingRow))
                {
                    hasRow = true;
                    pendingRead = default;
                    return true;
                }
                continue;
            }

            if (!EndOfStream && offset >= length)
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            if (!BomProcessed && !TryProcessBom() && !EndOfStream)
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            // A short read can contain only the BOM; it is not the end of the stream.
            if (offset >= length && !EndOfStream)
                continue;

            if (cursor is not null)
            {
                switch (cursor.Advance<byte>(buffer, ref offset, length, EndOfStream, ref sourceLineNumber))
                {
                    case CsvBatchStep.Continue:
                        continue;

                    case CsvBatchStep.RefillNeeded:
                        if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                        {
                            hasRow = false;
                            return false;
                        }

                        continue;

                    case CsvBatchStep.EndOfInput:
                        ThrowIfDisposed();
                        hasRow = false;
                        pendingRead = default;
                        return true;

                    case CsvBatchStep.ParsePerRow:
                    default:
                        break; // fall through to the per-row parser at the current offset
                }
            }

            var span = buffer.AsSpan(offset, length - offset);

            CurrentFromBatch = false;

            int rowStartOffset = offset;
            int rowStartLine = TrackLineNumbers ? sourceLineNumber : 0;

            CsvRowParseResult result;
            try
            {
                var rowParser = new CsvRowParser(options);
                result = TrackLineNumbers
                    ? rowParser.ParseRow<byte, TrackLineNumbers>(span, columnEndsBuffer)
                    : rowParser.ParseRow<byte, NoTrackLineNumbers>(span, columnEndsBuffer);
            }
            catch (CsvException ex) when (!EndOfStream &&
                (ex.QuoteStartPosition.HasValue || (options.AllowNewlinesInsideQuotes
                    ? !HasUnquotedLineEnding(span)
                    : span.IndexOfAny((byte)'\n', (byte)'\r') < 0)))
            {
                // An open quote, or a row with no permitted line ending in the buffered data yet, is a
                // partial row: a limit it seems to break (field length, column count) must be judged on
                // the complete row, so read more first.
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }
            catch (CsvException ex) when (ex.QuoteStartPosition.HasValue && span.Length > maxRowSize)
            {
                throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
            }

            if (result.CharsConsumed == 0)
            {
                ThrowIfDisposed();
                hasRow = false;
                pendingRead = default;
                return true;
            }

            if (result.RowLength > maxRowSize)
            {
                throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
            }

            // A comment that runs to the end of the buffer: consuming it now would turn the rest of the comment
            // (or the LF after its CR) into a new line. Keep only its marker, so that a long comment is neither
            // rescanned nor counted against the row size limit, and read on.
            if (!EndOfStream && result.RowLength == 0 && result.CharsConsumed == span.Length &&
                options.CommentCharacter is char comment && span is not ([(byte)'\r'] or [.., (byte)'\n']))
            {
                offset = length - (span[^1] == (byte)'\r' ? 2 : 1);
                buffer[offset] = (byte)comment;
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            if (result.RowLength == span.Length && !EndOfStream)
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            // The row closed on a CR that is the buffer's last byte: its LF may arrive with the next
            // read, and closing now would turn that LF into a phantom blank line. Refill first.
            if (!EndOfStream && result.CharsConsumed == span.Length && result.CharsConsumed > result.RowLength && span[^1] == (byte)'\r')
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            offset = rowStartOffset + result.CharsConsumed;
            if (TrackLineNumbers)
                sourceLineNumber += result.NewlineCount;

            if (result.RowLength == 0)
                continue;

            if (rowCount >= options.MaxRowCount)
            {
                throw new CsvException(
                    CsvErrorCode.TooManyRows,
                    $"CSV exceeds maximum row limit of {options.MaxRowCount}");
            }

            rowCount++;

            if (remainingSkipRows > 0)
            {
                remainingSkipRows--;
                continue;
            }

            currentRowStart = rowStartOffset;
            currentRowLength = result.RowLength;
            currentColumnCount = result.ColumnCount;
            currentRowNumber = rowCount;
            currentSourceLineNumber = TrackLineNumbers ? rowStartLine : rowCount;
            CurrentHadLineEnding = result.CharsConsumed > result.RowLength;
            ThrowIfDisposed();
            HasCurrent = true;
            hasRow = true;
            pendingRead = default;
            return true;
        }
    }

    private bool HasUnquotedLineEnding(ReadOnlySpan<byte> row)
    {
        bool inQuotes = false;
        byte quote = (byte)options.Quote;
        byte? escape = options.EscapeCharacter is char escapeCharacter ? (byte)escapeCharacter : null;
        for (int i = 0; i < row.Length; i++)
        {
            if (escape.HasValue && row[i] == escape && i + 1 < row.Length)
            {
                i++;
            }
            else if (options.EnableQuotedFields && row[i] == quote)
            {
                if (inQuotes && i + 1 < row.Length && row[i + 1] == quote)
                    i++;
                else
                    inQuotes = !inQuotes;
            }
            else if (!inQuotes && (row[i] == (byte)'\r' || row[i] == (byte)'\n'))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Applies the per-row bookkeeping (size limit, row count, skip rows) to a scanned row and makes it
    /// current. Returns false when the row is skipped.
    /// </summary>
    private bool EmitBatchRow(CsvBatchRow row)
    {
        if (row.Length > maxRowSize)
        {
            throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
        }

        if (rowCount >= options.MaxRowCount)
        {
            throw new CsvException(
                CsvErrorCode.TooManyRows,
                $"CSV exceeds maximum row limit of {options.MaxRowCount}");
        }

        rowCount++;

        if (remainingSkipRows > 0)
        {
            remainingSkipRows--;
            return false;
        }

        CurrentFromBatch = true;
        currentBatchRow = row;
        currentRowNumber = rowCount;
        currentSourceLineNumber = TrackLineNumbers ? row.SourceLine : rowCount;
        ThrowIfDisposed();
        HasCurrent = true;
        return true;
    }

    private bool TryProcessBom()
    {
        if (BomProcessed)
            return true;

        int available = length - offset;

        // UTF-16 BOMs are conclusive at two bytes: report unsupported encodings
        // without waiting for unrelated data from a still-open stream.
        if (available >= 2)
        {
            if (buffer[offset] == 0xFF && buffer[offset + 1] == 0xFE)
                throw new CsvException(CsvErrorCode.InvalidOptions, "UTF-16 LE encoding detected. HeroParser only supports UTF-8.");
            if (buffer[offset] == 0xFE && buffer[offset + 1] == 0xFF)
                throw new CsvException(CsvErrorCode.InvalidOptions, "UTF-16 BE encoding detected. HeroParser only supports UTF-8.");
        }

        if (available < 3 && !EndOfStream)
        {
            if (available == 0)
                return false;

            byte first = buffer[offset];
            // Only EF / EF BB can still be a UTF-8 BOM. A single FF or FE
            // also needs its second byte to rule out an unsupported UTF-16 BOM.
            if (first == 0xEF && (available == 1 || buffer[offset + 1] == 0xBB))
                return false;
            if (available == 1 && (first == 0xFF || first == 0xFE))
                return false;
        }

        if (available >= 3 && buffer[offset] == 0xEF && buffer[offset + 1] == 0xBB && buffer[offset + 2] == 0xBF)
        {
            offset += 3;
        }

        BomProcessed = true;
        return true;
    }

    private bool TryFillBufferSyncOrStartRead(CancellationToken cancellationToken, out ValueTask<int> pendingRead)
    {
        ThrowIfDisposed();

        if (offset > 0)
        {
            var remaining = buffer.AsSpan(offset, length - offset);
            remaining.CopyTo(buffer);
            length = remaining.Length;
            offset = 0;
        }

        int maxBuffer = MaxBufferSize;
        int capacity = Math.Min(buffer.Length, maxBuffer);
        if (length == capacity)
        {
            if (capacity >= maxBuffer)
            {
                throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
            }

            int newSize = Math.Min(capacity * 2, maxBuffer);
            var newBuffer = RentBuffer(newSize);
            if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
            {
                ReturnBuffer(newBuffer);
                ThrowIfDisposed();
            }

            buffer.AsSpan(0, length).CopyTo(newBuffer);
            ReturnBuffer(buffer);
            buffer = newBuffer;
            capacity = Math.Min(buffer.Length, maxBuffer);
        }

        ThrowIfDisposed();
        ValueTask<int> readTask = stream.ReadAsync(buffer.AsMemory(length, capacity - length), cancellationToken);
        if (readTask.IsCompletedSuccessfully)
        {
            int syncRead = readTask.Result;
            ThrowIfDisposed();
            CompleteStreamRead(syncRead);
            pendingRead = default;
            return true;
        }

        if (readTask.IsCompleted)
        {
            int completedRead = readTask.GetAwaiter().GetResult();
            ThrowIfDisposed();
            CompleteStreamRead(completedRead);
            pendingRead = default;
            return true;
        }

        pendingRead = OperatingSystem.IsWindows() && stream.GetType() == typeof(FileStream)
            ? BridgePendingFileStreamReadAsync(readTask)
            : readTask;
        return false;
    }

    private static ValueTask<int> BridgePendingFileStreamReadAsync(ValueTask<int> pendingRead)
    {
        var stateMachine = new PooledReadBridgeStateMachine
        {
            State = -1,
            Builder = PoolingAsyncValueTaskMethodBuilder<int>.Create(),
            Awaiter = pendingRead.ConfigureAwait(false).GetAwaiter()
        };
        stateMachine.Builder.Start(ref stateMachine);
        return stateMachine.Builder.Task;
    }

    private struct CapturingReadAwaiter(ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter inner) : ICriticalNotifyCompletion
    {
        public readonly ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter Inner = inner;
        public Exception? Error;

        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public void UnsafeOnCompleted(Action continuation)
        {
            try
            {
                Inner.UnsafeOnCompleted(continuation);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                Error = ex;
            }
        }
    }

    private struct PooledReadBridgeStateMachine : IAsyncStateMachine
    {
        public int State;
        public PoolingAsyncValueTaskMethodBuilder<int> Builder;
        public ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter Awaiter;

        public void MoveNext()
        {
            int result;
            try
            {
                ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter;
                if (State != 0)
                {
                    awaiter = Awaiter;
                    if (!awaiter.IsCompleted)
                    {
                        State = 0;
                        var capturing = new CapturingReadAwaiter(awaiter);
                        Builder.AwaitUnsafeOnCompleted(ref capturing, ref this);
                        if (capturing.Error is { } regError && !Builder.Task.IsCompleted)
                        {
                            State = -2;
                            Awaiter = default;
                            Builder.SetException(regError);
                        }

                        return;
                    }

                    Awaiter = default;
                }
                else
                {
                    awaiter = Awaiter;
                    Awaiter = default;
                    State = -1;
                }

                result = awaiter.GetResult();
            }
            catch (Exception exception) when (exception is not StackOverflowException)
            {
                State = -2;
                Awaiter = default;
                Builder.SetException(exception);
                return;
            }

            State = -2;
            Builder.SetResult(result);
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private void CompleteStreamRead(int read)
    {
        if (read == 0)
        {
            EndOfStream = true;
            return;
        }

        BytesRead += read;
        if (options.MaxInputSize is not null)
            options.ValidateInputSize(BytesRead);
        length += read;

        // A file opened by the library and read to its end needs no further read to learn that it is finished.
        // A length of 0 is not trusted, because some virtual files report it while they still have content.
        if (ownedFile is { } file && file.Length is > 0 and var fileLength && file.Position >= fileLength)
            EndOfStream = true;
    }
}
