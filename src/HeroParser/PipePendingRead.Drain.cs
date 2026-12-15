using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser;

internal sealed partial class PipePendingRead<TOwner>
    where TOwner : class, IPipePendingReadHost
{
    private void OnReadCompleted()
    {
        var scope = new CallbackScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
    }

    private Exception ConsumeAbortException(bool preserveRowResult = false, bool hasUnadvancedDrain = false)
    {
        owner.DetachPendingRead(keepForDeferredDrain: hasUnadvancedDrain);
        owner.OnPendingReadAborted(preserveRowResult, pendingResult);
        readAwaiter = default;
        cancellationToken = default;
        callbackExecutionContext = null;
        Exception abortEx = abortedException!;
        abortedException = null;
        if (hasUnadvancedDrain)
        {
            PipeAbandonedReadRegistry.Register(owner.PipeReader, this);
            _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
        }
        else
        {
            _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
        }

        Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
        return abortEx;
    }

    private bool DrainAndMarkAborted()
    {
        var scope = new DrainScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.FullyAborted;
    }

    private struct DrainScope(PipePendingRead<TOwner> pending) : IAsyncStateMachine
    {
        public bool FullyAborted;

        public void MoveNext()
        {
            var awaiter = pending.readAwaiter;
            pending.readAwaiter = default;
            pending.callbackExecutionContext = null;
            bool unadvancedDrain = false;
            try
            {
                ReadResult drained = awaiter.GetResult();
                unadvancedDrain = !pending.TryAdvanceDrainedBufferIfOpen(drained.Buffer.Start);
            }
            catch (Exception drainEx) when (drainEx is not StackOverflowException)
            {
                // Ignore drain failure; the original OnCompleted fault has already been surfaced.
            }
            finally
            {
                if (unadvancedDrain)
                {
                    FullyAborted = false;
                    pending.owner.DetachPendingRead(keepForDeferredDrain: true);
                    PipeAbandonedReadRegistry.Register(pending.owner.PipeReader, pending);
                    _ = Interlocked.Exchange(ref pending.handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
                    Interlocked.Exchange(ref pending.drainCompletedTcs, null)?.TrySetResult();
                }
                else
                {
                    FullyAborted = true;
                    PipeAbandonedReadRegistry.Unregister(pending.owner.PipeReader, pending);
                    _ = Interlocked.Exchange(ref pending.handoffState, HANDOFF_ABORTED);
                    Volatile.Read(ref pending.drainCompletedTcs)?.TrySetResult();
                }
            }
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private bool TryAdvanceDrainedBufferIfOpen(SequencePosition start)
    {
        if (owner.HasCompletedPipeReader ||
            Interlocked.CompareExchange(ref pipeCompletionGate, GATE_ADVANCING, GATE_OPEN) != GATE_OPEN)
        {
            return true;
        }

        try
        {
            owner.PipeReader.AdvanceTo(start, start);
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            unadvancedDrainedStart = start;
            return false;
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref pipeCompletionGate, GATE_OPEN, GATE_ADVANCING);
        }
    }

    private bool HasActiveDrainInFlight()
        => Volatile.Read(ref pipeCompletionGate) == GATE_ADVANCING ||
           Volatile.Read(ref handoffState) is HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_DRAINING_NOTIFIED;

    public bool TryPrepareForDispose(out Task? activeDrainTask)
    {
        _ = TryDrainCompleted();
        while (true)
        {
            int gate = Volatile.Read(ref pipeCompletionGate);
            bool drainingInFlight = Volatile.Read(ref handoffState) is HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_DRAINING_NOTIFIED;
            if (gate == GATE_DISPOSING && !drainingInFlight)
            {
                activeDrainTask = null;
                return true;
            }

            if (gate == GATE_OPEN &&
                !drainingInFlight &&
                Interlocked.CompareExchange(ref pipeCompletionGate, GATE_DISPOSING, GATE_OPEN) == GATE_OPEN)
            {
                activeDrainTask = null;
                return true;
            }

            if (Volatile.Read(ref drainCompletedTcs) is not { } tcs)
            {
                var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = Interlocked.CompareExchange(ref drainCompletedTcs, created, null) ?? created;
            }

            if (!HasActiveDrainInFlight())
            {
                continue;
            }

            activeDrainTask = tcs.Task;
            return false;
        }
    }

    public bool TryWaitForInFlightAdvance(out Task? activeDrainTask)
    {
        _ = TryDrainCompleted();
        while (true)
        {
            if (!HasActiveDrainInFlight())
            {
                activeDrainTask = null;
                return true;
            }

            if (Volatile.Read(ref drainCompletedTcs) is not { } tcs)
            {
                var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = Interlocked.CompareExchange(ref drainCompletedTcs, created, null) ?? created;
            }

            if (!HasActiveDrainInFlight())
            {
                continue;
            }

            activeDrainTask = tcs.Task;
            return false;
        }
    }

    public bool TryDrainCompleted()
    {
        while (true)
        {
            int state = Volatile.Read(ref handoffState);
            if (state == HANDOFF_ABORTED)
            {
                return true;
            }

            if (state == HANDOFF_ABORT_UNADVANCED_DRAIN)
            {
                if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_UNADVANCED_DRAIN) != HANDOFF_ABORT_UNADVANCED_DRAIN)
                {
                    continue;
                }

                if (owner.HasCompletedPipeReader || Volatile.Read(ref pipeCompletionGate) == GATE_DISPOSING)
                {
                    unadvancedDrainedStart = default;
                    PipeAbandonedReadRegistry.Unregister(owner.PipeReader, this);
                    _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
                    Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
                    return true;
                }

                if (Interlocked.CompareExchange(ref pipeCompletionGate, GATE_ADVANCING, GATE_OPEN) != GATE_OPEN)
                {
                    if (Volatile.Read(ref pipeCompletionGate) == GATE_DISPOSING)
                    {
                        unadvancedDrainedStart = default;
                        PipeAbandonedReadRegistry.Unregister(owner.PipeReader, this);
                        _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
                        Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
                        return true;
                    }

                    _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
                    return false;
                }

                bool released;
                try
                {
                    released = PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(owner.PipeReader, ref unadvancedDrainedStart, out _);
                }
                finally
                {
                    _ = Interlocked.CompareExchange(ref pipeCompletionGate, GATE_OPEN, GATE_ADVANCING);
                }

                if (released)
                {
                    PipeAbandonedReadRegistry.Unregister(owner.PipeReader, this);
                    _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
                    Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
                    return true;
                }

                _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
                Interlocked.Exchange(ref drainCompletedTcs, null)?.TrySetResult();
                return false;
            }

            if (state != HANDOFF_ABORT_DELAYED_DRAIN)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_PROBING, HANDOFF_ABORT_DELAYED_DRAIN) != HANDOFF_ABORT_DELAYED_DRAIN)
            {
                continue;
            }

            while (!readAwaiter.IsCompleted)
            {
                int previous = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_PROBING);
                if (previous == HANDOFF_ABORT_PROBING)
                {
                    Interlocked.Exchange(ref drainCompletedTcs, null)?.TrySetResult();
                    return false;
                }

                // A callback arrived while we held HANDOFF_ABORT_PROBING; reclaim ownership and re-check completion.
                Volatile.Write(ref handoffState, HANDOFF_ABORT_PROBING);
            }

            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
            return DrainAndMarkAborted();
        }
    }

    public bool TryDrainOrGetActiveDrainTask(out Task? activeDrainTask)
    {
        while (true)
        {
            if (TryDrainCompleted())
            {
                activeDrainTask = null;
                return true;
            }

            int state = Volatile.Read(ref handoffState);
            if (state == HANDOFF_ABORTED)
            {
                activeDrainTask = null;
                return true;
            }

            if (state is HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_DRAINING_NOTIFIED)
            {
                if (Volatile.Read(ref drainCompletedTcs) is not { } tcs)
                {
                    var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    tcs = Interlocked.CompareExchange(ref drainCompletedTcs, created, null) ?? created;
                }

                int recheckState = Volatile.Read(ref handoffState);
                if (recheckState == HANDOFF_ABORTED)
                {
                    tcs.TrySetResult();
                    activeDrainTask = null;
                    return true;
                }

                if (recheckState is HANDOFF_ABORT_DELAYED_DRAIN or HANDOFF_ABORT_UNADVANCED_DRAIN)
                {
                    continue;
                }

                activeDrainTask = tcs.Task;
                return false;
            }

            activeDrainTask = null;
            return false;
        }
    }

}
