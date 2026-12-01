using System.Threading.Tasks.Sources;

namespace HeroParser;

internal sealed class PipeSynchronizationContextContinuation
{
    private const int SLOT_FREE = 0;
    private const int SLOT_ARMING = 1;
    private const int SLOT_ARMED = 2;
    private const int SLOT_CLAIMING = 3;
    private const int SLOT_POISONED_ARMED = 4;
    private const int SLOT_POISONED_DONE = 5;
    private const long STATE_MASK = 0b111L;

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
    private long stateAndEpoch;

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
        stateAndEpoch = Pack(1, SLOT_ARMED);
    }

    private static long Pack(long epoch, int state) => (epoch << 3) | (uint)state;
    private static int UnpackState(long packed) => (int)(packed & STATE_MASK);
    private static long UnpackEpoch(long packed) => packed >>> 3;

    private bool IsPoisoned => UnpackState(Volatile.Read(ref stateAndEpoch)) is SLOT_POISONED_ARMED or SLOT_POISONED_DONE;

    private bool TryArm(
        SynchronizationContext syncCtx,
        Action<object?> cont,
        object? contState,
        bool flow)
    {
        long current = Volatile.Read(ref stateAndEpoch);
        if (UnpackState(current) != SLOT_FREE)
        {
            return false;
        }

        long nextEpoch = UnpackEpoch(current) + 1;
        if (Interlocked.CompareExchange(ref stateAndEpoch, Pack(nextEpoch, SLOT_ARMING), current) != current)
        {
            return false;
        }

        syncContext = syncCtx;
        continuation = cont;
        state = contState;
        flowExecutionContext = flow;
        Volatile.Write(ref stateAndEpoch, Pack(nextEpoch, SLOT_ARMED));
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
        long armedSnapshot = Volatile.Read(ref stateAndEpoch);
        long myEpoch = UnpackEpoch(armedSnapshot);
        SynchronizationContext ctx = syncContext!;
        bool flow = flowExecutionContext;
        try
        {
            ctx.Post(postCallback, this);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            long expectedArmed = Pack(myEpoch, SLOT_ARMED);
            if (Interlocked.CompareExchange(ref stateAndEpoch, Pack(myEpoch, SLOT_POISONED_ARMED), expectedArmed) != expectedArmed)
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
        while (true)
        {
            long current = Volatile.Read(ref stateAndEpoch);
            int currentState = UnpackState(current);
            long currentEpoch = UnpackEpoch(current);

            if (currentState == SLOT_ARMED)
            {
                if (Interlocked.CompareExchange(ref stateAndEpoch, Pack(currentEpoch, SLOT_CLAIMING), current) != current)
                {
                    continue;
                }

                Action<object?> cont = continuation!;
                object? contState = state;
                syncContext = null;
                continuation = null;
                state = null;
                Volatile.Write(ref stateAndEpoch, Pack(currentEpoch, SLOT_FREE));
                cont(contState);
                return;
            }

            if (currentState == SLOT_POISONED_ARMED)
            {
                if (Interlocked.CompareExchange(ref stateAndEpoch, Pack(currentEpoch, SLOT_POISONED_DONE), current) != current)
                {
                    continue;
                }

                Action<object?> cont = continuation!;
                object? contState = state;
                syncContext = null;
                continuation = null;
                state = null;
                cont(contState);
                return;
            }

            return;
        }
    }
}
