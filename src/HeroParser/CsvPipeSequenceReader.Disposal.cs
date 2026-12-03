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
    /// <summary>
    /// Completes the underlying <see cref="PipeReader"/> and releases pooled buffers.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        int prevLifecycle = TryTransitionToDisposed(ref lifecycleState);
        if (prevLifecycle == STATE_DISPOSED)
        {
            if (auxState is { AbandonedPendingRead: not null } or { HasUnadvancedRead: true } || PipeAbandonedReadRegistry.HasActiveReads(reader))
            {
                var redrainScope = new RedrainDisposedScope(this);
                var redrainBuilder = AsyncValueTaskMethodBuilder.Create();
                redrainBuilder.Start(ref redrainScope);
                return redrainScope.Result;
            }

            return default;
        }

        if (prevLifecycle is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
        {
            return ValueTask.FromException(
                new NotSupportedException($"Cannot dispose {nameof(CsvPipeSequenceReader)} while MoveNextAsync is still in progress."));
        }

        RetainedTrustedTail = false;
        bufferedFirstMemory = default;
        if (auxState is not null)
        {
            auxState.HasDeferredResult = false;
            auxState.DeferredResult = false;
            auxState.DeferredFromBatch = false;
        }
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
        try
        {
            DrainAbandonedPendingReadIfCompleted();
            ExceptionDispatchInfo? releaseFailure = null;
            Task? pendingUnadvancedRelease = null;
            if (HasBufferedRead)
            {
                try
                {
                    ReleaseBufferedRead(bufferedData.Start);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    if (!SuppressCleanupFailure)
                    {
                        releaseFailure = ExceptionDispatchInfo.Capture(ex);
                    }
                }
            }
            else if (auxState is { HasUnadvancedRead: true } unadvanced)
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
            bufferedFirstMemory = default;
            RetainedTrustedTail = false;

            _ = PipeAbandonedReadRegistry.TryPrepareForDispose(reader, auxState?.AbandonedPendingRead, out Task? activeDrainTask);
            if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, activeDrainTask) is { } combinedDrainTask)
            {
                return DisposeAfterActiveDrainAsync(this, combinedDrainTask, releaseFailure);
            }

            PipeCompleted = true;
            ValueTask completeTask;
            try
            {
                completeTask = reader.CompleteAsync();
            }
            catch (Exception completeEx) when (completeEx is not StackOverflowException)
            {
                DrainAbandonedPendingReadIfCompleted();
                ExceptionDispatchInfo? failureToRethrow = SuppressCleanupFailure
                    ? null
                    : ExceptionDispatchInfo.Capture(completeEx);
                if (!PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, auxState?.AbandonedPendingRead, out Task? faultedDrainTask))
                {
                    return WaitPostCompleteDrainAndRethrowAsync(
                        this,
                        faultedDrainTask!,
                        failureToRethrow);
                }

                if (SuppressCleanupFailure)
                {
                    return default;
                }

                throw;
            }

            if (completeTask.IsCompletedSuccessfully)
            {
                try
                {
                    completeTask.GetAwaiter().GetResult();
                }
                finally
                {
                    DrainAbandonedPendingReadIfCompleted();
                }

                ExceptionDispatchInfo? releaseFailureToThrow = SuppressCleanupFailure ? null : releaseFailure;
                if (!PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, auxState?.AbandonedPendingRead, out Task? syncDrainTask))
                {
                    return WaitPostCompleteDrainAndRethrowAsync(this, syncDrainTask!, releaseFailureToThrow);
                }

                releaseFailureToThrow?.Throw();
                return default;
            }

            return DisposeSlowAsync(this, completeTask, releaseFailure);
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
            bufferedFirstMemory = default;
            ReleaseOwnedBuffers();
        }
    }

    private void ReleaseOwnedBuffers()
    {
        cursor?.Dispose();
        if (cursor is null && columnEndsBuffer is { } rentedEnds)
        {
            columnEndsBuffer = null!;
            ArrayPool<int>.Shared.Return(rentedEnds, clearArray: false);
        }

        if (auxState is { UntrustedRowBuffer: { } untrustedBuffer } cold)
        {
            cold.UntrustedRowBuffer = null;
            ArrayPool<byte>.Shared.Return(untrustedBuffer, clearArray: false);
        }
    }

    private static async ValueTask DisposeAfterActiveDrainAsync(
        CsvPipeSequenceReader owner,
        Task activeDrainTask,
        ExceptionDispatchInfo? releaseFailure)
    {
        try
        {
            Task? pendingDrain = activeDrainTask;
            while (pendingDrain is not null)
            {
                await pendingDrain.ConfigureAwait(false);
                if (PipeAbandonedReadRegistry.TryPrepareForDispose(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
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
            _ = PipeAbandonedReadRegistry.TryPrepareForDispose(owner.reader, owner.auxState?.AbandonedPendingRead, out _);
            owner.PipeCompleted = true;
            try
            {
                await owner.reader.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
            {
                // Preserve the primary read or setup failure when cleanup also faults.
            }
            finally
            {
                await WaitForPostCompleteAbandonedDrainAsync(owner).ConfigureAwait(false);
            }
        }

        if (!owner.SuppressCleanupFailure)
        {
            releaseFailure?.Throw();
        }
    }

    private static async ValueTask DisposeSlowAsync(
        CsvPipeSequenceReader owner,
        ValueTask completeTask,
        ExceptionDispatchInfo? releaseFailure)
    {
        try
        {
            await completeTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
        {
            // Preserve the primary read or setup failure when cleanup also faults.
        }
        finally
        {
            await WaitForPostCompleteAbandonedDrainAsync(owner).ConfigureAwait(false);
        }

        if (!owner.SuppressCleanupFailure)
        {
            releaseFailure?.Throw();
        }
    }

    private static async ValueTask WaitForPostCompleteAbandonedDrainAsync(CsvPipeSequenceReader owner)
    {
        try
        {
            owner.DrainAbandonedPendingReadIfCompleted();
            if (!PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.auxState?.AbandonedPendingRead, out Task? pendingDrain))
            {
                while (pendingDrain is not null)
                {
                    await pendingDrain.ConfigureAwait(false);
                    if (PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            owner.DrainAbandonedPendingReadIfCompleted();
        }
    }

    private static async ValueTask WaitPostCompleteDrainAndRethrowAsync(
        CsvPipeSequenceReader owner,
        Task activeDrainTask,
        ExceptionDispatchInfo? capturedFailure)
    {
        try
        {
            Task? pendingDrain = activeDrainTask;
            while (pendingDrain is not null)
            {
                await pendingDrain.ConfigureAwait(false);
                if (PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
                {
                    break;
                }
            }
        }
        finally
        {
            owner.DrainAbandonedPendingReadIfCompleted();
        }

        capturedFailure?.Throw();
    }

    private void AcquireActiveLifecycleOrThrow()
    {
        int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
        if (prevLifecycle == STATE_DISPOSED)
        {
            throw new ObjectDisposedException(nameof(CsvPipeSequenceReader));
        }

        if (prevLifecycle != STATE_IDLE)
        {
            throw new NotSupportedException($"Cannot access {nameof(CsvPipeSequenceReader)} while another operation is in progress.");
        }
    }

    private struct CreateRowScope(CsvPipeSequenceReader owner, byte[]? rentedBuffer) : IAsyncStateMachine
    {
        public byte[]? RentedBuffer = rentedBuffer;
        public CsvPipeRow Result;

        public void MoveNext()
        {
            owner.AcquireActiveLifecycleOrThrow();
            try
            {
                Result = owner.CreateBorrowedCurrentRowCore(ref RentedBuffer);
            }
            finally
            {
                Volatile.Write(ref owner.lifecycleState, STATE_IDLE);
            }
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private ValueTask RedrainOnRepeatDisposeCore()
    {
        DrainAbandonedPendingReadIfCompleted();
        ExceptionDispatchInfo? releaseFailure = null;
        Task? pendingUnadvancedRelease = null;
        if (!PipeCompleted && auxState is { HasUnadvancedRead: true } repeatUnadvanced)
        {
            SequencePosition consumed = repeatUnadvanced.UnadvancedConsumed;
            bool wasCompleted = repeatUnadvanced.UnadvancedWasCompleted;
            repeatUnadvanced.HasUnadvancedRead = false;
            repeatUnadvanced.UnadvancedConsumed = default;
            repeatUnadvanced.UnadvancedExamined = default;
            repeatUnadvanced.UnadvancedWasCompleted = false;
            if (!PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted, out Exception? releaseError, repeatUnadvanced, out pendingUnadvancedRelease))
            {
                repeatUnadvanced.RestoreUnadvancedRead(consumed, consumed, wasCompleted);
                if (!SuppressCleanupFailure && releaseError is not null)
                {
                    releaseFailure = ExceptionDispatchInfo.Capture(releaseError);
                }
            }
        }

        _ = PipeAbandonedReadRegistry.TryPrepareForDispose(reader, auxState?.AbandonedPendingRead, out Task? activeDrainTask);
        if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, activeDrainTask) is { } combinedDrainTask)
        {
            return WaitForActiveDrainAsync(this, combinedDrainTask, releaseFailure);
        }

        if (releaseFailure is not null)
        {
            if (releaseFailure.SourceException is OperationCanceledException oce)
            {
                var cancelBuilder = AsyncValueTaskMethodBuilder.Create();
                cancelBuilder.SetException(oce);
                return cancelBuilder.Task;
            }

            return ValueTask.FromException(releaseFailure.SourceException);
        }

        return default;
    }

    private static async ValueTask WaitForActiveDrainAsync(
        CsvPipeSequenceReader owner,
        Task activeDrainTask,
        ExceptionDispatchInfo? releaseFailure = null)
    {
        try
        {
            Task? pendingDrain = activeDrainTask;
            while (pendingDrain is not null)
            {
                await pendingDrain.ConfigureAwait(false);
                if (PipeAbandonedReadRegistry.TryPrepareForDispose(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
        {
            _ = ex;
        }

        if (!owner.SuppressCleanupFailure)
        {
            releaseFailure?.Throw();
        }
    }

    private struct DisposeScope(CsvPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private struct RedrainDisposedScope(CsvPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.RedrainOnRepeatDisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private ValueTask<ReadResult> ReplayUnadvancedOrReadAsync(CancellationToken cancellationToken, out bool completedWithoutRead)
    {
        if (auxState is not { HasUnadvancedRead: true } unadvanced)
        {
            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            LastMoveNextRetryable = true;
        }

        try
        {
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
        catch
        {
            if (unadvanced.HasUnadvancedRead)
            {
                LastMoveNextRetryable = true;
            }

            throw;
        }
    }

    private void AdvanceOrRetainUnadvancedRead(SequencePosition consumed, SequencePosition examined)
    {
        try
        {
            reader.AdvanceTo(consumed, examined);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            LastMoveNextRetryable = true;
            if (PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(consumed)
                || PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(examined))
            {
                throw;
            }

            AuxState state = auxState ??= new AuxState();
            state.HasUnadvancedRead = true;
            state.UnadvancedConsumed = consumed;
            state.UnadvancedExamined = examined;
            state.UnadvancedWasCompleted = false;
            throw;
        }
    }

    private void ReleaseOrRetainUnadvancedRead(SequencePosition position)
    {
        try
        {
            reader.AdvanceTo(position, position);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            AuxState state = auxState ??= new AuxState();
            state.HasUnadvancedRead = true;
            state.UnadvancedConsumed = position;
            state.UnadvancedExamined = position;
            state.UnadvancedWasCompleted = false;
        }
    }

    private void ReleaseBufferedRead(SequencePosition consumed)
    {
        if (!HasBufferedRead)
        {
            return;
        }

        if (options.MaxInputSize.HasValue)
        {
            totalBytesTracked -= bufferedData.Slice(consumed).Length;
        }

        SequencePosition examined = bufferedData.End;
        bool wasCompleted = BufferedIsCompleted && consumed.Equals(examined);
        ReadOnlySequence<byte> nextRetained = !consumed.Equals(examined)
            && BufferedIsTrustedMemory
            && consumed.GetObject() is ReadOnlySequenceSegment<byte> consumedSeg
            && examined.GetObject() is ReadOnlySequenceSegment<byte> examinedSeg
            ? new ReadOnlySequence<byte>(consumedSeg, consumed.GetInteger(), examinedSeg, examined.GetInteger())
            : default;
        bool retainTrusted = nextRetained.Start.GetObject() is not null;

        windowConsumed = 0;
        HasBufferedRead = false;
        BufferedIsTrustedMemory = false;
        BufferedIsCompleted = false;
        RetainedTrustedTail = retainTrusted;
        bufferedFirstMemory = default;
        bufferedData = nextRetained;
        try
        {
            reader.AdvanceTo(consumed, examined);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            RetainedTrustedTail = false;
            bufferedData = default;
            LastMoveNextRetryable = true;
            if (!wasCompleted
                && (PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(consumed)
                    || PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(examined)))
            {
                throw;
            }

            AuxState state = auxState ??= new AuxState();
            state.HasUnadvancedRead = true;
            state.UnadvancedConsumed = consumed;
            state.UnadvancedExamined = examined;
            state.UnadvancedWasCompleted = wasCompleted;
            throw;
        }
    }
}
