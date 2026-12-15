using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
    private sealed partial class SteadyStateRefillSource
    {
        private void OnReadCompleted()
        {
            var scope = new CallbackScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
        }

        private void OnReadCompletedCore(out CallbackOutcome outcome)
        {
            outcome = default;

            int initialState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CALLBACK_ACTIVE, HANDOFF_REGISTERING);
            while (initialState is HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DELAYED_DRAIN)
            {
                if (initialState == HANDOFF_ABORT_DRAINING)
                {
                    int prev = Interlocked.CompareExchange(
                        ref handoffState,
                        HANDOFF_ABORT_DRAINING_NOTIFIED,
                        HANDOFF_ABORT_DRAINING);
                    if (prev == HANDOFF_ABORT_DRAINING)
                    {
                        return;
                    }

                    initialState = prev;
                }
                else if (initialState == HANDOFF_ABORT_PROBING)
                {
                    int prev = Interlocked.CompareExchange(
                        ref handoffState,
                        HANDOFF_ABORT_PROBING_NOTIFIED,
                        HANDOFF_ABORT_PROBING);
                    if (prev == HANDOFF_ABORT_PROBING)
                    {
                        return;
                    }

                    initialState = prev;
                }
                else
                {
                    _ = TryDrainAbandonedRead();
                    return;
                }
            }

            if (initialState is not (HANDOFF_REGISTERING or HANDOFF_NONE))
            {
                return;
            }

            try
            {
                int read = readAwaiter.GetResult();
                readAwaiter = default;

                while (true)
                {
                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED &&
                        Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORTED, HANDOFF_ABORT_REQUESTED) == HANDOFF_ABORT_REQUESTED)
                    {
                        if ((Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) == 0)
                        {
                            try
                            {
                                owner.CompleteSteadyByteRead(read, CancellationToken.None);
                            }
                            catch (Exception commitEx) when (commitEx is not StackOverflowException)
                            {
                                // Preserve the primary registration exception.
                            }
                        }

                        outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, ConsumeAbortException(), ReleaseLease: true, CancellationToken.None);
                        return;
                    }

                    owner.CompleteSteadyByteRead(read, cancellationToken);

                    if (owner.TryMoveNextSteadyState(cancellationToken, allowStreamRead: true, out bool hasRow, out ValueTask<int> nextRead, out bool useCapFallback))
                    {
                        owner.ThrowIfDisposed();
                        cancellationToken = default;
                        pendingResult = hasRow;
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            owner.hasDeferredResult = true;
                            owner.deferredResult = hasRow;
                            owner.hasCurrent = false;
                            Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, ConsumeAbortException(), ReleaseLease: true, CancellationToken.None);
                            return;
                        }

                        outcome = new CallbackOutcome(CompletionKind.Result, hasRow, 0, Error: null, ReleaseLease: true, CancellationToken.None);
                        return;
                    }

                    if (useCapFallback)
                    {
                        owner.lineScanned = 0;
                        CancellationToken capToken = cancellationToken;
                        cancellationToken = default;
                        Volatile.Write(ref retired, true);
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CAP_FALLBACK, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, ConsumeAbortException(), ReleaseLease: true, CancellationToken.None);
                            return;
                        }

                        outcome = new CallbackOutcome(CompletionKind.CapFallback, false, 0, Error: null, ReleaseLease: false, CapToken: capToken);
                        return;
                    }

                    if (!nextRead.IsCompleted)
                    {
                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                            cancellationToken = default;
                            callbackExecutionContext = null;
                            callbackFlowSuppressed = false;
                            Exception abortFailure = ConsumeAbortException();
                            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                            DrainOrDeferPendingAwaiter();
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, abortFailure, ReleaseLease: false, CancellationToken.None);
                            return;
                        }

                        readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                        pendingFlowSuppressed = callerFlowSuppressed || ExecutionContext.IsFlowSuppressed();
                        pendingExecutionContext = pendingFlowSuppressed ? null : ExecutionContext.Capture();
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CONTINUE, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            pendingExecutionContext = null;
                            pendingFlowSuppressed = false;
                            cancellationToken = default;
                            callbackExecutionContext = null;
                            Exception abortFailure = ConsumeAbortException();
                            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                            DrainOrDeferPendingAwaiter();
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, abortFailure, ReleaseLease: false, CancellationToken.None);
                            return;
                        }

                        pendingExecutionContext = null;
                        pendingFlowSuppressed = false;
                        if (TryRegisterAwaiterLoop(out bool loopResult, out Exception? loopFailure, out bool loopReleaseLease))
                        {
                            outcome = loopFailure is not null
                                ? new CallbackOutcome(CompletionKind.Exception, false, 0, loopFailure, loopReleaseLease, CancellationToken.None)
                                : new CallbackOutcome(CompletionKind.Result, loopResult, 0, Error: null, loopReleaseLease, CancellationToken.None);
                        }

                        return;
                    }

                    read = nextRead.GetAwaiter().GetResult();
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
                    Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                    outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, ConsumeAbortException(), ReleaseLease: true, CancellationToken.None);
                    return;
                }

                outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, ex, ReleaseLease: true, CancellationToken.None);
                return;
            }
        }

        private void CompleteResult(bool result, bool releaseLease)
        {
            long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
            Volatile.Write(ref publishingState, publishToken);
            try
            {
                bool disposed;
                if (releaseLease)
                {
                    Volatile.Write(ref awaitingLeaseRelease, 1);
                    if (!owner.TryCompleteActiveOperationAwaitingGetResult())
                    {
                        Volatile.Write(ref awaitingLeaseRelease, 0);
                        disposed = true;
                    }
                    else
                    {
                        disposed = false;
                    }
                }
                else
                {
                    Volatile.Write(ref awaitingLeaseRelease, 0);
                    disposed = (Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) != 0;
                }

                core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                if (disposed)
                {
                    core.SetException(new ObjectDisposedException(nameof(FixedWidthAsyncStreamReader)));
                }
                else
                {
                    core.SetResult(result);
                }
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
            }
        }

        private void CompleteException(Exception exception, bool releaseLease)
        {
            long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
            Volatile.Write(ref publishingState, publishToken);
            try
            {
                if (releaseLease)
                {
                    Volatile.Write(ref awaitingLeaseRelease, 1);
                    if (!owner.TryCompleteActiveOperationAwaitingGetResult())
                    {
                        Volatile.Write(ref awaitingLeaseRelease, 0);
                    }
                }
                else
                {
                    Volatile.Write(ref awaitingLeaseRelease, 0);
                }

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

        private readonly struct CallbackScope(SteadyStateRefillSource owner) : IAsyncStateMachine
        {
            public void MoveNext()
            {
                ExecutionContext? context = owner.callbackExecutionContext;
                bool suppressFlow = owner.callbackFlowSuppressed;
                owner.callbackExecutionContext = null;
                owner.callbackFlowSuppressed = false;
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
                    case CompletionKind.CapFallback:
                        owner.StartCapFallback(outcome.CapToken, context, suppressFlow);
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
