using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace HeroParser.JsonLines.Reading;

internal readonly partial struct JsonlPipeLineReader
{
    internal sealed partial class LineEnumerator
    {
        private TakeBufferedResult TryTakeBufferedLine(out JsonlLine nextLine, out SequencePosition oversizedNextStart)
        {
            var candidate = bufferedData;
            if (TryReadLine(ref candidate, out ReadOnlySequence<byte> lineSeq))
            {
                if (lineSeq.Length > options.MaxLineSizeBytes)
                {
                    nextLine = default;
                    oversizedNextStart = candidate.Start;
                    return TakeBufferedResult.OversizedTerminated;
                }

                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(lineSeq, bufferedIsTrustedMemory, stripUtf8Bom: !FirstLineEmitted, ref rentedLineBuffer);
                FirstLineEmitted = true;
                bufferedData = candidate;
                lineNumber++;
                nextLine = new JsonlLine(utf8, lineNumber);
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            if (bufferedIsCompleted && !bufferedData.IsEmpty && bufferedData.Length <= options.MaxLineSizeBytes)
            {
                nextLine = TakeTrailingCompletedLine();
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            nextLine = default;
            oversizedNextStart = default;
            return TakeBufferedResult.IncompleteOrEof;
        }

        private JsonlLine TakeTrailingCompletedLine()
        {
            ReadOnlyMemory<byte> utf8 = BorrowLineMemory(bufferedData, bufferedIsTrustedMemory, stripUtf8Bom: !FirstLineEmitted, ref rentedLineBuffer);
            FirstLineEmitted = true;
            // Keep hasBufferedRead true until the next MoveNextAsync or DisposeAsync so the borrowed pipe segment stays valid.
            bufferedData = bufferedData.Slice(bufferedData.Length);
            lineNumber++;
            return new JsonlLine(utf8, lineNumber);
        }

        private BufferedStep TryAdvanceBuffered(out JsonlLine nextLine, bool skipSingleSegmentScan = false)
        {
            if (skipSingleSegmentScan)
            {
                if (bufferedIsCompleted && !bufferedData.IsEmpty && bufferedData.Length <= options.MaxLineSizeBytes)
                {
                    nextLine = TakeTrailingCompletedLine();
                    return BufferedStep.Produced;
                }

                return CompleteBufferedStep(TakeBufferedResult.IncompleteOrEof, default, out nextLine);
            }

            TakeBufferedResult takeResult = TryTakeBufferedLine(out nextLine, out SequencePosition oversizedNextStart);
            if (takeResult == TakeBufferedResult.Produced)
            {
                return BufferedStep.Produced;
            }

            return CompleteBufferedStep(takeResult, oversizedNextStart, out nextLine);
        }

        private BufferedStep CompleteBufferedStep(
            TakeBufferedResult takeResult,
            SequencePosition oversizedNextStart,
            out JsonlLine nextLine)
        {
            if (takeResult == TakeBufferedResult.OversizedTerminated)
            {
                Completed = true;
                ReleaseBufferedReadSuppressingErrors(oversizedNextStart, bufferedData.End);
                throw new JsonlException(
                    JsonlErrorCode.LineTooLong,
                    string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                    lineNumber + 1);
            }

            if (bufferedIsCompleted)
            {
                if (!bufferedData.IsEmpty)
                {
                    Completed = true;
                    ReleaseBufferedReadSuppressingErrors(bufferedData.End, bufferedData.End);
                    throw new JsonlException(
                        JsonlErrorCode.LineTooLong,
                        string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                        lineNumber + 1);
                }

                ReleaseBufferedRead(bufferedData.End, bufferedData.End, markCompleted: true);
                Completed = true;
                nextLine = default;
                return BufferedStep.Completed;
            }

            // A CR at the limit may be the first half of a split CRLF delimiter.
            // Keep that one byte until LF arrives; completed lines still enforce the limit.
            bool pendingCrLf = bufferedData.Length == (long)options.MaxLineSizeBytes + 1 &&
                TryGetLastByte(bufferedData, out byte lastByte) && lastByte == CR;
            if (bufferedData.Length > options.MaxLineSizeBytes && !pendingCrLf)
            {
                Completed = true;
                ReleaseBufferedReadSuppressingErrors(bufferedData.Start, bufferedData.End);
                throw new JsonlException(
                    JsonlErrorCode.LineTooLong,
                    string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                    lineNumber + 1);
            }

            ReleaseBufferedRead(bufferedData.Start, bufferedData.End);
            nextLine = default;
            return BufferedStep.NeedMoreData;
        }

        private ValueTask<ReadResult> ReplayUnadvancedOrReadAsync(out bool completedWithoutRead)
        {
            if (asyncState is not { HasUnadvancedRead: true } unadvanced)
            {
                completedWithoutRead = false;
                return reader.ReadAsync(cancellationToken);
            }

            return PipeAbandonedReadRegistry.ReplayUnadvancedOrReadAsync(
                reader,
                ref unadvanced.HasUnadvancedRead,
                ref unadvanced.UnadvancedConsumed,
                ref unadvanced.UnadvancedExamined,
                ref unadvanced.UnadvancedWasCompleted,
                cancellationToken,
                out completedWithoutRead,
                unadvanced);
        }

        private void ReleaseOrRetainUnadvancedRead(SequencePosition position)
        {
            try
            {
                reader.AdvanceTo(position, position);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                ColdAsyncState cold = asyncState ??= new ColdAsyncState();
                cold.HasUnadvancedRead = true;
                cold.UnadvancedConsumed = position;
                cold.UnadvancedExamined = position;
                cold.UnadvancedWasCompleted = false;
            }
        }

        private void ReleaseBufferedReadSuppressingErrors(SequencePosition consumed, SequencePosition examined)
        {
            try
            {
                ReleaseBufferedRead(consumed, examined);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Preserve the primary LineTooLong failure; ReleaseBufferedRead has already retained unadvanced positions.
            }
        }

        private void ReleaseBufferedRead(SequencePosition consumed, SequencePosition examined, bool markCompleted = false)
        {
            if (!hasBufferedRead)
            {
                return;
            }

            ReadOnlySequence<byte> nextRetained = !consumed.Equals(examined)
                && bufferedIsTrustedMemory
                && consumed.GetObject() is ReadOnlySequenceSegment<byte> consumedSeg
                && examined.GetObject() is ReadOnlySequenceSegment<byte> examinedSeg
                ? new ReadOnlySequence<byte>(consumedSeg, consumed.GetInteger(), examinedSeg, examined.GetInteger())
                : default;
            bool retainTrusted = nextRetained.Start.GetObject() is not null;

            hasBufferedRead = false;
            bufferedIsTrustedMemory = false;
            bufferedIsCompleted = false;
            RetainedTrustedTail = retainTrusted;
            bufferedData = nextRetained;
            try
            {
                reader.AdvanceTo(consumed, examined);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                RetainedTrustedTail = false;
                bufferedData = default;
                if (!markCompleted
                    && (PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(consumed)
                        || PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(examined)))
                {
                    throw;
                }

                ColdAsyncState cold = asyncState ??= new ColdAsyncState();
                cold.HasUnadvancedRead = true;
                cold.UnadvancedConsumed = consumed;
                cold.UnadvancedExamined = examined;
                cold.UnadvancedWasCompleted = markCompleted;
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            var scope = new DisposeScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
            return scope.Result;
        }

        private static int TryTransitionToDisposed(ref int lifecycleState)
        {
            while (true)
            {
                int state = Volatile.Read(ref lifecycleState);
                if (state is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
                {
                    return state;
                }

                if (Interlocked.CompareExchange(ref lifecycleState, STATE_DISPOSED, state) == state)
                {
                    return state;
                }
            }
        }

        private ValueTask DisposeCore()
        {
            int prevLifecycle = TryTransitionToDisposed(ref lifecycleState);
            if (prevLifecycle == STATE_DISPOSED)
            {
                DrainAbandonedPendingReadIfCompleted();
                ExceptionDispatchInfo? repeatReleaseFailure = null;
                Task? pendingUnadvancedRelease = null;
                if (asyncState is { HasUnadvancedRead: true } repeatUnadvanced)
                {
                    SequencePosition consumed = repeatUnadvanced.UnadvancedConsumed;
                    bool wasCompleted = repeatUnadvanced.UnadvancedWasCompleted;
                    repeatUnadvanced.HasUnadvancedRead = false;
                    repeatUnadvanced.UnadvancedConsumed = default;
                    repeatUnadvanced.UnadvancedExamined = default;
                    repeatUnadvanced.UnadvancedWasCompleted = false;
                    if (!PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted, out Exception? repeatReleaseError, repeatUnadvanced, out pendingUnadvancedRelease))
                    {
                        repeatUnadvanced.RestoreUnadvancedRead(consumed, consumed, wasCompleted);
                        if (!SuppressCleanupFailure && repeatReleaseError is not null)
                        {
                            repeatReleaseFailure = ExceptionDispatchInfo.Capture(repeatReleaseError);
                        }
                    }
                }

                _ = PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, asyncState?.AbandonedPendingRead, out Task? inFlightDrainTask);
                if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, inFlightDrainTask) is { } combinedDrainTask)
                {
                    return WaitForActiveDrainOnDisposeAsync(this, combinedDrainTask, repeatReleaseFailure);
                }

                if (repeatReleaseFailure is not null)
                {
                    if (repeatReleaseFailure.SourceException is OperationCanceledException oce)
                    {
                        var cancelBuilder = AsyncValueTaskMethodBuilder.Create();
                        cancelBuilder.SetException(oce);
                        return cancelBuilder.Task;
                    }

                    return ValueTask.FromException(repeatReleaseFailure.SourceException);
                }

                return default;
            }

            if (prevLifecycle is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
            {
                return ValueTask.FromException(
                    new NotSupportedException("Cannot dispose an async enumerator while MoveNextAsync is still in progress."));
            }

            Completed = true;
            RetainedTrustedTail = false;
            if (asyncState is { } cold)
            {
                cold.HasDeferredResult = false;
                cold.DeferredResult = false;
                cold.DeferredLine = default;
            }
            Current = default;

            bool handedOff = false;
            ExceptionDispatchInfo? releaseFailure = null;
            try
            {
                DrainAbandonedPendingReadIfCompleted();
                Task? pendingUnadvancedRelease = null;
                if (hasBufferedRead)
                {
                    try
                    {
                        ReleaseBufferedRead(bufferedData.Start, bufferedData.Start);
                    }
                    catch (Exception ex) when (ex is not StackOverflowException)
                    {
                        if (!SuppressCleanupFailure)
                        {
                            releaseFailure = ExceptionDispatchInfo.Capture(ex);
                        }
                    }
                }
                else if (asyncState is { HasUnadvancedRead: true } unadvanced)
                {
                    SequencePosition consumed = unadvanced.UnadvancedConsumed;
                    bool wasCompleted = unadvanced.UnadvancedWasCompleted;
                    unadvanced.HasUnadvancedRead = false;
                    unadvanced.UnadvancedConsumed = default;
                    unadvanced.UnadvancedExamined = default;
                    unadvanced.UnadvancedWasCompleted = false;
                    if (!PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted, out Exception? releaseError, unadvanced, out pendingUnadvancedRelease))
                    {
                        unadvanced.RestoreUnadvancedRead(consumed, consumed, wasCompleted);
                        if (!SuppressCleanupFailure && releaseError is not null)
                        {
                            releaseFailure = ExceptionDispatchInfo.Capture(releaseError);
                        }
                    }
                }

                bufferedData = default;
                _ = PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, asyncState?.AbandonedPendingRead, out Task? activeDrainTask);
                if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, activeDrainTask) is { } combinedDrainTask)
                {
                    handedOff = true;
                    return WaitForActiveDrainOnDisposeAsync(this, combinedDrainTask, releaseFailure);
                }

                if (!SuppressCleanupFailure)
                {
                    releaseFailure?.Throw();
                }

                return default;
            }
            catch (OperationCanceledException oce)
            {
                if (SuppressCleanupFailure)
                {
                    return default;
                }

                var builder = AsyncValueTaskMethodBuilder.Create();
                builder.SetException(oce);
                return builder.Task;
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                if (SuppressCleanupFailure)
                {
                    return default;
                }

                return ValueTask.FromException(ex);
            }
            finally
            {
                RetainedTrustedTail = false;
                bufferedData = default;
                if (rentedLineBuffer is { } bufferToReturn)
                {
                    rentedLineBuffer = null;
                    ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
                }

                if (!handedOff)
                {
                    asyncState?.DisposeLinkedCancellation();
                }
            }
        }

        private static async ValueTask WaitForActiveDrainOnDisposeAsync(
            LineEnumerator owner,
            Task activeDrainTask,
            ExceptionDispatchInfo? releaseFailure)
        {
            try
            {
                Task? pendingDrain = activeDrainTask;
                while (pendingDrain is not null)
                {
                    await pendingDrain.ConfigureAwait(false);
                    if (PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.asyncState?.AbandonedPendingRead, out pendingDrain))
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
            {
                _ = ex;
            }
            finally
            {
                owner.DrainAbandonedPendingReadIfCompleted();
                owner.asyncState?.DisposeLinkedCancellation();
            }

            if (!owner.SuppressCleanupFailure)
            {
                releaseFailure?.Throw();
            }
        }

        private struct DisposeScope(LineEnumerator owner) : IAsyncStateMachine
        {
            public ValueTask Result;

            public void MoveNext() => Result = owner.DisposeCore();
            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }
    }
}
