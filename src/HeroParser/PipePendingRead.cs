using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser;

/// <summary>
/// Host contract implemented by sequential pipe readers that drive <see cref="PipePendingRead{TOwner}"/>.
/// </summary>
internal interface IPipePendingReadHost
{
    PipeReader PipeReader { get; }
    bool HasCompletedPipeReader { get; }
    void DetachPendingRead(bool keepForDeferredDrain);
    void OnPendingReadAborted(bool preserveRowResult, bool pendingResult);
    void ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken);
    bool TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow);
    void OnPendingReadAwaitingGetResult();
    void OnPendingReadCompleted();
    void OnPendingReadFaulted(Exception exception);
}

/// <summary>
/// Shared manual-reset <see cref="IValueTaskSource{TResult}"/> state machine coordinating asynchronous
/// <see cref="PipeReader"/> refills, inline-scheduler trampolining, cancellation/abort draining,
/// and context isolation across CSV, Fixed-Width, and JSONL pipe readers.
/// </summary>
internal sealed class PipePendingRead<TOwner> : IValueTaskSource<bool>, IPipeAbandonedRead
    where TOwner : class, IPipePendingReadHost
{
    private const int HANDOFF_NONE = 0;
    private const int HANDOFF_REGISTERING = 1;
    private const int HANDOFF_CONTINUE = 2;
    private const int HANDOFF_DONE_RESULT = 3;
    private const int HANDOFF_DONE_EXCEPTION = 4;
    private const int HANDOFF_ABORTED = 5;
    private const int HANDOFF_CALLBACK_ACTIVE = 6;
    private const int HANDOFF_ABORT_REQUESTED = 7;
    private const int HANDOFF_ABORT_DRAINING = 8;
    private const int HANDOFF_ABORT_DELAYED_DRAIN = 9;
    private const int HANDOFF_ABORT_DRAINING_NOTIFIED = 10;
    private const int HANDOFF_ABORT_PROBING = 11;
    private const int HANDOFF_ABORT_UNADVANCED_DRAIN = 12;

    private const int GATE_OPEN = 0;
    private const int GATE_ADVANCING = 1;
    private const int GATE_DISPOSING = 2;

    private static readonly ContextCallback registerInContext = static state =>
    {
        var self = (PipePendingRead<TOwner>)state!;
        self.readAwaiter.UnsafeOnCompleted(self.onReadCompleted);
    };

    private static readonly ContextCallback runCallbackInContext = static state =>
        ((PipePendingRead<TOwner>)state!).OnReadCompletedCore();

    private readonly TOwner owner;
    private readonly Action onReadCompleted;
    private ManualResetValueTaskSourceCore<bool> core;
    private ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter readAwaiter;
    private CancellationToken cancellationToken;
    private ExecutionContext? pendingExecutionContext;
    private bool pendingFlowSuppressed;
    private ExecutionContext? callbackExecutionContext;
    private PipeSynchronizationContextContinuation? syncContextContinuation;
    private int registeringThreadId;
    private int handoffState;
    private bool pendingResult;
    private Exception? pendingException;
    private Exception? abortedException;
    private SequencePosition unadvancedDrainedStart;
    private TaskCompletionSource? drainCompletedTcs;
    private int pipeCompletionGate;
    private int inFlight;
    private int awaitingGetResult;
    private long publishingState;
    private int publishEpoch;

    public PipePendingRead(TOwner owner)
    {
        this.owner = owner;
        onReadCompleted = OnReadCompleted;
    }

    public bool IsAborted => Volatile.Read(ref handoffState) == HANDOFF_ABORTED;
    internal bool IsInFlight => Volatile.Read(ref inFlight) != 0;
    internal bool CanReuse => Volatile.Read(ref inFlight) == 0 && Volatile.Read(ref awaitingGetResult) == 0 && IsPublishCompleteForCurrentThread();

    private bool IsPublishCompleteForCurrentThread()
    {
        long pub = Volatile.Read(ref publishingState);
        return pub == 0 || (int)(uint)pub == Environment.CurrentManagedThreadId;
    }

    public ValueTask<bool> Start(
        ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter awaiter,
        CancellationToken cancellationToken)
    {
        Volatile.Write(ref awaitingGetResult, 0);
        core.Reset();
        core.RunContinuationsAsynchronously = false;
        this.cancellationToken = cancellationToken;
        readAwaiter = awaiter;
        pendingExecutionContext = null;
        pendingFlowSuppressed = false;
        callbackExecutionContext = null;
        registeringThreadId = 0;
        abortedException = null;
        unadvancedDrainedStart = default;
        drainCompletedTcs = null;
        Volatile.Write(ref pipeCompletionGate, GATE_OPEN);
        Volatile.Write(ref handoffState, HANDOFF_NONE);
        Volatile.Write(ref inFlight, 1);
        short token = core.Version;
        if (TryRegisterAwaiterLoop(out bool result, out Exception? exception))
        {
            if (exception is not null)
            {
                CompleteException(exception);
            }
            else
            {
                CompleteResult(result);
            }
        }

        return new ValueTask<bool>(this, token);
    }

    private bool TryRegisterAwaiterLoop(out bool result, out Exception? exception)
    {
        while (true)
        {
            ExecutionContext? context = pendingExecutionContext;
            bool suppressFlow = pendingFlowSuppressed;
            pendingExecutionContext = null;
            pendingFlowSuppressed = false;
            callbackExecutionContext = context ?? (suppressFlow || ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.Capture());
            Volatile.Write(ref handoffState, HANDOFF_REGISTERING);
            Volatile.Write(ref registeringThreadId, Environment.CurrentManagedThreadId);
            try
            {
                if (context is not null)
                {
                    ExecutionContext.Run(context, registerInContext, this);
                }
                else if (suppressFlow && !ExecutionContext.IsFlowSuppressed())
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        readAwaiter.UnsafeOnCompleted(onReadCompleted);
                    }
                }
                else
                {
                    readAwaiter.UnsafeOnCompleted(onReadCompleted);
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                Volatile.Write(ref registeringThreadId, 0);
                int failedState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_REGISTERING);
                if (failedState == HANDOFF_REGISTERING)
                {
                    cancellationToken = default;
                    DrainOrDeferPendingAwaiter();
                    result = false;
                    exception = ex;
                    return true;
                }

                if (failedState == HANDOFF_CALLBACK_ACTIVE)
                {
                    abortedException = ex;
                    int activeState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_REQUESTED, HANDOFF_CALLBACK_ACTIVE);
                    if (activeState == HANDOFF_CALLBACK_ACTIVE)
                    {
                        result = false;
                        exception = null;
                        return false;
                    }

                    abortedException = null;
                    failedState = activeState;
                }

                Volatile.Write(ref handoffState, HANDOFF_NONE);
                if (failedState == HANDOFF_CONTINUE)
                {
                    continue;
                }

                readAwaiter = default;
                cancellationToken = default;
                if (failedState == HANDOFF_DONE_RESULT)
                {
                    result = pendingResult;
                    exception = null;
                    return true;
                }

                if (failedState == HANDOFF_DONE_EXCEPTION)
                {
                    exception = pendingException;
                    pendingException = null;
                    result = false;
                    return true;
                }

                result = false;
                exception = ex;
                return true;
            }

            Volatile.Write(ref registeringThreadId, 0);
            int state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_REGISTERING);
            if (state == HANDOFF_REGISTERING)
            {
                result = false;
                exception = null;
                return false;
            }

            if (state == HANDOFF_CALLBACK_ACTIVE)
            {
                state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_CALLBACK_ACTIVE);
                if (state == HANDOFF_CALLBACK_ACTIVE)
                {
                    result = false;
                    exception = null;
                    return false;
                }
            }

            Volatile.Write(ref handoffState, HANDOFF_NONE);
            if (state == HANDOFF_CONTINUE)
            {
                continue;
            }

            if (state == HANDOFF_DONE_RESULT)
            {
                result = pendingResult;
                exception = null;
                return true;
            }

            if (state == HANDOFF_DONE_EXCEPTION)
            {
                exception = pendingException;
                pendingException = null;
                result = false;
                return true;
            }

            result = false;
            exception = null;
            return false;
        }
    }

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

    private void DrainOrDeferPendingAwaiter()
    {
        if (!readAwaiter.IsCompleted)
        {
            try
            {
                owner.PipeReader.CancelPendingRead();
            }
            catch (Exception cancelEx) when (cancelEx is not StackOverflowException)
            {
                // CancelPendingRead may have signaled cancellation before throwing; still check/register drain.
            }
        }

        if (readAwaiter.IsCompleted)
        {
            if (DrainAndMarkAborted())
            {
                owner.DetachPendingRead(keepForDeferredDrain: false);
            }

            return;
        }

        // If the initial registration threw before registering, try direct unsafe and safe registration
        // while holding HANDOFF_ABORT_DRAINING so delayed completion drains immediately.
        bool bothRegistrationsFailed = false;
        try
        {
            readAwaiter.UnsafeOnCompleted(onReadCompleted);
        }
        catch (Exception reregisterEx) when (reregisterEx is not StackOverflowException)
        {
            if (!readAwaiter.IsCompleted)
            {
                try
                {
                    readAwaiter.OnCompleted(onReadCompleted);
                }
                catch (Exception fallbackEx) when (fallbackEx is not StackOverflowException)
                {
                    bothRegistrationsFailed = true;
                }
            }
        }

        if (readAwaiter.IsCompleted)
        {
            if (DrainAndMarkAborted())
            {
                owner.DetachPendingRead(keepForDeferredDrain: false);
            }

            return;
        }

        owner.DetachPendingRead(keepForDeferredDrain: true);
        PipeAbandonedReadRegistry.Register(owner.PipeReader, this);
        if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_DRAINING) != HANDOFF_ABORT_DRAINING)
        {
            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
            if (readAwaiter.IsCompleted)
            {
                if (DrainAndMarkAborted())
                {
                    owner.DetachPendingRead(keepForDeferredDrain: false);
                }

                return;
            }

            Volatile.Write(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN);
        }

        Interlocked.Exchange(ref drainCompletedTcs, null)?.TrySetResult();

        if (TryDrainCompleted())
        {
            owner.DetachPendingRead(keepForDeferredDrain: false);
            return;
        }

        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_UNADVANCED_DRAIN)
        {
            return;
        }

        if (bothRegistrationsFailed)
        {
            StartFallbackDrainPoll();
        }
    }

    private void StartFallbackDrainPoll()
    {
        PipeAbandonedReadRegistry.Register(owner.PipeReader, this);
        if (Volatile.Read(ref handoffState) == HANDOFF_ABORTED || TryDrainCompleted())
        {
            PipeAbandonedReadRegistry.Unregister(owner.PipeReader, this);
            return;
        }

        var weakSelf = new WeakReference<PipePendingRead<TOwner>>(this);
        ThreadPool.UnsafeQueueUserWorkItem(static state => _ = PollUnsubscribedReadAsync(state), weakSelf, preferLocal: false);
    }

    private static bool PollFallbackStep(WeakReference<PipePendingRead<TOwner>> weakSelf)
    {
        if (!weakSelf.TryGetTarget(out PipePendingRead<TOwner>? self))
        {
            return true;
        }

        if (Volatile.Read(ref self.handoffState) == HANDOFF_ABORTED || self.TryDrainCompleted())
        {
            PipeAbandonedReadRegistry.Unregister(self.owner.PipeReader, self);
            return true;
        }

        return false;
    }

    private static async Task PollUnsubscribedReadAsync(WeakReference<PipePendingRead<TOwner>> weakSelf)
    {
        try
        {
            for (int attempt = 0; !PollFallbackStep(weakSelf); attempt++)
            {
                await Task.Delay(attempt < 64 ? 1 : 10).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            // Never fault an unawaited background poll task.
        }
    }

    private void OnReadCompletedCore()
    {
        int entryState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CALLBACK_ACTIVE, HANDOFF_REGISTERING);
        while (entryState is HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DELAYED_DRAIN)
        {
            if (entryState is HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_PROBING)
            {
                int prev = Interlocked.CompareExchange(
                    ref handoffState,
                    HANDOFF_ABORT_DRAINING_NOTIFIED,
                    entryState);
                if (prev == entryState)
                {
                    return;
                }

                entryState = prev;
            }
            else
            {
                entryState = Interlocked.CompareExchange(
                    ref handoffState,
                    HANDOFF_ABORT_DRAINING,
                    HANDOFF_ABORT_DELAYED_DRAIN);
                if (entryState == HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    DrainAndMarkAborted();
                    return;
                }
            }
        }

        if (entryState is not (HANDOFF_REGISTERING or HANDOFF_NONE or HANDOFF_ABORT_REQUESTED))
        {
            return;
        }

        if (entryState == HANDOFF_ABORT_REQUESTED)
        {
            if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_REQUESTED) != HANDOFF_ABORT_REQUESTED)
            {
                return;
            }

            var awaiter = readAwaiter;
            readAwaiter = default;
            Exception abortEx;
            bool unadvancedDrain = false;
            try
            {
                ReadResult drained = awaiter.GetResult();
                unadvancedDrain = !TryAdvanceDrainedBufferIfOpen(drained.Buffer.Start);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Ignore drain failure and surface the original OnCompleted registration fault.
            }
            finally
            {
                abortEx = ConsumeAbortException(hasUnadvancedDrain: unadvancedDrain);
            }

            CompleteException(abortEx);
            return;
        }

        bool hasResult = false;
        bool completionResult = false;
        bool continueLoop = false;
        Exception? failure = null;
        Exception? abortFailure = null;
        try
        {
            ReadResult result = readAwaiter.GetResult();
            readAwaiter = default;
            if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
            {
                bool hasUnadvanced = !TryAdvanceDrainedBufferIfOpen(result.Buffer.Start);
                abortFailure = ConsumeAbortException(hasUnadvancedDrain: hasUnadvanced);
            }
            else
            {
                owner.ProcessPendingReadResult(result, cancellationToken);

                while (true)
                {
                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                    {
                        abortFailure = ConsumeAbortException();
                        break;
                    }

                    if (owner.TryAdvancePendingBuffered(cancellationToken, out bool hasRow))
                    {
                        cancellationToken = default;
                        pendingResult = hasRow;
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            abortFailure = ConsumeAbortException(preserveRowResult: true);
                            break;
                        }

                        hasResult = true;
                        completionResult = hasRow;
                        break;
                    }

                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                    {
                        abortFailure = ConsumeAbortException();
                        break;
                    }

                    ValueTask<ReadResult> nextRead = owner.PipeReader.ReadAsync(cancellationToken);
                    if (!nextRead.IsCompleted)
                    {
                        readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                        pendingFlowSuppressed = ExecutionContext.IsFlowSuppressed();
                        pendingExecutionContext = pendingFlowSuppressed ? null : ExecutionContext.Capture();
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CONTINUE, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        pendingExecutionContext = null;
                        pendingFlowSuppressed = false;
                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            owner.OnPendingReadAborted(preserveRowResult: false, pendingResult: false);
                            cancellationToken = default;
                            callbackExecutionContext = null;
                            Exception abortEx = abortedException!;
                            abortedException = null;
                            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                            DrainOrDeferPendingAwaiter();
                            abortFailure = abortEx;
                            break;
                        }

                        continueLoop = true;
                        break;
                    }

                    ReadResult nextResult = nextRead.Result;
                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                    {
                        bool hasUnadvanced = !TryAdvanceDrainedBufferIfOpen(nextResult.Buffer.Start);
                        abortFailure = ConsumeAbortException(hasUnadvancedDrain: hasUnadvanced);
                        break;
                    }

                    owner.ProcessPendingReadResult(nextResult, cancellationToken);
                }
            }
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            readAwaiter = default;
            cancellationToken = default;
            pendingException = ex;
            int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_EXCEPTION, HANDOFF_CALLBACK_ACTIVE);
            if (previousState == HANDOFF_CALLBACK_ACTIVE)
            {
                return;
            }

            pendingException = null;
            if (previousState == HANDOFF_ABORT_REQUESTED)
            {
                abortFailure = ConsumeAbortException();
            }
            else
            {
                failure = ex;
            }
        }

        if (abortFailure is not null)
        {
            CompleteException(abortFailure);
        }
        else if (continueLoop && TryRegisterAwaiterLoop(out bool loopResult, out Exception? loopFailure))
        {
            if (loopFailure is not null)
            {
                CompleteException(loopFailure);
            }
            else
            {
                CompleteResult(loopResult);
            }
        }
        else if (failure is not null)
        {
            CompleteException(failure);
        }
        else if (hasResult)
        {
            CompleteResult(completionResult);
        }
    }

    private void CompleteResult(bool result)
    {
        long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
        Volatile.Write(ref publishingState, publishToken);
        try
        {
            Volatile.Write(ref awaitingGetResult, 1);
            owner.OnPendingReadAwaitingGetResult();
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetResult(result);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
        }
    }

    private void CompleteException(Exception exception)
    {
        long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
        Volatile.Write(ref publishingState, publishToken);
        try
        {
            owner.OnPendingReadFaulted(exception);
            Volatile.Write(ref awaitingGetResult, 1);
            owner.OnPendingReadAwaitingGetResult();
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetException(exception);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
        }
    }

    public bool GetResult(short token)
    {
        bool releaseGate = token == core.Version &&
            Interlocked.CompareExchange(ref awaitingGetResult, 0, 1) == 1;
        try
        {
            return core.GetResult(token);
        }
        finally
        {
            if (releaseGate)
            {
                Volatile.Write(ref inFlight, 0);
                owner.OnPendingReadCompleted();
            }
        }
    }
    public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => PipeSynchronizationContextContinuation.OnCompleted(ref core, ref syncContextContinuation, continuation, state, token, flags);

    private struct CallbackScope(PipePendingRead<TOwner> owner) : IAsyncStateMachine
    {
        public readonly void MoveNext()
        {
            ExecutionContext? context = owner.callbackExecutionContext;
            owner.callbackExecutionContext = null;
            bool isInlineOnRegisteringThread = Volatile.Read(ref owner.registeringThreadId) == Environment.CurrentManagedThreadId;
            if (context is not null && !isInlineOnRegisteringThread)
            {
                ExecutionContext.Run(context, runCallbackInContext, owner);
            }
            else
            {
                owner.OnReadCompletedCore();
            }
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }
}
