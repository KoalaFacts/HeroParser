using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
    private sealed partial class SteadyStateRefillSource
    {
        private Exception ConsumeAbortException()
        {
            Volatile.Write(ref retired, true);
            cancellationToken = default;
            callbackExecutionContext = null;
            Exception abortEx = abortedException!;
            abortedException = null;
            return abortEx;
        }

        private void DrainCompletedAwaiter()
        {
            Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
            Volatile.Write(ref handoffState, HANDOFF_ABORT_COMPLETING_DRAIN);
            var scope = new DrainScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
        }

        private readonly struct DrainScope(SteadyStateRefillSource source) : IAsyncStateMachine
        {
            public void MoveNext()
            {
                var awaiter = source.readAwaiter;
                source.readAwaiter = default;
                source.callbackExecutionContext = null;
                try
                {
                    int read = awaiter.GetResult();
                    if ((Volatile.Read(ref source.owner.leaseState) & LEASE_DISPOSED_BIT) == 0)
                    {
                        source.owner.CompleteSteadyByteRead(read, CancellationToken.None);
                    }
                }
                catch (Exception drainEx) when (drainEx is not StackOverflowException)
                {
                    // Ignore drain failure; the registration fault was already surfaced.
                }
                finally
                {
                    source.UntrackUnsubscribedAbandonedRead();
                    try
                    {
                        source.owner.ExitActiveOperation();
                    }
                    finally
                    {
                        Volatile.Write(ref source.drainThreadId, 0);
                        Volatile.Write(ref source.handoffState, HANDOFF_ABORTED);
                    }
                }
            }

            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }

        private void DrainOrDeferPendingAwaiter()
        {
            Volatile.Write(ref retired, true);
            if (readAwaiter.IsCompleted)
            {
                DrainCompletedAwaiter();
                return;
            }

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
                DrainCompletedAwaiter();
                return;
            }

            if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_DRAINING) != HANDOFF_ABORT_DRAINING)
            {
                Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                if (readAwaiter.IsCompleted)
                {
                    DrainCompletedAwaiter();
                    return;
                }

                Volatile.Write(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN);
            }

            if (TryDrainAbandonedRead())
            {
                return;
            }

            if (bothRegistrationsFailed)
            {
                _ = Interlocked.Exchange(ref fallbackPollNeeded, 1);
                if ((Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) != 0)
                {
                    StartFallbackDrainPollIfNeeded();
                }
            }
        }

        private void TrackUnsubscribedAbandonedRead()
        {
            List<object> bucket = unsubscribedAbandonedReads.GetOrCreateValue(owner.countingStream.InnerStream);
            lock (bucket)
            {
                if (!bucket.Contains(this))
                {
                    bucket.Add(this);
                }
            }
        }

        private void UntrackUnsubscribedAbandonedRead()
        {
            if (unsubscribedAbandonedReads.TryGetValue(owner.countingStream.InnerStream, out List<object>? bucket))
            {
                lock (bucket)
                {
                    _ = bucket.Remove(this);
                }
            }
        }

        private void StartFallbackDrainPoll()
        {
            TrackUnsubscribedAbandonedRead();
            if (Volatile.Read(ref handoffState) == HANDOFF_ABORTED || TryDrainAbandonedRead())
            {
                UntrackUnsubscribedAbandonedRead();
                return;
            }

            var weakSelf = new WeakReference<SteadyStateRefillSource>(this);
            ThreadPool.UnsafeQueueUserWorkItem(static state => _ = PollUnsubscribedReadAsync(state), weakSelf, preferLocal: false);
        }

        private static bool PollFallbackStep(WeakReference<SteadyStateRefillSource> weakSelf)
        {
            if (!weakSelf.TryGetTarget(out SteadyStateRefillSource? self))
            {
                return true;
            }

            if (Volatile.Read(ref self.handoffState) == HANDOFF_ABORTED || self.TryDrainAbandonedRead())
            {
                self.UntrackUnsubscribedAbandonedRead();
                return true;
            }

            return false;
        }

        private static async Task PollUnsubscribedReadAsync(WeakReference<SteadyStateRefillSource> weakSelf)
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

        private void StartCapFallback(CancellationToken capToken, ExecutionContext? context, bool suppressFlow)
        {
            if (suppressFlow)
            {
                if (!ExecutionContext.IsFlowSuppressed())
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        _ = CompleteAfterCapFallbackAsync(capToken);
                    }
                }
                else
                {
                    _ = CompleteAfterCapFallbackAsync(capToken);
                }
            }
            else if (context is not null)
            {
                pendingCapToken = capToken;
                ExecutionContext.Run(context, startCapFallbackInContext, this);
            }
            else
            {
                _ = CompleteAfterCapFallbackAsync(capToken);
            }
        }

        private async Task CompleteAfterCapFallbackAsync(CancellationToken capToken)
        {
            try
            {
                bool result = await owner.MoveNextLineBasedAsync(capToken).ConfigureAwait(false);
                CompleteResult(result, releaseLease: true);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                CompleteException(ex, releaseLease: true);
            }
        }

    }
}
