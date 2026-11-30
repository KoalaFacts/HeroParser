using System.Threading.Tasks.Sources;

namespace HeroParser;

internal sealed class PipeSynchronizationContextContinuation
{
    private const int SLOT_FREE = 0;
    private const int SLOT_ARMED = 1;
    private const int SLOT_CLAIMING = 2;
    private const int SLOT_POISONED_ARMED = 3;
    private const int SLOT_POISONED_DONE = 4;
    private const int SLOT_ARMING = 5;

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

    private SynchronizationContext? syncContext;
    private Action<object?>? continuation;
    private object? state;
    private bool flowExecutionContext;
    private int slotState;
    private long epoch;

    private PipeSynchronizationContextContinuation(
        SynchronizationContext syncContext,
        Action<object?> continuation,
        object? state,
        bool flowExecutionContext)
    {
        this.syncContext = syncContext;
        this.continuation = continuation;
        this.state = state;
        this.flowExecutionContext = flowExecutionContext;
        slotState = SLOT_ARMED;
        epoch = 1;
    }

    private bool IsPoisoned => Volatile.Read(ref slotState) is SLOT_POISONED_ARMED or SLOT_POISONED_DONE;

    private bool TryArm(
        SynchronizationContext syncCtx,
        Action<object?> cont,
        object? contState,
        bool flow)
    {
        if (Interlocked.CompareExchange(ref slotState, SLOT_ARMING, SLOT_FREE) != SLOT_FREE)
        {
            return false;
        }

        syncContext = syncCtx;
        continuation = cont;
        state = contState;
        flowExecutionContext = flow;
        Volatile.Write(ref epoch, Volatile.Read(ref epoch) + 1);
        Volatile.Write(ref slotState, SLOT_ARMED);
        return true;
    }

    internal static void OnCompleted(
        ref ManualResetValueTaskSourceCore<bool> core,
        ref PipeSynchronizationContextContinuation? reusableSlot,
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
        PipeSynchronizationContextContinuation? item = reusableSlot;
        if (item is null || !item.TryArm(syncCtx, continuation, state, flowExecutionContext))
        {
            var created = new PipeSynchronizationContextContinuation(syncCtx, continuation, state, flowExecutionContext);
            if (item is null || item.IsPoisoned)
            {
                reusableSlot = created;
            }

            item = created;
        }

        core.OnCompleted(
            invokeWrapped,
            item,
            token,
            flags & ~ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
    }

    private void Dispatch()
    {
        long myEpoch = Volatile.Read(ref epoch);
        SynchronizationContext ctx = syncContext!;
        bool flow = flowExecutionContext;
        try
        {
            ctx.Post(postCallback, this);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (Volatile.Read(ref epoch) != myEpoch)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref slotState, SLOT_POISONED_ARMED, SLOT_ARMED) != SLOT_ARMED)
            {
                return;
            }

            if (flow)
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
        int prev = Interlocked.CompareExchange(ref slotState, SLOT_CLAIMING, SLOT_ARMED);
        if (prev == SLOT_ARMED)
        {
            Action<object?> cont = continuation!;
            object? contState = state;
            syncContext = null;
            continuation = null;
            state = null;
            Volatile.Write(ref slotState, SLOT_FREE);
            cont(contState);
            return;
        }

        if (prev == SLOT_POISONED_ARMED &&
            Interlocked.CompareExchange(ref slotState, SLOT_POISONED_DONE, SLOT_POISONED_ARMED) == SLOT_POISONED_ARMED)
        {
            Action<object?> cont = continuation!;
            object? contState = state;
            syncContext = null;
            continuation = null;
            state = null;
            cont(contState);
        }
    }
}
