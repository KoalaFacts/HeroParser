using System.Threading.Tasks.Sources;

namespace HeroParser;

internal sealed class PipeSynchronizationContextContinuation(
    SynchronizationContext syncContext,
    Action<object?> continuation,
    object? state,
    bool flowExecutionContext)
{
    private static readonly SendOrPostCallback postCallback = static state =>
    {
        var item = (PipeSynchronizationContextContinuation)state!;
        item.InvokeOnce();
    };

    private static readonly Action<object?> fallbackCallback = static state =>
    {
        var item = (PipeSynchronizationContextContinuation)state!;
        item.InvokeOnce();
    };

    private static readonly Action<object?> invokeWrapped = static state =>
    {
        var item = (PipeSynchronizationContextContinuation)state!;
        item.Dispatch();
    };

    private readonly SynchronizationContext syncContext = syncContext;
    private readonly Action<object?> continuation = continuation;
    private readonly object? state = state;
    private readonly bool flowExecutionContext = flowExecutionContext;
    private int invoked;

    internal static void OnCompleted(
        ref ManualResetValueTaskSourceCore<bool> core,
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        if ((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) == 0 ||
            SynchronizationContext.Current is not { } syncCtx ||
            syncCtx.GetType() == typeof(SynchronizationContext))
        {
            core.OnCompleted(continuation, state, token, flags);
            return;
        }

        bool flowExecutionContext = (flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0;
        core.OnCompleted(
            invokeWrapped,
            new PipeSynchronizationContextContinuation(syncCtx, continuation, state, flowExecutionContext),
            token,
            flags & ~ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
    }

    private void Dispatch()
    {
        try
        {
            syncContext.Post(postCallback, this);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (Volatile.Read(ref invoked) != 0)
            {
                return;
            }

            if (flowExecutionContext)
            {
                ThreadPool.QueueUserWorkItem(fallbackCallback, this, preferLocal: false);
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(fallbackCallback, this, preferLocal: false);
            }
        }
    }

    private void InvokeOnce()
    {
        if (Interlocked.Exchange(ref invoked, 1) == 0)
        {
            continuation(state);
        }
    }
}
