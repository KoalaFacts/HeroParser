using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
    private sealed partial class SteadyStateRefillSource : IValueTaskSource<bool>
    {
        private const int HANDOFF_NONE = 0;
        private const int HANDOFF_REGISTERING = 1;
        private const int HANDOFF_CONTINUE = 2;
        private const int HANDOFF_DONE_RESULT = 3;
        private const int HANDOFF_DONE_EXCEPTION = 4;
        private const int HANDOFF_CALLBACK_ACTIVE = 5;
        private const int HANDOFF_ABORT_REQUESTED = 6;
        private const int HANDOFF_ABORT_DRAINING = 7;
        private const int HANDOFF_ABORT_DELAYED_DRAIN = 8;
        private const int HANDOFF_ABORT_DRAINING_NOTIFIED = 9;
        private const int HANDOFF_ABORTED = 10;
        private const int HANDOFF_CAP_FALLBACK = 11;
        private const int HANDOFF_ABORT_COMPLETING_DRAIN = 12;
        private const int HANDOFF_ABORT_PROBING = 13;
        private const int HANDOFF_ABORT_PROBING_NOTIFIED = 14;

        [ThreadStatic]
        private static CallbackOutcome threadCallbackOutcome;

        private static readonly ContextCallback registerInContext = static state =>
        {
            var self = (SteadyStateRefillSource)state!;
            self.readAwaiter.UnsafeOnCompleted(self.onReadCompleted);
        };

        private static readonly ContextCallback runCallbackInContext = static state =>
        {
            ((SteadyStateRefillSource)state!).OnReadCompletedCore(out CallbackOutcome outcome);
            threadCallbackOutcome = outcome;
        };

        private static readonly ContextCallback startCapFallbackInContext = static state =>
        {
            var self = (SteadyStateRefillSource)state!;
            CancellationToken capToken = self.pendingCapToken;
            self.pendingCapToken = default;
            _ = self.CompleteAfterCapFallbackAsync(capToken);
        };

        private static readonly ConditionalWeakTable<Stream, List<object>> unsubscribedAbandonedReads = [];

        private readonly FixedWidthAsyncStreamReader owner;
        private readonly Action onReadCompleted;
        private ManualResetValueTaskSourceCore<bool> core;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter readAwaiter;
        private CancellationToken cancellationToken;
        private ExecutionContext? pendingExecutionContext;
        private bool callerFlowSuppressed;
        private bool pendingFlowSuppressed;
        private ExecutionContext? callbackExecutionContext;
        private bool callbackFlowSuppressed;
        private CancellationToken pendingCapToken;
        private PipeSynchronizationContextContinuation? syncContextContinuation;
        private int registeringThreadId;
        private int handoffState;
        private bool pendingResult;
        private Exception? pendingException;
        private Exception? abortedException;
        private bool retired;
        private int awaitingLeaseRelease;
        private int fallbackPollNeeded;
        private int fallbackPollStarted;
        private int drainThreadId;
        private long publishingState;
        private int publishEpoch;

        public SteadyStateRefillSource(FixedWidthAsyncStreamReader owner)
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

        public ValueTask<bool> Start(ValueTask<int> pendingRead, CancellationToken cancellationToken)
        {
            Volatile.Write(ref awaitingLeaseRelease, 0);
            core.Reset();
            core.RunContinuationsAsynchronously = false;
            this.cancellationToken = cancellationToken;
            readAwaiter = pendingRead.ConfigureAwait(false).GetAwaiter();
            callerFlowSuppressed = ExecutionContext.IsFlowSuppressed();
            pendingExecutionContext = callerFlowSuppressed ? null : ExecutionContext.Capture();
            pendingFlowSuppressed = callerFlowSuppressed;
            callbackExecutionContext = null;
            callbackFlowSuppressed = false;
            pendingCapToken = default;
            abortedException = null;
            registeringThreadId = 0;
            fallbackPollNeeded = 0;
            fallbackPollStarted = 0;
            drainThreadId = 0;
            Volatile.Write(ref handoffState, HANDOFF_NONE);
            short token = core.Version;

            if (TryRegisterAwaiterLoop(out bool result, out Exception? exception, out bool releaseLease))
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

            return new ValueTask<bool>(this, token);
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

    }
}
