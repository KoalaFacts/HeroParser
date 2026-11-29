using System.Threading.Tasks.Sources;

namespace HeroParser;

internal static class PipeValueTaskScheduling
{
    private static readonly SendOrPostCallback postCallback = static state =>
    {
        var item = (SyncContextContinuation)state!;
        item.Continuation(item.State);
    };

    private static readonly Action<object?> fallbackCallback = static state =>
    {
        var item = (SyncContextContinuation)state!;
        item.Continuation(item.State);
    };

    private static readonly Action<object?> invokeWrapped = static state =>
    {
        var item = (SyncContextContinuation)state!;
        try
        {
            item.SyncContext.Post(postCallback, item);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (item.FlowExecutionContext)
            {
                ThreadPool.QueueUserWorkItem(fallbackCallback, item, preferLocal: false);
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(fallbackCallback, item, preferLocal: false);
            }
        }
    };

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
            new SyncContextContinuation(syncCtx, continuation, state, flowExecutionContext),
            token,
            flags & ~ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
    }

    private sealed class SyncContextContinuation(
        SynchronizationContext syncContext,
        Action<object?> continuation,
        object? state,
        bool flowExecutionContext)
    {
        public readonly SynchronizationContext SyncContext = syncContext;
        public readonly Action<object?> Continuation = continuation;
        public readonly object? State = state;
        public readonly bool FlowExecutionContext = flowExecutionContext;
    }
}
