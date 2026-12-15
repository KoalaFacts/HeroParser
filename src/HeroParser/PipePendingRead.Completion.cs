using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser;

internal sealed partial class PipePendingRead<TOwner>
    where TOwner : class, IPipePendingReadHost
{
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
