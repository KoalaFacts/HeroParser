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
internal sealed partial class PipePendingRead<TOwner> : IValueTaskSource<bool>, IPipeAbandonedRead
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

}
