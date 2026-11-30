using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
    private enum CompletionKind : byte
    {
        None = 0,
        Result = 1,
        Exception = 2,
        CapFallback = 3
    }

    private readonly record struct CallbackOutcome(
        CompletionKind Kind,
        bool Result,
        int IntResult,
        Exception? Error,
        bool ReleaseLease,
        CancellationToken CapToken);

    private sealed class RawByteReadSource : IValueTaskSource<int>
    {
        private const int HANDOFF_NONE = 0;
        private const int HANDOFF_REGISTERING = 1;
        private const int HANDOFF_DONE_RESULT = 2;
        private const int HANDOFF_DONE_EXCEPTION = 3;
        private const int HANDOFF_CALLBACK_ACTIVE = 4;
        private const int HANDOFF_ABORT_REQUESTED = 5;
        private const int HANDOFF_ABORT_DRAINING = 6;
        private const int HANDOFF_ABORT_DELAYED_DRAIN = 7;
        private const int HANDOFF_ABORT_DRAINING_NOTIFIED = 8;
        private const int HANDOFF_ABORTED = 9;
        private const int HANDOFF_ABORT_COMPLETING_DRAIN = 10;
        private const int HANDOFF_ABORT_PROBING = 11;
        private const int HANDOFF_ABORT_PROBING_NOTIFIED = 12;

        [ThreadStatic]
        private static CallbackOutcome threadCallbackOutcome;

        private static readonly ContextCallback runCallbackInContext = static state =>
        {
            ((RawByteReadSource)state!).OnReadCompletedCore(out CallbackOutcome outcome);
            threadCallbackOutcome = outcome;
        };

        private static readonly ConditionalWeakTable<Stream, List<object>> unsubscribedAbandonedReads = [];

        private readonly FixedWidthAsyncStreamReader owner;
        private readonly Action onReadCompleted;
        private ManualResetValueTaskSourceCore<int> core;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter readAwaiter;
        private ExecutionContext? callbackExecutionContext;
        private int destinationOffset;
        private int registeringThreadId;
        private int handoffState;
        private int pendingResult;
        private Exception? pendingException;
        private Exception? abortedException;
        private bool retired;
        private int awaitingLeaseRelease;
        private int fallbackPollNeeded;
        private int fallbackPollStarted;
        private int drainThreadId;
        private long publishingState;
        private int publishEpoch;

        public RawByteReadSource(FixedWidthAsyncStreamReader owner)
        {
            this.owner = owner;
            onReadCompleted = OnReadCompleted;
        }

        public bool IsRetired => Volatile.Read(ref retired);
        public bool IsAwaitingGetResult => Volatile.Read(ref awaitingLeaseRelease) != 0;
        public bool CanReuse => !IsRetired && !IsAwaitingGetResult && IsPublishCompleteForCurrentThread();

        private bool IsPublishCompleteForCurrentThread()
        {
            long pub = Volatile.Read(ref publishingState);
            return pub == 0 || (int)(uint)pub == Environment.CurrentManagedThreadId;
        }

        public ValueTask<int> Start(ValueTask<int> pendingRead, int destinationOffset)
        {
            owner.IncrementActiveLease();
            Volatile.Write(ref awaitingLeaseRelease, 0);
            core.Reset();
            core.RunContinuationsAsynchronously = false;
            this.destinationOffset = destinationOffset;
            readAwaiter = pendingRead.ConfigureAwait(false).GetAwaiter();
            callbackExecutionContext = null;
            abortedException = null;
            registeringThreadId = 0;
            fallbackPollNeeded = 0;
            fallbackPollStarted = 0;
            drainThreadId = 0;
            Volatile.Write(ref handoffState, HANDOFF_NONE);
            short token = core.Version;

            if (TryRegisterAwaiter(out int result, out Exception? exception, out bool releaseLease))
            {
                if (exception is not null)
                {
                    CompleteException(exception, releaseLease);
                }
                else
                {
                    CompleteResult(result, releaseLease);
                }
            }

            return new ValueTask<int>(this, token);
        }

        public bool TryDrainAbandonedRead()
        {
            while (true)
            {
                int state = Volatile.Read(ref handoffState);
                if (state != HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_PROBING, HANDOFF_ABORT_DELAYED_DRAIN) != HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    continue;
                }

                Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
                while (!readAwaiter.IsCompleted)
                {
                    Volatile.Write(ref drainThreadId, 0);
                    int previous = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_PROBING);
                    if (previous == HANDOFF_ABORT_PROBING)
                    {
                        return false;
                    }

                    Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
                    Volatile.Write(ref handoffState, HANDOFF_ABORT_PROBING);
                }

                DrainCompletedAwaiter();
                return true;
            }
        }

        public void DrainOrWaitCompletedAbandonedRead()
        {
            SpinWait spinner = default;
            while (true)
            {
                _ = TryDrainAbandonedRead();
                int state = Volatile.Read(ref handoffState);
                if (state is not (HANDOFF_ABORT_PROBING or HANDOFF_ABORT_PROBING_NOTIFIED or HANDOFF_ABORT_COMPLETING_DRAIN))
                {
                    return;
                }

                if (Volatile.Read(ref drainThreadId) == Environment.CurrentManagedThreadId)
                {
                    return;
                }

                spinner.SpinOnce();
            }
        }

        public void StartFallbackDrainPollIfNeeded()
        {
            if (Volatile.Read(ref fallbackPollNeeded) == 0 ||
                Volatile.Read(ref handoffState) == HANDOFF_ABORTED)
            {
                return;
            }

            if (TryDrainAbandonedRead() || Volatile.Read(ref handoffState) == HANDOFF_ABORTED)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref fallbackPollStarted, 1, 0) != 0)
            {
                return;
            }

            StartFallbackDrainPoll();
        }

        private bool TryRegisterAwaiter(out int result, out Exception? exception, out bool releaseLease)
        {
            ExecutionContext? context = ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.Capture();
            callbackExecutionContext = context;
            Volatile.Write(ref handoffState, HANDOFF_REGISTERING);
            Volatile.Write(ref registeringThreadId, Environment.CurrentManagedThreadId);
            try
            {
                readAwaiter.UnsafeOnCompleted(onReadCompleted);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                Volatile.Write(ref retired, true);
                Volatile.Write(ref registeringThreadId, 0);
                int failedState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_REGISTERING);
                if (failedState == HANDOFF_REGISTERING)
                {
                    callbackExecutionContext = null;
                    DrainOrDeferPendingAwaiter();
                    releaseLease = false;
                    result = 0;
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
                        result = 0;
                        exception = null;
                        return false;
                    }

                    abortedException = null;
                    failedState = activeState;
                }

                Volatile.Write(ref handoffState, HANDOFF_NONE);
                readAwaiter = default;
                callbackExecutionContext = null;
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
                    result = 0;
                    return true;
                }

                result = 0;
                exception = ex;
                return true;
            }

            Volatile.Write(ref registeringThreadId, 0);
            int state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_REGISTERING);
            if (state == HANDOFF_REGISTERING)
            {
                releaseLease = false;
                result = 0;
                exception = null;
                return false;
            }

            if (state == HANDOFF_CALLBACK_ACTIVE)
            {
                state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_CALLBACK_ACTIVE);
                if (state == HANDOFF_CALLBACK_ACTIVE)
                {
                    releaseLease = false;
                    result = 0;
                    exception = null;
                    return false;
                }
            }

            Volatile.Write(ref handoffState, HANDOFF_NONE);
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
                result = 0;
                return true;
            }

            releaseLease = false;
            result = 0;
            exception = null;
            return false;
        }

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
                pendingResult = read;
                int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                if (previousState == HANDOFF_CALLBACK_ACTIVE)
                {
                    return;
                }

                if (previousState == HANDOFF_ABORT_REQUESTED)
                {
                    if ((Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) == 0)
                    {
                        try
                        {
                            owner.CommitAbortedRawRead(destinationOffset, read);
                        }
                        catch (Exception commitEx) when (commitEx is not StackOverflowException)
                        {
                            // Preserve the primary registration fault.
                        }
                    }

                    Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                    outcome = new CallbackOutcome(CompletionKind.Exception, false, 0, ConsumeAbortException(), ReleaseLease: true, CancellationToken.None);
                    return;
                }

                outcome = new CallbackOutcome(CompletionKind.Result, false, read, Error: null, ReleaseLease: true, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                readAwaiter = default;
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

        private Exception ConsumeAbortException()
        {
            Volatile.Write(ref retired, true);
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

        private readonly struct DrainScope(RawByteReadSource source) : IAsyncStateMachine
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
                        source.owner.CommitAbortedRawRead(source.destinationOffset, read);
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

            var weakSelf = new WeakReference<RawByteReadSource>(this);
            ThreadPool.UnsafeQueueUserWorkItem(static state => _ = PollUnsubscribedReadAsync(state), weakSelf, preferLocal: false);
        }

        private static bool PollFallbackStep(WeakReference<RawByteReadSource> weakSelf)
        {
            if (!weakSelf.TryGetTarget(out RawByteReadSource? self))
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

        private static async Task PollUnsubscribedReadAsync(WeakReference<RawByteReadSource> weakSelf)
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

        private void CompleteResult(int result, bool releaseLease)
        {
            long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
            Volatile.Write(ref publishingState, publishToken);
            try
            {
                Volatile.Write(ref awaitingLeaseRelease, releaseLease ? 1 : 0);
                core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                if ((Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) != 0)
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
                Volatile.Write(ref awaitingLeaseRelease, releaseLease ? 1 : 0);
                core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                core.SetException(exception);
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
            }
        }

        public int GetResult(short token)
        {
            bool releaseLease = token == core.Version &&
                Interlocked.CompareExchange(ref awaitingLeaseRelease, 0, 1) == 1;
            try
            {
                return core.GetResult(token);
            }
            finally
            {
                if (releaseLease)
                {
                    owner.ExitActiveOperation();
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(continuation, state, token, flags);

        private readonly struct CallbackScope(RawByteReadSource owner) : IAsyncStateMachine
        {
            public void MoveNext()
            {
                ExecutionContext? context = owner.callbackExecutionContext;
                owner.callbackExecutionContext = null;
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
                        owner.CompleteResult(outcome.IntResult, outcome.ReleaseLease);
                        break;
                    case CompletionKind.Exception:
                        owner.CompleteException(outcome.Error!, outcome.ReleaseLease);
                        break;
                    case CompletionKind.None:
                    case CompletionKind.CapFallback:
                    default:
                        break;
                }
            }

            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }
    }
}
