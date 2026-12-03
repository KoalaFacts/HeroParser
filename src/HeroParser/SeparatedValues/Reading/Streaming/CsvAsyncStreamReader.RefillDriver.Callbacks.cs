using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Streaming;

public sealed partial class CsvAsyncStreamReader
{
    private sealed partial class AsyncRefillDriver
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
                                owner.CompleteStreamRead(read);
                            }
                            catch (Exception commitEx) when (commitEx is not StackOverflowException)
                            {
                                // Preserve the registration exception while keeping buffer/EOF state consistent.
                            }
                        }

                        outcome = new CallbackOutcome(CompletionKind.Exception, false, ConsumeAbortException(), ReleaseLease: true);
                        return;
                    }

                    owner.ThrowIfDisposed();
                    owner.CompleteStreamRead(read);

                    if (owner.TryMoveNextOrStartRead(cancellationToken, out bool hasRow, out ValueTask<int> nextRead))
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
                            owner.PublishDeferredResultIfLive(hasRow);
                            Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, ConsumeAbortException(), ReleaseLease: true);
                            return;
                        }

                        outcome = new CallbackOutcome(CompletionKind.Result, hasRow, Error: null, ReleaseLease: true);
                        return;
                    }

                    if (!nextRead.IsCompleted)
                    {
                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                            cancellationToken = default;
                            callbackExecutionContext = null;
                            Exception abortFailure = ConsumeAbortException();
                            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                            DrainOrDeferPendingAwaiter();
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, abortFailure, ReleaseLease: false);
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
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, abortFailure, ReleaseLease: false);
                            return;
                        }

                        pendingExecutionContext = null;
                        pendingFlowSuppressed = false;
                        if (TryRegisterAwaiterLoop(out bool loopResult, out Exception? loopFailure, out bool loopReleaseLease))
                        {
                            outcome = loopFailure is not null
                                ? new CallbackOutcome(CompletionKind.Exception, false, loopFailure, loopReleaseLease)
                                : new CallbackOutcome(CompletionKind.Result, loopResult, Error: null, loopReleaseLease);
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
                    outcome = new CallbackOutcome(CompletionKind.Exception, false, ConsumeAbortException(), ReleaseLease: true);
                    return;
                }

                outcome = new CallbackOutcome(CompletionKind.Exception, false, ex, ReleaseLease: true);
                return;
            }
        }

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

        private readonly struct DrainScope(AsyncRefillDriver driver) : IAsyncStateMachine
        {
            public void MoveNext()
            {
                var awaiter = driver.readAwaiter;
                driver.readAwaiter = default;
                driver.callbackExecutionContext = null;
                try
                {
                    int read = awaiter.GetResult();
                    if ((Volatile.Read(ref driver.owner.leaseState) & LEASE_DISPOSED_BIT) == 0)
                    {
                        driver.owner.CompleteStreamRead(read);
                    }
                }
                catch (Exception drainEx) when (drainEx is not StackOverflowException)
                {
                    // Ignore drain failure; the registration fault was already surfaced.
                }
                finally
                {
                    driver.UntrackUnsubscribedAbandonedRead();
                    try
                    {
                        driver.owner.ExitActiveOperation();
                    }
                    finally
                    {
                        Volatile.Write(ref driver.drainThreadId, 0);
                        Volatile.Write(ref driver.handoffState, HANDOFF_ABORTED);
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
            List<object> bucket = unsubscribedAbandonedReads.GetOrCreateValue(owner.stream);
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
            if (unsubscribedAbandonedReads.TryGetValue(owner.stream, out List<object>? bucket))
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

            var weakSelf = new WeakReference<AsyncRefillDriver>(this);
            ThreadPool.UnsafeQueueUserWorkItem(static state => _ = PollUnsubscribedReadAsync(state), weakSelf, preferLocal: false);
        }

        private static bool PollFallbackStep(WeakReference<AsyncRefillDriver> weakSelf)
        {
            if (!weakSelf.TryGetTarget(out AsyncRefillDriver? self))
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

        private static async Task PollUnsubscribedReadAsync(WeakReference<AsyncRefillDriver> weakSelf)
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
                    core.SetException(new ObjectDisposedException(nameof(CsvAsyncStreamReader)));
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
    }
}
