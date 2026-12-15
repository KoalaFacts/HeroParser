using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
    private sealed partial class SteadyStateRefillSource
    {
        private bool TryRegisterAwaiterLoop(out bool result, out Exception? exception, out bool releaseLease)
        {
            while (true)
            {
                ExecutionContext? context = pendingExecutionContext;
                bool suppressFlow = pendingFlowSuppressed;
                pendingExecutionContext = null;
                pendingFlowSuppressed = false;
                bool effectiveSuppressFlow = callerFlowSuppressed || suppressFlow || (context is null && ExecutionContext.IsFlowSuppressed());
                callbackFlowSuppressed = effectiveSuppressFlow;
                callbackExecutionContext = effectiveSuppressFlow ? null : (context ?? ExecutionContext.Capture());
                Volatile.Write(ref handoffState, HANDOFF_REGISTERING);
                Volatile.Write(ref registeringThreadId, Environment.CurrentManagedThreadId);
                try
                {
                    if (context is not null)
                    {
                        ExecutionContext.Run(context, registerInContext, this);
                    }
                    else if (effectiveSuppressFlow && !ExecutionContext.IsFlowSuppressed())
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
                        callbackFlowSuppressed = false;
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

                    if (failedState == HANDOFF_CAP_FALLBACK)
                    {
                        releaseLease = false;
                        result = false;
                        exception = null;
                        return false;
                    }

                    Volatile.Write(ref handoffState, HANDOFF_NONE);
                    if (failedState == HANDOFF_CONTINUE)
                    {
                        continue;
                    }

                    readAwaiter = default;
                    cancellationToken = default;
                    callbackExecutionContext = null;
                    callbackFlowSuppressed = false;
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

                if (state == HANDOFF_CAP_FALLBACK)
                {
                    releaseLease = false;
                    result = false;
                    exception = null;
                    return false;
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

    }
}
