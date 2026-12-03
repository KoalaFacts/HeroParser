using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace HeroParser;

internal static partial class PipeAbandonedReadRegistry
{
    private static bool IsSystemPipeSegment(SequencePosition position)
        => position.GetObject() is ReadOnlySequenceSegment<byte> seg
            && seg.GetType().Assembly == typeof(Pipe).Assembly;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsEmptySystemSegmentAtZero(SequencePosition position)
        => IsSystemPipeSegment(position)
            && ((ReadOnlySequenceSegment<byte>)position.GetObject()!).Memory.Length == 0
            && ((ReadOnlySequenceSegment<byte>)position.GetObject()!).Next is null
            && position.GetInteger() == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAlreadyAdvancedEmptySystemSegment(SequencePosition position, Exception advanceEx)
        => advanceEx is InvalidOperationException
            && string.Equals(advanceEx.Source, "System.IO.Pipelines", StringComparison.Ordinal)
            && IsEmptySystemSegmentAtZero(position);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSegmentAlreadyFreed(SequencePosition position)
        => position.GetObject() is ReadOnlySequenceSegment<byte> seg
            && seg.Memory.Length < position.GetInteger();

    private static bool TryProbeSystemPipeAdvanceState(
        PipeReader reader,
        out bool shouldSkipAdvance,
        out bool needsPipeReacquire,
        out Exception? probeError)
    {
        shouldSkipAdvance = false;
        needsPipeReacquire = false;
        try
        {
            reader.AdvanceTo(default, default);
        }
        catch (InvalidOperationException ex) when (string.Equals(ex.Source, "System.IO.Pipelines", StringComparison.Ordinal))
        {
            // Pipe.Reader has no active reading operation: prior AdvanceTo already forwarded
            // before throwing (even if the writer recycled and flushed the segment).
            shouldSkipAdvance = true;
            probeError = null;
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            probeError = ex;
            return false;
        }

        try
        {
            reader.AdvanceTo(default, default);
        }
        catch (InvalidOperationException ex) when (string.Equals(ex.Source, "System.IO.Pipelines", StringComparison.Ordinal))
        {
            // First AdvanceTo(default, default) ended an active Pipe.Reader read without moving cursors.
            needsPipeReacquire = true;
            probeError = null;
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            probeError = ex;
            return false;
        }

        // Stateless reader (for example StreamPipeReader): both AdvanceTo(default, default) calls were no-ops.
        probeError = null;
        return true;
    }

    private static bool TryReacquirePipeRead(
        PipeReader reader,
        out ValueTask<ReadResult> pendingReacquire,
        out bool isPendingAsync,
        out bool sawCancel,
        out Exception? error)
    {
        sawCancel = false;
        try
        {
            if (reader.TryRead(out ReadResult syncProbe))
            {
                if (!syncProbe.IsCanceled)
                {
                    pendingReacquire = default;
                    isPendingAsync = false;
                    error = null;
                    return true;
                }

                sawCancel = true;
                if (reader.TryRead(out _))
                {
                    pendingReacquire = default;
                    isPendingAsync = false;
                    error = null;
                    return true;
                }
            }
        }
        catch (Exception probeEx) when (probeEx is InvalidOperationException or NotSupportedException)
        {
            // Async-only wrapper or reader with active state: fall back to ReadAsync below.
        }
        catch (Exception otherProbeEx) when (otherProbeEx is not StackOverflowException)
        {
            pendingReacquire = default;
            isPendingAsync = false;
            error = otherProbeEx;
            return false;
        }

        ValueTask<ReadResult> attempt;
        try
        {
            attempt = reader.ReadAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            pendingReacquire = default;
            isPendingAsync = false;
            error = ex;
            return false;
        }

        if (!attempt.IsCompleted)
        {
            pendingReacquire = attempt;
            isPendingAsync = true;
            error = null;
            return true;
        }

        ReadResult firstResult;
        try
        {
            firstResult = attempt.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            pendingReacquire = default;
            isPendingAsync = false;
            error = ex;
            return false;
        }

        if (!sawCancel && firstResult.IsCanceled)
        {
            sawCancel = true;
            try
            {
                attempt = reader.ReadAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                pendingReacquire = default;
                isPendingAsync = false;
                error = ex;
                return false;
            }

            if (!attempt.IsCompleted)
            {
                pendingReacquire = attempt;
                isPendingAsync = true;
                error = null;
                return true;
            }

            try
            {
                _ = attempt.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                pendingReacquire = default;
                isPendingAsync = false;
                error = ex;
                return false;
            }
        }

        pendingReacquire = default;
        isPendingAsync = false;
        error = null;
        return true;
    }

