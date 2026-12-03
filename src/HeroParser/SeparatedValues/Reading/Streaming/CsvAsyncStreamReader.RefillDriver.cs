using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Streaming;

public sealed partial class CsvAsyncStreamReader
{
    private enum CompletionKind : byte
    {
        None = 0,
        Result = 1,
        Exception = 2
    }

    private readonly record struct CallbackOutcome(CompletionKind Kind, bool Result, Exception? Error, bool ReleaseLease);

    private sealed partial class AsyncRefillDriver : IValueTaskSource<bool>
    {
        private const int HANDOFF_NONE = 0;
        private const int HANDOFF_REGISTERING = 1;
        private const int HANDOFF_CONTINUE = 2;
        private const int HANDOFF_DONE_RESULT = 3;
        private const int HANDOFF_DONE_EXCEPTION = 4;
        private const int HANDOFF_CALLBACK_ACTIVE = 5;
        private const int HANDOFF_ABORT_REQUESTED = 6;
        private const int HANDOFF_ABORT_DRAINING = 7;
        private const int HANDOFF_ABORT_DELAYED_DRAIN = 8;
        private const int HANDOFF_ABORT_DRAINING_NOTIFIED = 9;
        private const int HANDOFF_ABORTED = 10;
        private const int HANDOFF_ABORT_COMPLETING_DRAIN = 11;
        private const int HANDOFF_ABORT_PROBING = 12;
        private const int HANDOFF_ABORT_PROBING_NOTIFIED = 13;

        [ThreadStatic]
        private static CallbackOutcome threadCallbackOutcome;

        private static readonly ContextCallback registerInContext = static state =>
        {
            var self = (AsyncRefillDriver)state!;
            self.readAwaiter.UnsafeOnCompleted(self.onReadCompleted);
        };

        private static readonly ContextCallback runCallbackInContext = static state =>
        {
            ((AsyncRefillDriver)state!).OnReadCompletedCore(out CallbackOutcome outcome);
            threadCallbackOutcome = outcome;
        };

        private static readonly ConditionalWeakTable<Stream, List<object>> unsubscribedAbandonedReads = [];

        private readonly CsvAsyncStreamReader owner;
        private readonly Action onReadCompleted;
        private ManualResetValueTaskSourceCore<bool> core;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter readAwaiter;
        private CancellationToken cancellationToken;
        private ExecutionContext? pendingExecutionContext;
        private bool callerFlowSuppressed;
        private bool pendingFlowSuppressed;
        private ExecutionContext? callbackExecutionContext;
        private PipeSynchronizationContextContinuation? syncContextContinuation;
        private int registeringThreadId;
        private int handoffState;
        private bool pendingResult;
        private Exception? pendingException;
        private Exception? abortedException;
        private bool retired;
        private int awaitingLeaseRelease;
        private int fallbackPollNeeded;
        private int fallbackPollStarted;
        private int drainThreadId;
        private long publishingState;
        private int publishEpoch;

        public AsyncRefillDriver(CsvAsyncStreamReader owner)
        {
            this.owner = owner;
            onReadCompleted = OnReadCompleted;
        }

        public bool IsRetired => Volatile.Read(ref retired);
        public bool IsAwaitingGetResult => Volatile.Read(ref awaitingLeaseRelease) != 0;
        public bool CanReuse => !IsRetired && !IsAwaitingGetResult && IsPublishCompleteForCurrentThread();

        private bool IsPublishCompleteForCurrentThread()
        {
            long pub = Volatile.Read(ref publishingState);
            return pub == 0 || (int)(uint)pub == Environment.CurrentManagedThreadId;
        }

        public ValueTask<bool> Start(ValueTask<int> pendingRead, CancellationToken cancellationToken)
        {
            Volatile.Write(ref awaitingLeaseRelease, 0);
            core.Reset();
            core.RunContinuationsAsynchronously = false;
            this.cancellationToken = cancellationToken;
            readAwaiter = pendingRead.ConfigureAwait(false).GetAwaiter();
            callerFlowSuppressed = ExecutionContext.IsFlowSuppressed();
            pendingExecutionContext = null;
            pendingFlowSuppressed = false;
            callbackExecutionContext = null;
            abortedException = null;
            registeringThreadId = 0;
            fallbackPollNeeded = 0;
            fallbackPollStarted = 0;
            drainThreadId = 0;
            Volatile.Write(ref handoffState, HANDOFF_NONE);
            short token = core.Version;

            if (TryRegisterAwaiterLoop(out bool result, out Exception? exception, out bool releaseLease))
            {
                if (exception is not null)
                {
                    CompleteException(exception, releaseLease);
                }
                else
                {
                    CompleteResult(result, releaseLease);
                }
            }

            return new ValueTask<bool>(this, token);
        }

