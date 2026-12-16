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

    private sealed partial class RawByteReadSource : IValueTaskSource<int>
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

    }
}
