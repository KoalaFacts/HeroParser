using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser;

internal sealed partial class PipePendingRead<TOwner>
    where TOwner : class, IPipePendingReadHost
{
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

}
