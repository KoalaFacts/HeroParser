using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser;

public sealed partial class CsvPipeSequenceReader
{
    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken)
    {
        bool handedOffToPending = false;
        try
        {
            while (true)
            {
                if (!HasBufferedRead)
                {
                    if (auxState is { AbandonedPendingRead: { } abandoned } cold)
                    {
                        if (abandoned.TryDrainOrGetActiveDrainTask(out Task? activeDrainTask))
                        {
                            cold.AbandonedPendingRead = null;
                        }
                        else if (activeDrainTask is not null)
                        {
                            Volatile.Write(ref lifecycleState, STATE_PENDING);
                            handedOffToPending = true;
                            return WaitForAbandonedDrainAndMoveNextAsync(activeDrainTask, cancellationToken);
                        }
                        else
                        {
                            throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                        }
                    }

                    if (!PipeAbandonedReadRegistry.TryDrainOrGetActiveDrainTask(reader, out Task? sharedDrainTask))
                    {
                        if (sharedDrainTask is not null)
                        {
                            Volatile.Write(ref lifecycleState, STATE_PENDING);
                            handedOffToPending = true;
                            return WaitForAbandonedDrainAndMoveNextAsync(sharedDrainTask, cancellationToken);
                        }

                        throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                    }

                    ValueTask<ReadResult> readTask = ReplayUnadvancedOrReadAsync(cancellationToken, out bool completedWithoutRead);
                    if (completedWithoutRead)
                    {
                        return ValueTask.FromResult(false);
                    }
                    if (!readTask.IsCompleted)
                    {
                        AuxState state = auxState ??= new AuxState();
                        PipePendingRead<CsvPipeSequenceReader> pending = state.PendingRead is { CanReuse: true } reusable
                            ? reusable
                            : (state.PendingRead = new PipePendingRead<CsvPipeSequenceReader>(this));
                        Volatile.Write(ref lifecycleState, STATE_PENDING);
                        handedOffToPending = true;
                        try
                        {
                            return pending.Start(
                                readTask.ConfigureAwait(false).GetAwaiter(),
                                cancellationToken);
                        }
                        catch
                        {
                            Volatile.Write(ref lifecycleState, STATE_IDLE);
                            throw;
                        }
                    }

                    ProcessReadResult(readTask.Result, cancellationToken);
                    if (!HasBufferedRead)
                    {
                        continue;
                    }
                }

                if (TryProcessBuffered(out bool hasRow))
                {
                    return ValueTask.FromResult(hasRow);
                }
            }
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (ex is CsvException or IOException)
            {
                SuppressCleanupFailure = true;
            }

            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            if (!handedOffToPending)
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }
    }

    private async ValueTask<bool> WaitForAbandonedDrainAndMoveNextAsync(Task activeDrainTask, CancellationToken cancellationToken)
    {
        try
        {
            await activeDrainTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (auxState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
            {
                cold.AbandonedPendingRead = null;
            }
        }
        catch
        {
            Volatile.Write(ref lifecycleState, STATE_IDLE);
            throw;
        }

        Volatile.Write(ref lifecycleState, STATE_ACTIVE);
        return await MoveNextSlow(cancellationToken).ConfigureAwait(false);
    }

    private struct MoveNextSlowScope(CsvPipeSequenceReader owner, CancellationToken cancellationToken) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSlowCore(cancellationToken);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
    {
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.SetException(oce);
        return builder.Task;
    }

    private void ProcessReadResult(ReadResult result, CancellationToken cancellationToken)
    {
        ReadOnlySequence<byte> prevTrusted = RetainedTrustedTail ? bufferedData : default;
        RetainedTrustedTail = false;
        bufferedData = default;
        bufferedFirstMemory = default;

        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel this read even when the caller's token is not canceled.
            // Leave buffered bytes both unconsumed and unexamined. Otherwise a caller
            // that catches cancellation cannot resume until the writer appends more data.
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        long totalSeen = 0;
        if (options.MaxInputSize is { } maxInputSize)
        {
            totalSeen = totalBytesTracked + result.Buffer.Length;
            if (totalSeen > maxInputSize)
            {
                ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
                options.ValidateInputSize(totalSeen);
            }
        }

        ReadOnlySequence<byte> readBuffer = result.Buffer;

        bool bomHandled = BomProcessed;
        if (!Csv.TryProcessUtf8Bom(ref readBuffer, result.IsCompleted, ref bomHandled))
        {
            AdvanceOrRetainUnadvancedRead(readBuffer.Start, readBuffer.End);
            return;
        }

        BomProcessed = bomHandled;
        if (options.MaxInputSize.HasValue)
        {
            totalBytesTracked = totalSeen;
        }

        bool isTrusted = new PipeBufferWindow(readBuffer).IsTrustedMemory(prevTrusted);
        BufferedIsTrustedMemory = isTrusted;
        bufferedData = readBuffer;
        bufferedFirstMemory = isTrusted ? readBuffer.First : default;
        BufferedIsCompleted = result.IsCompleted;
        HasBufferedRead = true;
    }

    private bool TryProcessBuffered(out bool hasRow)
    {
        while (true)
        {
            ReadOnlySequence<byte> buffer = bufferedData;

            if (buffer.IsSingleSegment)
            {
                if (cursor is not null)
                {
                    // Scan-ahead: hand out the pending batch first, then advance the cursor over the
                    // buffered segment. The buffer is never re-sliced while batch rows are pending.
                    if (cursor.TryTake(out var batchRow))
                    {
                        if (EmitBatchRow(batchRow))
                        {
                            hasRow = true;
                            return true;
                        }

                        continue;
                    }

                    ReadOnlySpan<byte> window = buffer.FirstSpan;
                    switch (cursor.Advance(window, ref windowConsumed, window.Length, BufferedIsCompleted, ref sourceLineNumber))
                    {
                        case CsvBatchStep.Continue:
                            continue;

                        case CsvBatchStep.RefillNeeded:
                            // A partial row (or nothing) remains: give the consumed prefix back to the pipe and
                            // read more; the partial row is re-scanned from its start with the next buffer.
                            int unconsumedLength = window.Length - windowConsumed;
                            if (cursor.RewoundTrailingCr)
                            {
                                unconsumedLength--;
                            }

                            Csv.EnsureRowSize(unconsumedLength, options.MaxRowSize);
                            SequencePosition consumedPosition = buffer.GetPosition(windowConsumed);
                            scannedTailLength = window.Length - windowConsumed;
                            windowConsumed = 0;
                            ReleaseBufferedRead(consumedPosition);
                            hasRow = false;
                            return false;

                        case CsvBatchStep.EndOfInput:
                            windowConsumed = 0;
                            ReleaseBufferedRead(buffer.End);
                            hasRow = false;
                            return true;

                        case CsvBatchStep.ParsePerRow:
                        default:
                            // The per-row parser below takes the row at the current offset.
                            buffer = buffer.Slice(windowConsumed);
                            bufferedData = buffer;
                            if (BufferedIsTrustedMemory)
                            {
                                bufferedFirstMemory = bufferedFirstMemory[windowConsumed..];
                            }

                            windowConsumed = 0;
                            break;
                    }
                }

                ReadOnlySpan<byte> span = buffer.FirstSpan;
                if (span.IsEmpty)
                {
                    bool isCompleted = BufferedIsCompleted;
                    ReleaseBufferedRead(buffer.Start);
                    if (!isCompleted)
                    {
                        hasRow = false;
                        return false;
                    }

                    hasRow = false;
                    return true;
                }

                int rowSourceLineNumber = TrackLineNumbers ? sourceLineNumber : 0;
                CsvRowParseResult parseResult;
                try
                {
                    var rowParser = new CsvRowParser(options);
                    parseResult = TrackLineNumbers
                        ? rowParser.ParseRow<byte, TrackLineNumbers>(span, columnEndsBuffer)
                        : rowParser.ParseRow<byte, NoTrackLineNumbers>(span, columnEndsBuffer);
                }
                catch (CsvException ex) when (!BufferedIsCompleted && ex.QuoteStartPosition.HasValue)
                {
                    Csv.EnsureRowSize(buffer.Length, options.MaxRowSize);
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                if (parseResult.CharsConsumed == 0)
                {
                    bool isCompleted = BufferedIsCompleted;
                    ReleaseBufferedRead(buffer.Start);
                    if (!isCompleted)
                    {
                        hasRow = false;
                        return false;
                    }

                    hasRow = false;
                    return true;
                }

                Csv.EnsureRowSize(parseResult.RowLength, options.MaxRowSize);
                if (options.CommentCharacter is not null &&
                    parseResult.RowLength == 0 &&
                    parseResult.CharsConsumed > 0 &&
                    !BufferedIsCompleted &&
                    !Csv.IsLineTerminated(span, parseResult.CharsConsumed))
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                if (parseResult.RowLength == span.Length && !BufferedIsCompleted)
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                // The row closed on a CR that is the buffer's last byte: its LF may arrive with the next
                // read, and closing now would turn that LF into a phantom blank line. Read more first.
                if (!BufferedIsCompleted && parseResult.CharsConsumed == span.Length && parseResult.CharsConsumed > parseResult.RowLength && span[^1] == (byte)'\r')
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                currentRowData = bufferedData.Slice(0, parseResult.RowLength);
                bufferedData = buffer.Slice(parseResult.CharsConsumed);
                if (BufferedIsTrustedMemory)
                {
                    bufferedFirstMemory = bufferedFirstMemory[parseResult.CharsConsumed..];
                }

                if (TrackLineNumbers)
                {
                    // Count the consumed record as a whole: the last data byte can be an
                    // escaped CR followed by its LF terminator (one physical CRLF).
                    sourceLineNumber += Csv.CountNewlines(buffer.Slice(0, parseResult.CharsConsumed));
                }

                if (parseResult.RowLength == 0)
                {
                    continue;
                }

                Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
                rowNumber++;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    continue;
                }

                currentBatchRow = new CsvBatchRow(0, 0, parseResult.ColumnCount, 0, 0);
                currentRowNumber = rowNumber;
                currentSourceLineNumber = TrackLineNumbers ? rowSourceLineNumber : rowNumber;
                HasCurrent = true;
                hasRow = true;
                return true;
            }

            // A refill leaves the partial row of the previous window as the first segment. It was scanned already and
            // holds no complete row, so it goes straight to the per-row parser.
            bool firstSegmentIsScannedTail = bufferedFirstMemory.Length <= scannedTailLength;
            scannedTailLength = 0;
            if (cursor is not null && BufferedIsTrustedMemory && !firstSegmentIsScannedTail)
            {
                // Several segments (a Pipe, a network body): batch the rows that lie wholly inside the first
                // segment, and leave only the row that crosses its end to the per-row parser below.
                if (cursor.TryTake(out var batchRow))
                {
                    if (EmitBatchRow(batchRow))
                    {
                        hasRow = true;
                        return true;
                    }

                    continue;
                }

                ReadOnlySpan<byte> segment = bufferedFirstMemory.Span;
                if (cursor.Advance(segment, ref windowConsumed, segment.Length, endOfStream: false, ref sourceLineNumber) == CsvBatchStep.Continue)
                {
                    continue;
                }

                bool segmentDrained = windowConsumed > 0 && windowConsumed == segment.Length;
                buffer = buffer.Slice(windowConsumed);
                bufferedData = buffer;
                bufferedFirstMemory = buffer.First;
                windowConsumed = 0;
                if (segmentDrained)
                {
                    continue;
                }
            }

            bool pendingTerminalCr;
            while (true)
            {
                // Preserve the pre-scan view so line tracking can count the entire
                // consumed record, including the terminator, across segment boundaries.
                ReadOnlySequence<byte> rowStartBuffer = buffer;
                ReadOnlySequence<byte> rowData;
                int columnCount;
                int newlineCount;

                if (options.CommentCharacter is null)
                {
                    if (!Csv.TryReadRow(
                        ref buffer,
                        options,
                        quote,
                        escape,
                        EnableQuotes,
                        columnEndsBuffer,
                        BufferedIsCompleted,
                        out rowData,
                        out columnCount,
                        out newlineCount,
                        out pendingTerminalCr))
                    {
                        break;
                    }

                    if (TrackLineNumbers && escape.HasValue)
                    {
                        // TryReadRow skips escaped CR/LF while scanning. Count all consumed
                        // bytes together so an escaped CR plus terminating LF is counted once.
                        newlineCount = Csv.CountNewlines(rowStartBuffer.Slice(
                            0, rowStartBuffer.Length - buffer.Length));
                    }
                }
                else
                {
                    if (!Csv.TryReadRow(ref buffer, quote, escape, EnableQuotes,
                        (byte)options.CommentCharacter.Value, BufferedIsCompleted, out rowData, out pendingTerminalCr))
                    {
                        break;
                    }

                    columnCount = Csv.ParsePipeSequenceRow(
                        rowData,
                        options,
                        rowNumber < int.MaxValue ? rowNumber + 1 : int.MaxValue,
                        quote,
                        escape,
                        columnEndsBuffer);
                    // Comments and ordinary rows both count actual physical newlines,
                    // including any CRLF crossing from field data into the terminator.
                    newlineCount = TrackLineNumbers
                        ? Csv.CountNewlines(rowStartBuffer.Slice(0, rowStartBuffer.Length - buffer.Length))
                        : 0;
                }

                Csv.EnsureRowSize(rowData.Length, options.MaxRowSize);

                int rowSourceLineNumber = TrackLineNumbers ? sourceLineNumber : 0;
                if (TrackLineNumbers)
                {
                    sourceLineNumber += newlineCount;
                }

                if (columnCount == 0)
                {
                    continue;
                }

                Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
                rowNumber++;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    continue;
                }

                currentRowData = rowData;
                currentBatchRow = new CsvBatchRow(0, 0, columnCount, 0, 0);
                currentRowNumber = rowNumber;
                currentSourceLineNumber = TrackLineNumbers ? rowSourceLineNumber : rowNumber;
                HasCurrent = true;
                bufferedData = buffer;
                bufferedFirstMemory = BufferedIsTrustedMemory ? buffer.First : default;
                if (cursor is not null && !bufferedFirstMemory.IsEmpty)
                {
                    // The boundary row above ended inside this segment. Pre-scan the rest of the segment into
                    // the cursor now so the next MoveNextAsync calls are served by the batch fast path instead
                    // of re-entering the slow per-row path once more for this window.
                    ReadOnlySpan<byte> remaining = bufferedFirstMemory.Span;
                    windowConsumed = 0;
                    _ = cursor.Advance(remaining, ref windowConsumed, remaining.Length, BufferedIsCompleted && buffer.IsSingleSegment, ref sourceLineNumber);
                }
                hasRow = true;
                return true;
            }

            if (!BufferedIsCompleted)
            {
                long unconsumedRowBytes = pendingTerminalCr ? buffer.Length - 1 : buffer.Length;
                Csv.EnsureRowSize(unconsumedRowBytes, options.MaxRowSize);

                ReleaseBufferedRead(buffer.Start);
                hasRow = false;
                return false;
            }

            if (buffer.Length > 0)
            {
                Csv.EnsureRowSize(buffer.Length, options.MaxRowSize);

                int rowSourceLineNumber = TrackLineNumbers ? sourceLineNumber : 0;
                if (TrackLineNumbers)
                {
                    sourceLineNumber += Csv.CountNewlines(buffer);
                }

                int columnCount = Csv.ParsePipeSequenceRow(
                    buffer,
                    options,
                    rowNumber < int.MaxValue ? rowNumber + 1 : int.MaxValue,
                    quote,
                    escape,
                    columnEndsBuffer);
                if (columnCount == 0)
                {
                    ReleaseBufferedRead(buffer.End);
                    hasRow = false;
                    return true;
                }

                Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
                rowNumber++;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    ReleaseBufferedRead(buffer.End);
                    hasRow = false;
                    return true;
                }

                currentRowData = buffer;
                currentBatchRow = new CsvBatchRow(0, 0, columnCount, 0, 0);
                currentRowNumber = rowNumber;
                currentSourceLineNumber = TrackLineNumbers ? rowSourceLineNumber : rowNumber;
                HasCurrent = true;
                bufferedData = buffer.Slice(buffer.Length);
                bufferedFirstMemory = default;
                hasRow = true;
                return true;
            }

            ReleaseBufferedRead(buffer.Start);
            hasRow = false;
            return true;
        }
    }

    PipeReader IPipePendingReadHost.PipeReader => reader;
    bool IPipePendingReadHost.HasCompletedPipeReader => PipeCompleted;
    void IPipePendingReadHost.OnPendingReadAwaitingGetResult() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
    void IPipePendingReadHost.OnPendingReadCompleted() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_IDLE, STATE_AWAITING_GET_RESULT);
    void IPipePendingReadHost.OnPendingReadFaulted(Exception exception)
    {
        if (exception is CsvException or IOException)
        {
            SuppressCleanupFailure = true;
        }
    }

    void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
    {
        if (keepForDeferredDrain)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.AbandonedPendingRead = cold.PendingRead ?? cold.AbandonedPendingRead;
            cold.PendingRead = null;
        }
        else if (auxState is not null)
        {
            auxState.AbandonedPendingRead = null;
            auxState.PendingRead = null;
        }
    }

    private void DrainAbandonedPendingReadIfCompleted()
    {
        if (auxState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
        {
            cold.AbandonedPendingRead = null;
        }

        PipeAbandonedReadRegistry.DrainCompleted(reader, auxState?.AbandonedPendingRead);
    }

    void IPipePendingReadHost.OnPendingReadAborted(bool preserveRowResult, bool pendingResult)
    {
        if (preserveRowResult)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.HasDeferredResult = true;
            cold.DeferredResult = pendingResult;
            cold.DeferredFromBatch = CurrentFromBatch;
        }
        else if (auxState is not null)
        {
            auxState.HasDeferredResult = false;
            auxState.DeferredResult = false;
            auxState.DeferredFromBatch = false;
        }

        HasCurrent = false;
        CurrentFromBatch = false;
    }

    void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken)
        => ProcessReadResult(result, cancellationToken);

    bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow)
    {
        if (HasBufferedRead)
        {
            return TryProcessBuffered(out hasRow);
        }

        hasRow = false;
        return false;
    }
}