        public bool TryDrainAbandonedRead()
        {
            while (true)
            {
                int state = Volatile.Read(ref handoffState);
                if (state != HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_PROBING, HANDOFF_ABORT_DELAYED_DRAIN) != HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    continue;
                }

                Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
                while (!readAwaiter.IsCompleted)
                {
                    Volatile.Write(ref drainThreadId, 0);
                    int previous = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_PROBING);
                    if (previous == HANDOFF_ABORT_PROBING)
                    {
                        return false;
                    }

                    Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
                    Volatile.Write(ref handoffState, HANDOFF_ABORT_PROBING);
                }

                DrainCompletedAwaiter();
                return true;
            }
        }

        public void DrainOrWaitCompletedAbandonedRead()
        {
            SpinWait spinner = default;
            while (true)
            {
                _ = TryDrainAbandonedRead();
                int state = Volatile.Read(ref handoffState);
                if (state is not (HANDOFF_ABORT_PROBING or HANDOFF_ABORT_PROBING_NOTIFIED or HANDOFF_ABORT_COMPLETING_DRAIN))
                {
                    return;
                }

                if (Volatile.Read(ref drainThreadId) == Environment.CurrentManagedThreadId)
                {
                    return;
                }

                spinner.SpinOnce();
            }
        }

        public void StartFallbackDrainPollIfNeeded()
        {
            if (Volatile.Read(ref fallbackPollNeeded) == 0 ||
                Volatile.Read(ref handoffState) == HANDOFF_ABORTED)
            {
                return;
            }

            if (TryDrainAbandonedRead() || Volatile.Read(ref handoffState) == HANDOFF_ABORTED)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref fallbackPollStarted, 1, 0) != 0)
            {
                return;
            }

            StartFallbackDrainPoll();
        }

        private bool TryRegisterAwaiterLoop(out bool result, out Exception? exception, out bool releaseLease)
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
                    Volatile.Write(ref retired, true);
                    Volatile.Write(ref registeringThreadId, 0);
                    int failedState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_REGISTERING);
                    if (failedState == HANDOFF_REGISTERING)
                    {
                        cancellationToken = default;
                        callbackExecutionContext = null;
                        DrainOrDeferPendingAwaiter();
                        releaseLease = false;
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
                            releaseLease = false;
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
                    callbackExecutionContext = null;
                    releaseLease = true;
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
                    releaseLease = false;
                    result = false;
                    exception = null;
                    return false;
                }

                if (state == HANDOFF_CALLBACK_ACTIVE)
                {
                    state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_CALLBACK_ACTIVE);
                    if (state == HANDOFF_CALLBACK_ACTIVE)
                    {
                        releaseLease = false;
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

                releaseLease = true;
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

                releaseLease = false;
                result = false;
                exception = null;
                return false;
            }
        }

        public bool GetResult(short token)
        {
            bool releaseLease = token == core.Version &&
                Interlocked.CompareExchange(ref awaitingLeaseRelease, 0, 1) == 1;
            try
            {
                bool result = core.GetResult(token);
                owner.ThrowIfDisposed();
                return result;
            }
            finally
            {
                if (releaseLease)
                {
                    owner.ClearAwaitingGetResult();
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => PipeSynchronizationContextContinuation.OnCompleted(ref core, ref syncContextContinuation, continuation, state, token, flags);

        private readonly struct CallbackScope(AsyncRefillDriver owner) : IAsyncStateMachine
        {
            public void MoveNext()
            {
                ExecutionContext? context = owner.callbackExecutionContext;
                owner.callbackExecutionContext = null;
                bool isInlineOnRegisteringThread = Volatile.Read(ref owner.registeringThreadId) == Environment.CurrentManagedThreadId;
                CallbackOutcome outcome;
                if (context is not null && !isInlineOnRegisteringThread)
                {
                    CallbackOutcome previousOutcome = threadCallbackOutcome;
                    threadCallbackOutcome = default;
                    try
                    {
                        ExecutionContext.Run(context, runCallbackInContext, owner);
                        outcome = threadCallbackOutcome;
                    }
                    finally
                    {
                        threadCallbackOutcome = previousOutcome;
                    }
                }
                else
                {
                    owner.OnReadCompletedCore(out outcome);
                }

                switch (outcome.Kind)
                {
                    case CompletionKind.Result:
                        owner.CompleteResult(outcome.Result, outcome.ReleaseLease);
                        break;
                    case CompletionKind.Exception:
                        owner.CompleteException(outcome.Error!, outcome.ReleaseLease);
                        break;
                    case CompletionKind.None:
                    default:
                        break;
                }
            }

            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }
    }
}