    private static async ValueTask<ReadResult> FinishPipeReacquireAndReadAsync(
        PipeReader reader,
        ValueTask<ReadResult> reacquire,
        bool sawCancel,
        SequencePosition savedConsumed,
        SequencePosition savedExamined,
        bool savedWasCompleted,
        IPipeUnadvancedReadState? unadvancedState,
        CancellationToken cancellationToken)
    {
        try
        {
            ReadResult result = await reacquire.ConfigureAwait(false);
            if (!sawCancel && result.IsCanceled)
            {
                sawCancel = true;
                _ = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            _ = ex;
            unadvancedState?.RestoreUnadvancedRead(savedConsumed, savedExamined, savedWasCompleted);
            throw;
        }

        try
        {
            reader.AdvanceTo(savedConsumed, savedExamined);
            if (sawCancel)
            {
                reader.CancelPendingRead();
            }
        }
        catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
        {
            if (!IsAlreadyAdvancedEmptySystemSegment(savedConsumed, advanceEx))
            {
                unadvancedState?.RestoreUnadvancedRead(savedConsumed, savedExamined, savedWasCompleted);
                throw;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class PendingReacquireRelease : IPipeAbandonedRead
    {
        private readonly PipeReader reader;
        private readonly SequencePosition savedConsumed;
        private readonly bool savedWasCompleted;
        private readonly IPipeUnadvancedReadState? unadvancedState;
        private bool sawCancel;
        private int completed;

        public PendingReacquireRelease(
            PipeReader reader,
            ValueTask<ReadResult> pendingReacquire,
            bool initialSawCancel,
            SequencePosition savedConsumed,
            bool savedWasCompleted,
            IPipeUnadvancedReadState? unadvancedState)
        {
            this.reader = reader;
            this.savedConsumed = savedConsumed;
            this.savedWasCompleted = savedWasCompleted;
            this.unadvancedState = unadvancedState;
            sawCancel = initialSawCancel;
            Register(reader, this);
            Task = CompleteAsync(pendingReacquire);
        }

        public Task Task { get; }
        public bool IsAborted => Volatile.Read(ref completed) != 0;
        public bool TryDrainCompleted() => IsAborted;
        public bool TryDrainOrGetActiveDrainTask(out Task? activeDrainTask) => TryGetTaskOrComplete(out activeDrainTask);
        public bool TryPrepareForDispose(out Task? activeDrainTask) => TryGetTaskOrComplete(out activeDrainTask);
        public bool TryWaitForInFlightAdvance(out Task? activeDrainTask) => TryGetTaskOrComplete(out activeDrainTask);

        private bool TryGetTaskOrComplete(out Task? activeDrainTask)
        {
            if (Volatile.Read(ref completed) != 0)
            {
                activeDrainTask = null;
                return true;
            }

            activeDrainTask = Task;
            return false;
        }

        private async Task CompleteAsync(ValueTask<ReadResult> pendingReacquire)
        {
            try
            {
                ReadResult result = await pendingReacquire.ConfigureAwait(false);
                if (!sawCancel && result.IsCanceled)
                {
                    sawCancel = true;
                    _ = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                }

                try
                {
                    reader.AdvanceTo(savedConsumed, savedConsumed);
                    if (sawCancel)
                    {
                        reader.CancelPendingRead();
                    }
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException && IsAlreadyAdvancedEmptySystemSegment(savedConsumed, advanceEx))
                {
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                _ = ex;
                unadvancedState?.RestoreUnadvancedRead(savedConsumed, savedConsumed, savedWasCompleted);
                throw;
            }
            finally
            {
                Volatile.Write(ref completed, 1);
                Unregister(reader, this);
            }
        }
    }
}
