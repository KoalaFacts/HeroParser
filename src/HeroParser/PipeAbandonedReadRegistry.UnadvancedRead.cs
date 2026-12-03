using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace HeroParser;

internal static partial class PipeAbandonedReadRegistry
{
    public static bool TryReleaseUnadvancedRead(PipeReader reader, ref SequencePosition consumed, out Exception? error)
        => TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted: false, out error, unadvancedState: null, out _);

    public static bool TryReleaseUnadvancedRead(
        PipeReader reader,
        ref SequencePosition consumed,
        bool wasCompleted,
        out Exception? error,
        IPipeUnadvancedReadState? unadvancedState,
        out Task? pendingReleaseTask)
    {
        pendingReleaseTask = null;
        SequencePosition savedConsumed = consumed;
        consumed = default;
        if (IsSegmentAlreadyFreed(savedConsumed))
        {
            error = null;
            return true;
        }

        // Probe System.IO.Pipelines state BEFORE TryRead: calling Pipe.Reader.TryRead when NotReading
        // creates ReadingTentative, which would otherwise look like an active read to AdvanceTo(default, default).
        if (IsSystemPipeSegment(savedConsumed))
        {
            if (!TryProbeSystemPipeAdvanceState(reader, out bool skipAdvance, out bool needsPipeReacquire, out Exception? probeError))
            {
                consumed = savedConsumed;
                error = probeError;
                return false;
            }

            if (skipAdvance)
            {
                error = null;
                return true;
            }

            bool sawCancel = false;
            if (needsPipeReacquire)
            {
                if (IsEmptySystemSegmentAtZero(savedConsumed))
                {
                    error = null;
                    return true;
                }

                if (!TryReacquirePipeRead(reader, out ValueTask<ReadResult> pendingReacquire, out bool isPendingAsync, out sawCancel, out Exception? reacquireError))
                {
                    consumed = savedConsumed;
                    error = reacquireError;
                    return false;
                }

                if (isPendingAsync)
                {
                    var release = new PendingReacquireRelease(reader, pendingReacquire, sawCancel, savedConsumed, wasCompleted, unadvancedState);
                    pendingReleaseTask = release.Task;
                    error = null;
                    return true;
                }
            }

            try
            {
                reader.AdvanceTo(savedConsumed, savedConsumed);
                if (sawCancel)
                {
                    reader.CancelPendingRead();
                }
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                if (!IsAlreadyAdvancedEmptySystemSegment(savedConsumed, advanceEx))
                {
                    consumed = savedConsumed;
                    error = advanceEx;
                    return false;
                }
            }

            error = null;
            return true;
        }

        bool gotProbe1;
        ReadResult probe1;
        try
        {
            gotProbe1 = reader.TryRead(out probe1);
        }
        catch (Exception probeEx) when (probeEx is InvalidOperationException or NotSupportedException)
        {
            // Either an unadvanced ReadResult is still active on the inner PipeReader (prior AdvanceTo threw
            // before forwarding) or a custom PipeReader does not implement TryRead.
            try
            {
                reader.AdvanceTo(savedConsumed, savedConsumed);
                error = null;
                return true;
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                consumed = savedConsumed;
                error = advanceEx;
                return false;
            }
        }
        catch (Exception otherProbeEx) when (otherProbeEx is not StackOverflowException)
        {
            consumed = savedConsumed;
            error = otherProbeEx;
            return false;
        }

        if (!gotProbe1)
        {
            try
            {
                reader.AdvanceTo(savedConsumed, savedConsumed);
                error = null;
                return true;
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                consumed = savedConsumed;
                error = advanceEx;
                return false;
            }
        }

        ReadResult activeProbe = probe1;
        bool isStatefulReader = false;
        try
        {
            // Pipe.Reader sets single-read active state on probe1 so a second TryRead immediately throws
            // InvalidOperationException, whereas stateless readers such as StreamPipeReader return true again.
            // When probe1 observed CancelPendingRead(), Pipe.Reader enters ReadingTentative so probe2
            // starts the actual Reading operation and probe3 throws InvalidOperationException.
            bool gotProbe2 = reader.TryRead(out ReadResult probe2);
            if (probe1.IsCanceled && gotProbe2)
            {
                activeProbe = probe2;
                _ = reader.TryRead(out _);
            }
        }
        catch (Exception probe2Ex) when (probe2Ex is InvalidOperationException or NotSupportedException)
        {
            isStatefulReader = true;
        }
        catch (Exception otherProbe2Ex) when (otherProbe2Ex is not StackOverflowException)
        {
            consumed = activeProbe.Buffer.Start;
            error = otherProbe2Ex;
            return false;
        }

        if (isStatefulReader)
        {
            SequencePosition freshStart = activeProbe.Buffer.Start;
            SequencePosition freshExamined = wasCompleted && activeProbe.Buffer.IsEmpty
                ? activeProbe.Buffer.End
                : freshStart;
            try
            {
                reader.AdvanceTo(freshStart, freshExamined);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                consumed = freshStart;
                error = ex;
                return false;
            }
        }

        // Stateless reader (for example PipeReader.Create(Stream)): probe1 did not advance or recycle segments.
        if (activeProbe.Buffer.IsEmpty)
        {
            if (activeProbe.Buffer.Start.GetObject() is not null)
            {
                try
                {
                    reader.AdvanceTo(activeProbe.Buffer.Start, activeProbe.Buffer.End);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    consumed = activeProbe.Buffer.Start;
                    error = ex;
                    return false;
                }
            }

            error = null;
            return true;
        }

        try
        {
            reader.AdvanceTo(savedConsumed, savedConsumed);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            consumed = savedConsumed;
            error = ex;
            return false;
        }
    }

    public static ValueTask<ReadResult> ReplayUnadvancedOrReadAsync(
        PipeReader reader,
        ref bool hasUnadvancedRead,
        ref SequencePosition consumed,
        ref SequencePosition examined,
        ref bool wasCompleted,
        CancellationToken cancellationToken,
        out bool completedWithoutRead,
        IPipeUnadvancedReadState? unadvancedState = null)
    {
        if (!hasUnadvancedRead)
        {
            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            completedWithoutRead = false;
            return ValueTask.FromCanceled<ReadResult>(cancellationToken);
        }

        SequencePosition savedConsumed = consumed;
        SequencePosition savedExamined = examined;
        bool savedWasCompleted = wasCompleted;
        hasUnadvancedRead = false;
        consumed = default;
        examined = default;
        wasCompleted = false;

        if (IsSegmentAlreadyFreed(savedConsumed) || IsSegmentAlreadyFreed(savedExamined))
        {
            if (savedWasCompleted)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        // Probe System.IO.Pipelines state BEFORE TryRead so Pipe.Reader never enters ReadingTentative
        // on an empty NotReading pipe, and wrappers throwing NotSupportedException from TryRead are handled uniformly.
        if (IsSystemPipeSegment(savedConsumed))
        {
            if (!TryProbeSystemPipeAdvanceState(reader, out bool skipAdvance, out bool needsPipeReacquire, out Exception? probeError))
            {
                hasUnadvancedRead = true;
                consumed = savedConsumed;
                examined = savedExamined;
                wasCompleted = savedWasCompleted;
                ExceptionDispatchInfo.Capture(probeError!).Throw();
            }

            bool sawCancel = false;
            if (!skipAdvance)
            {
                bool handledEmptyReacquireClose = false;
                if (needsPipeReacquire)
                {
                    if (savedConsumed.Equals(savedExamined) && IsEmptySystemSegmentAtZero(savedConsumed))
                    {
                        handledEmptyReacquireClose = true;
                    }
                    else
                    {
                        if (!TryReacquirePipeRead(reader, out ValueTask<ReadResult> pendingReacquire, out bool isPendingAsync, out sawCancel, out Exception? reacquireError))
                        {
                            hasUnadvancedRead = true;
                            consumed = savedConsumed;
                            examined = savedExamined;
                            wasCompleted = savedWasCompleted;
                            ExceptionDispatchInfo.Capture(reacquireError!).Throw();
                        }

                        if (isPendingAsync)
                        {
                            completedWithoutRead = false;
                            return FinishPipeReacquireAndReadAsync(
                                reader,
                                pendingReacquire,
                                sawCancel,
                                savedConsumed,
                                savedExamined,
                                savedWasCompleted,
                                unadvancedState,
                                cancellationToken);
                        }
                    }
                }

                if (!handledEmptyReacquireClose)
                {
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
                            hasUnadvancedRead = true;
                            consumed = savedConsumed;
                            examined = savedExamined;
                            wasCompleted = savedWasCompleted;
                            throw;
                        }
                    }
                }
            }

            if (savedWasCompleted && !sawCancel)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        bool gotProbe1;
        ReadResult probe1;
        try
        {
            gotProbe1 = reader.TryRead(out probe1);
        }
        catch (Exception probeEx) when (probeEx is InvalidOperationException or NotSupportedException)
        {
            try
            {
                reader.AdvanceTo(savedConsumed, savedExamined);
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                hasUnadvancedRead = true;
                consumed = savedConsumed;
                examined = savedExamined;
                wasCompleted = savedWasCompleted;
                throw;
            }

            if (savedWasCompleted)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }
        catch (Exception otherProbeEx) when (otherProbeEx is not StackOverflowException)
        {
            hasUnadvancedRead = true;
            consumed = savedConsumed;
            examined = savedExamined;
            wasCompleted = savedWasCompleted;
            throw;
        }

        if (!gotProbe1)
        {
            try
            {
                reader.AdvanceTo(savedConsumed, savedExamined);
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                hasUnadvancedRead = true;
                consumed = savedConsumed;
                examined = savedExamined;
                wasCompleted = savedWasCompleted;
                throw;
            }

            if (savedWasCompleted)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        ReadResult activeProbe = probe1;
        bool isStatefulReader = false;
        try
        {
            bool gotProbe2 = reader.TryRead(out ReadResult probe2);
            if (probe1.IsCanceled && gotProbe2)
            {
                activeProbe = probe2;
                _ = reader.TryRead(out _);
            }
        }
        catch (Exception probe2Ex) when (probe2Ex is InvalidOperationException or NotSupportedException)
        {
            isStatefulReader = true;
        }
        catch (Exception otherProbe2Ex) when (otherProbe2Ex is not StackOverflowException)
        {
            hasUnadvancedRead = true;
            consumed = activeProbe.Buffer.Start;
            examined = activeProbe.Buffer.Start;
            wasCompleted = false;
            throw;
        }

        if (isStatefulReader)
        {
            if (savedWasCompleted && !probe1.IsCanceled)
            {
                SequencePosition freshExamined = activeProbe.Buffer.IsEmpty ? activeProbe.Buffer.End : activeProbe.Buffer.Start;
                try
                {
                    reader.AdvanceTo(activeProbe.Buffer.Start, freshExamined);
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                {
                    hasUnadvancedRead = true;
                    consumed = activeProbe.Buffer.Start;
                    examined = freshExamined;
                    wasCompleted = activeProbe.IsCompleted && activeProbe.Buffer.IsEmpty;
                    throw;
                }

                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            ReadResult resultToReturn = probe1.IsCanceled && !activeProbe.IsCanceled
                ? new ReadResult(activeProbe.Buffer, isCanceled: true, isCompleted: activeProbe.IsCompleted)
                : activeProbe;
            return ValueTask.FromResult(resultToReturn);
        }

        // Stateless reader (for example StreamPipeReader): prior AdvanceTo never forwarded, so advance saved
        // positions now before reading further from the underlying stream, while preserving any signaled cancel.
        if (activeProbe.Buffer.IsEmpty)
        {
            if (activeProbe.Buffer.Start.GetObject() is not null)
            {
                try
                {
                    reader.AdvanceTo(activeProbe.Buffer.Start, activeProbe.Buffer.End);
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                {
                    hasUnadvancedRead = true;
                    consumed = activeProbe.Buffer.Start;
                    examined = activeProbe.Buffer.End;
                    wasCompleted = savedWasCompleted || activeProbe.IsCompleted;
                    throw;
                }
            }

            if (probe1.IsCanceled)
            {
                throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
            }

            if (savedWasCompleted || activeProbe.IsCompleted)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        try
        {
            reader.AdvanceTo(savedConsumed, savedExamined);
        }
        catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
        {
            hasUnadvancedRead = true;
            consumed = savedConsumed;
            examined = savedExamined;
            wasCompleted = savedWasCompleted;
            throw;
        }

        if (probe1.IsCanceled)
        {
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (savedWasCompleted)
        {
            completedWithoutRead = true;
            return default;
        }

        completedWithoutRead = false;
        return reader.ReadAsync(cancellationToken);
    }
}
