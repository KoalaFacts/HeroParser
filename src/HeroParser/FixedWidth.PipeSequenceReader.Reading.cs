using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed partial class FixedWidthPipeSequenceReader
{
    internal ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        if (lastMoveNextAbortedForRetry)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, false);
        }

        int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
        if (prevLifecycle == STATE_DISPOSED)
        {
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader)));
        }

        if (prevLifecycle != STATE_IDLE)
        {
            return ValueTask.FromException<bool>(
                new NotSupportedException($"Concurrent MoveNextAsync calls on {nameof(FixedWidthPipeSequenceReader)} are not supported."));
        }

        bool handedOffToSlow = false;
        try
        {
            // Current is invalid after any MoveNextAsync attempt, even one canceled
            // before a new PipeReader read. Buffered bytes remain available to retry.
            HasCurrent = false;
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<bool>(cancellationToken);
            }

            if (!Completed && SuppressCleanupFailure)
            {
                SuppressCleanupFailure = false;
            }

            if (auxState is { HasDeferredResult: true } cold)
            {
                cold.HasDeferredResult = false;
                if (cold.DeferredResult)
                {
                    HasCurrent = true;
                    return ValueTask.FromResult(true);
                }

                Completed = true;
                return ValueTask.FromResult(false);
            }

            if (Completed)
            {
                return ValueTask.FromResult(false);
            }

            bool releaseBufferedFirst = false;
            if (CanUseBufferedFastPath())
            {
                try
                {
                    if (TryAdvanceBuffered(cancellationToken, allowRelease: false, out bool hasMore))
                    {
                        return ValueTask.FromResult(hasMore);
                    }

                    releaseBufferedFirst = true;
                }
                catch (OperationCanceledException oce)
                {
                    return FromCanceledException(oce);
                }
                catch (FixedWidthException ex)
                {
                    SuppressCleanupFailure = true;
                    return ValueTask.FromException<bool>(ex);
                }
            }

            handedOffToSlow = true;
            return MoveNextSlow(cancellationToken, releaseBufferedFirst);
        }
        finally
        {
            if (!handedOffToSlow)
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }
    }

    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken, bool releaseBufferedFirst = false)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken, releaseBufferedFirst);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken, bool releaseBufferedFirst)
    {
        bool handedOffToPending = false;
        try
        {
            if (releaseBufferedFirst && HasBufferedRead)
            {
                bool wasCompleted = BufferedIsCompleted;
                ReleaseBufferedRead(bufferedData.Start, bufferedData.Length, markCompleted: wasCompleted);
                if (wasCompleted)
                {
                    Completed = true;
                    return ValueTask.FromResult(false);
                }
            }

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
                            Volatile.Write(ref lastMoveNextAbortedForRetry, true);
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

                        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
                        throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                    }

                    ValueTask<ReadResult> readTask = ReplayUnadvancedOrReadAsync(cancellationToken, out bool completedWithoutRead);
                    if (completedWithoutRead)
                    {
                        Completed = true;
                        return ValueTask.FromResult(false);
                    }
                    if (!readTask.IsCompleted)
                    {
                        AuxState state = auxState ??= new AuxState();
                        PipePendingRead<FixedWidthPipeSequenceReader> pending = state.PendingRead is { CanReuse: true } reusable
                            ? reusable
                            : (state.PendingRead = new PipePendingRead<FixedWidthPipeSequenceReader>(this));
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

                if (TryAdvanceBuffered(cancellationToken, allowRelease: true, out bool hasMore))
                {
                    return ValueTask.FromResult(hasMore);
                }
            }
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (ex is FixedWidthException or IOException)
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

    private struct MoveNextSlowScope(
        FixedWidthPipeSequenceReader owner,
        CancellationToken cancellationToken,
        bool releaseBufferedFirst) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSlowCore(cancellationToken, releaseBufferedFirst);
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

        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel a read without canceling the caller's token.
            // Keep any buffered data unconsumed and unexamined so a retry can resume.
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var originalBuffer = result.Buffer;
        long newBytes = originalBuffer.Length - previousUnreadBytes;
        if (newBytes > 0)
        {
            totalBytesRead += newBytes;
            if (options.MaxInputSize.HasValue && totalBytesRead > options.MaxInputSize.Value)
            {
                ReleaseOrRetainUnadvancedRead(originalBuffer.Start);
            }

            options.ValidateInputSize(totalBytesRead);
        }

        var buffer = originalBuffer;
        if (auxState is { Bom: not null, BomChecked: false } state)
        {
            bool finishedCustomCheck = TryProcessNonUtf8Bom(
                ref buffer,
                result.IsCompleted,
                state,
                out bool customBomMatched);
            if (!finishedCustomCheck)
            {
                previousUnreadBytes = buffer.Length;
                AdvanceOrRetainUnadvancedRead(buffer.Start, buffer.End);
                return;
            }

            if (customBomMatched)
            {
                BomProcessed = true;
            }
        }

        if (!BomProcessed)
        {
            bool bomHandled = BomProcessed;
            bool processResult = FixedWidth.TryProcessUtf8Bom(ref buffer, result.IsCompleted, ref bomHandled, out bool bomDetected);
            BomProcessed = bomHandled;
            if (!processResult)
            {
                previousUnreadBytes = buffer.Length;
                AdvanceOrRetainUnadvancedRead(buffer.Start, buffer.End);
                return;
            }

            if (bomDetected)
            {
                Utf8BomDetected = true;
            }
        }

        bufferedData = buffer;
        BufferedIsCompleted = result.IsCompleted;
        BufferedIsTrustedMemory = new PipeBufferWindow(buffer).IsTrustedMemory(prevTrusted);
        HasBufferedRead = true;
    }

    PipeReader IPipePendingReadHost.PipeReader => reader;
    bool IPipePendingReadHost.HasCompletedPipeReader => PipeCompleted;
    void IPipePendingReadHost.OnPendingReadAwaitingGetResult() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
    void IPipePendingReadHost.OnPendingReadCompleted() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_IDLE, STATE_AWAITING_GET_RESULT);
    void IPipePendingReadHost.OnPendingReadFaulted(Exception exception)
    {
        if (exception is FixedWidthException or IOException)
        {
            SuppressCleanupFailure = true;
        }
    }

    void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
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

    internal bool ConsumeLastMoveNextWasRetryable()
    {
        bool retryable = Volatile.Read(ref lastMoveNextAbortedForRetry);
        if (retryable)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, false);
        }

        return retryable;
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
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        if (preserveRowResult)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.HasDeferredResult = true;
            cold.DeferredResult = pendingResult;
            if (!pendingResult)
            {
                currentRowData = default;
            }
        }
        else
        {
            if (auxState is not null)
            {
                auxState.HasDeferredResult = false;
                auxState.DeferredResult = false;
            }

            currentRowData = default;
        }

        HasCurrent = false;
    }

    void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken)
        => ProcessReadResult(result, cancellationToken);

    bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow)
    {
        if (HasBufferedRead)
        {
            return TryAdvanceBuffered(cancellationToken, allowRelease: true, out hasRow);
        }

        hasRow = false;
        return false;
    }

    private bool TryAdvanceBuffered(CancellationToken cancellationToken, bool allowRelease, out bool hasMore)
    {
        var unreadBuffer = bufferedData;
        if (options.RecordLength is { } recordLength)
        {
            while (FixedWidth.TryReadPipeFixedLengthRecord(ref unreadBuffer, recordLength, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (remainingSkipRows > 0 || PendingHeaderRow)
                {
                    if (remainingSkipRows > 0)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        if (TrackSourceLineNumbers)
                        {
                            bool endedWithCr = PreviousRecordEndedWithCr;
                            sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                            PreviousRecordEndedWithCr = endedWithCr;
                        }

                        remainingSkipRows--;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        if (TrackSourceLineNumbers)
                        {
                            bool endedWithCr = PreviousRecordEndedWithCr;
                            sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                            PreviousRecordEndedWithCr = endedWithCr;
                        }

                        PendingHeaderRow = false;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    int rowStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;
                    if (TrackSourceLineNumbers)
                    {
                        bool endedWithCr = PreviousRecordEndedWithCr;
                        sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                        PreviousRecordEndedWithCr = endedWithCr;
                    }

                    PendingHeaderRow = false;
                    currentRowData = rowData;
                    currentRecordNumber = 0;
                    currentSourceLineNumber = rowStartLine;
                    HasCurrent = true;
                    bufferedData = unreadBuffer;
                    hasMore = true;
                    return true;
                }

                FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                recordCount++;

                int recordStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;
                if (TrackSourceLineNumbers)
                {
                    bool endedWithCr = PreviousRecordEndedWithCr;
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                    PreviousRecordEndedWithCr = endedWithCr;
                }

                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = recordStartLine;
                HasCurrent = true;
                bufferedData = unreadBuffer;
                hasMore = true;
                return true;
            }

            if (BufferedIsCompleted && unreadBuffer.Length > 0 && remainingSkipRows <= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (PendingHeaderRow)
                {
                    ReadOnlySequence<byte> partialHeader = unreadBuffer;
                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(partialHeader);
                        PendingHeaderRow = false;
                        unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                        bufferedData = unreadBuffer;
                    }
                    else
                    {
                        PendingHeaderRow = false;
                        unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                        currentRowData = partialHeader;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = TrackSourceLineNumbers ? sourceLineNumber : 0;
                        HasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }
                }
                else
                {
                    FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                    FixedWidth.ThrowInvalidPipeRecordLength(
                        recordLength,
                        unreadBuffer.Length,
                        recordCount < int.MaxValue ? recordCount + 1 : int.MaxValue,
                        sourceLineNumber,
                        TrackSourceLineNumbers);
                }
            }
        }
        else
        {
            while (FixedWidth.TryReadPipeLineRecord(ref unreadBuffer, BufferedIsCompleted, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rowStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;

                if (remainingSkipRows > 0)
                {
                    ValidateDiscardedRowIfNeeded(rowData);
                    remainingSkipRows--;
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (PendingHeaderRow)
                {
                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        PendingHeaderRow = false;
                        if (TrackSourceLineNumbers)
                        {
                            sourceLineNumber++;
                        }

                        bufferedData = unreadBuffer;
                        continue;
                    }

                    PendingHeaderRow = false;
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    currentRowData = rowData;
                    currentRecordNumber = 0;
                    currentSourceLineNumber = rowStartLine;
                    HasCurrent = true;
                    bufferedData = unreadBuffer;
                    hasMore = true;
                    return true;
                }

                if (rowData.Length == 0 && options.SkipEmptyLines)
                {
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (options.CommentCharacter is { } commentChar &&
                    StartsWithComment(rowData, commentChar))
                {
                    ValidateDiscardedRowIfNeeded(rowData);
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                recordCount++;
                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = rowStartLine;
                HasCurrent = true;
                bufferedData = unreadBuffer;

                if (TrackSourceLineNumbers)
                {
                    sourceLineNumber++;
                }

                hasMore = true;
                return true;
            }
        }

        if (!allowRelease)
        {
            bufferedData = unreadBuffer;
            hasMore = false;
            return false;
        }

        if (!BufferedIsCompleted)
        {
            ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length);
            hasMore = false;
            return false;
        }

        ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length, markCompleted: true);
        Completed = true;
        hasMore = false;
        return true;
    }

    private bool CanUseBufferedFastPath()
    {
        if (!HasBufferedRead || !BufferedIsTrustedMemory)
        {
            return false;
        }

        bool switchedToUtf8Bom = Utf8BomDetected && !ConfiguredHasUtf8Preamble;
        if (auxState is { DecodeCommentFallback: true } && !switchedToUtf8Bom)
        {
            return false;
        }

        if (auxState is not { ValidateDiscardedRows: true })
        {
            return true;
        }

        return remainingSkipRows == 0 && (!PendingHeaderRow || CaptureHeaderRow);
    }
}
