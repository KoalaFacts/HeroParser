using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;

namespace HeroParser;

/// <summary>
/// Inspects segments of a <see cref="ReadOnlySequence{T}"/> to verify they come from trusted pools/pipes
/// rather than a caller-provided custom <see cref="MemoryManager{T}"/> that could mutate ambient async state.
/// </summary>
internal readonly ref struct PipeBufferWindow(ReadOnlySequence<byte> buffer)
{
    private readonly ReadOnlySequence<byte> buffer = buffer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsTrustedMemory()
        => IsTrustedMemory(default, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsTrustedMemory(ReadOnlySequence<byte> previouslyVerifiedWindow)
        => IsTrustedMemory(previouslyVerifiedWindow, out _);

    internal bool IsTrustedMemory(
        ReadOnlySequence<byte> previouslyVerifiedWindow,
        out long segmentsVisited)
    {
        if (buffer.IsSingleSegment)
        {
            segmentsVisited = buffer.IsEmpty ? 0 : 1;
            return IsTrustedSegment(buffer.First);
        }

        if (buffer.Start.GetObject() is ReadOnlySequenceSegment<byte> startSeg &&
            previouslyVerifiedWindow.Start.GetObject() is ReadOnlySequenceSegment<byte> prevStartSeg &&
            ReferenceEquals(startSeg, prevStartSeg) &&
            IsImmutableSystemPipeSegment(startSeg) &&
            previouslyVerifiedWindow.End.GetObject() is ReadOnlySequenceSegment<byte> prevTailSeg &&
            IsImmutableSystemPipeSegment(prevTailSeg) &&
            buffer.End.GetObject() is ReadOnlySequenceSegment<byte> endSeg)
        {
            long tailCount = 0;
            ReadOnlySequenceSegment<byte>? current = prevTailSeg;
            while (current is not null && IsImmutableSystemPipeSegment(current))
            {
                tailCount++;
                if (!IsTrustedSegment(current.Memory))
                {
                    segmentsVisited = tailCount;
                    return false;
                }

                if (ReferenceEquals(current, endSeg))
                {
                    segmentsVisited = tailCount;
                    return true;
                }

                current = current.Next;
            }
        }

        long visited = 0;
        foreach (ReadOnlyMemory<byte> segment in buffer)
        {
            visited++;
            if (!IsTrustedSegment(segment))
            {
                segmentsVisited = visited;
                return false;
            }
        }

        segmentsVisited = visited;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsImmutableSystemPipeSegment(ReadOnlySequenceSegment<byte> segment)
        => segment.GetType().Assembly == typeof(Pipe).Assembly;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTrustedSegment(ReadOnlyMemory<byte> memory)
    {
        if (!MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(memory, out MemoryManager<byte>? manager))
        {
            return true;
        }

        var assembly = manager.GetType().Assembly;
        return assembly == typeof(Pipe).Assembly
            || assembly == typeof(MemoryPool<byte>).Assembly
            || assembly == typeof(byte[]).Assembly;
    }
}

internal interface IPipeAbandonedRead
{
    bool IsAborted { get; }
    bool TryDrainCompleted();
    bool TryDrainOrGetActiveDrainTask(out Task? activeDrainTask);
    bool TryPrepareForDispose(out Task? activeDrainTask);
    bool TryWaitForInFlightAdvance(out Task? activeDrainTask);
}

internal static class PipeAbandonedReadRegistry
{
    private static readonly ConditionalWeakTable<PipeReader, List<IPipeAbandonedRead>> table = [];
    private static int activeCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasActiveReads(PipeReader reader)
        => Volatile.Read(ref activeCount) != 0 && table.TryGetValue(reader, out List<IPipeAbandonedRead>? bucket) && HasEntries(bucket);

    private static bool HasEntries(List<IPipeAbandonedRead> bucket)
    {
        lock (bucket)
        {
            return bucket.Count > 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DrainCompleted(PipeReader reader, IPipeAbandonedRead? localAbandoned = null)
    {
        _ = localAbandoned?.TryDrainCompleted();
        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out List<IPipeAbandonedRead>? bucket))
        {
            return;
        }

        DrainCompletedBucket(bucket);
    }

    private static void DrainCompletedBucket(List<IPipeAbandonedRead> bucket)
    {
        if (!TrySnapshotBucket(bucket, out IPipeAbandonedRead? single, out IPipeAbandonedRead[]? many))
        {
            return;
        }

        if (single is not null)
        {
            if (single.TryDrainCompleted() || single.IsAborted)
            {
                RemoveEntry(bucket, single);
            }

            return;
        }

        foreach (IPipeAbandonedRead entry in many!)
        {
            if (entry.TryDrainCompleted() || entry.IsAborted)
            {
                RemoveEntry(bucket, entry);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryPrepareForDispose(PipeReader reader, IPipeAbandonedRead? localAbandoned, out Task? activeDrainTask)
    {
        if (localAbandoned is not null && !localAbandoned.TryPrepareForDispose(out activeDrainTask))
        {
            return false;
        }

        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out List<IPipeAbandonedRead>? bucket))
        {
            activeDrainTask = null;
            return true;
        }

        return TryPrepareBucketForDispose(bucket, out activeDrainTask);
    }

    private static bool TryPrepareBucketForDispose(List<IPipeAbandonedRead> bucket, out Task? activeDrainTask)
    {
        if (!TrySnapshotBucket(bucket, out IPipeAbandonedRead? single, out IPipeAbandonedRead[]? many))
        {
            activeDrainTask = null;
            return true;
        }

        if (single is not null)
        {
            if (!single.TryPrepareForDispose(out activeDrainTask))
            {
                return false;
            }

            if (single.IsAborted)
            {
                RemoveEntry(bucket, single);
            }

            return true;
        }

        foreach (IPipeAbandonedRead entry in many!)
        {
            if (!entry.TryPrepareForDispose(out activeDrainTask))
            {
                return false;
            }

            if (entry.IsAborted)
            {
                RemoveEntry(bucket, entry);
            }
        }

        activeDrainTask = null;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryWaitForInFlightAdvance(PipeReader reader, IPipeAbandonedRead? localAbandoned, out Task? activeDrainTask)
    {
        if (localAbandoned is not null && !localAbandoned.TryWaitForInFlightAdvance(out activeDrainTask))
        {
            return false;
        }

        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out List<IPipeAbandonedRead>? bucket))
        {
            activeDrainTask = null;
            return true;
        }

        return TryWaitBucketForInFlightAdvance(bucket, out activeDrainTask);
    }

    private static bool TryWaitBucketForInFlightAdvance(List<IPipeAbandonedRead> bucket, out Task? activeDrainTask)
    {
        if (!TrySnapshotBucket(bucket, out IPipeAbandonedRead? single, out IPipeAbandonedRead[]? many))
        {
            activeDrainTask = null;
            return true;
        }

        if (single is not null)
        {
            if (!single.TryWaitForInFlightAdvance(out activeDrainTask))
            {
                return false;
            }

            if (single.IsAborted)
            {
                RemoveEntry(bucket, single);
            }

            return true;
        }

        foreach (IPipeAbandonedRead entry in many!)
        {
            if (!entry.TryWaitForInFlightAdvance(out activeDrainTask))
            {
                return false;
            }

            if (entry.IsAborted)
            {
                RemoveEntry(bucket, entry);
            }
        }

        activeDrainTask = null;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ValueTask CompletePipeSafelyAsync(PipeReader reader, bool suppressCleanupFailure = false)
    {
        if (Volatile.Read(ref activeCount) == 0 && !suppressCleanupFailure)
        {
            return reader.CompleteAsync();
        }

        return CompletePipeSafelySlowAsync(reader, suppressCleanupFailure);
    }

    private static async ValueTask CompletePipeSafelySlowAsync(PipeReader reader, bool suppressCleanupFailure)
    {
        try
        {
            while (!TryPrepareForDispose(reader, localAbandoned: null, out Task? pendingDrain))
            {
                await pendingDrain!.ConfigureAwait(false);
            }
        }
        finally
        {
            _ = TryPrepareForDispose(reader, localAbandoned: null, out _);
        }

        try
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StackOverflowException && suppressCleanupFailure)
        {
            // Preserve the primary failure when cleanup also faults.
        }
        finally
        {
            try
            {
                while (!TryWaitForInFlightAdvance(reader, localAbandoned: null, out Task? postDrain))
                {
                    await postDrain!.ConfigureAwait(false);
                }
            }
            finally
            {
                DrainCompleted(reader);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ValueTask WaitOrThrowBeforeReadAsync(PipeReader reader, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref activeCount) == 0)
        {
            return default;
        }

        return WaitOrThrowBeforeReadSlowAsync(reader, cancellationToken);
    }

    private static async ValueTask WaitOrThrowBeforeReadSlowAsync(PipeReader reader, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (!TryDrainOrGetActiveDrainTask(reader, out Task? sharedDrainTask))
        {
            if (sharedDrainTask is null)
            {
                throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
            }

            await sharedDrainTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryDrainOrGetActiveDrainTask(PipeReader reader, out Task? activeDrainTask)
    {
        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out List<IPipeAbandonedRead>? bucket))
        {
            activeDrainTask = null;
            return true;
        }

        return TryDrainBucket(bucket, out activeDrainTask);
    }

    private static bool TrySnapshotBucket(
        List<IPipeAbandonedRead> bucket,
        out IPipeAbandonedRead? single,
        out IPipeAbandonedRead[]? many)
    {
        lock (bucket)
        {
            int count = bucket.Count;
            if (count == 0)
            {
                single = null;
                many = null;
                return false;
            }

            if (count == 1)
            {
                single = bucket[0];
                many = null;
                return true;
            }

            single = null;
            many = [.. bucket];
            return true;
        }
    }

    private static void RemoveEntry(List<IPipeAbandonedRead> bucket, IPipeAbandonedRead entry)
    {
        lock (bucket)
        {
            if (bucket.Remove(entry))
            {
                _ = Interlocked.Decrement(ref activeCount);
            }
        }
    }

    private static bool TryDrainBucket(List<IPipeAbandonedRead> bucket, out Task? activeDrainTask)
    {
        IPipeAbandonedRead? current;
        lock (bucket)
        {
            current = bucket.Count > 0 ? bucket[0] : null;
        }

        while (current is not null)
        {
            if (!current.TryDrainOrGetActiveDrainTask(out activeDrainTask))
            {
                return false;
            }

            lock (bucket)
            {
                if (bucket.Remove(current))
                {
                    _ = Interlocked.Decrement(ref activeCount);
                }

                current = bucket.Count > 0 ? bucket[0] : null;
            }
        }

        activeDrainTask = null;
        return true;
    }

    public static bool TryReleaseUnadvancedRead(PipeReader reader, ref SequencePosition consumed, out Exception? error)
        => TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted: false, out error);

    public static bool TryReleaseUnadvancedRead(
        PipeReader reader,
        ref SequencePosition consumed,
        bool wasCompleted,
        out Exception? error)
    {
        SequencePosition savedConsumed = consumed;
        consumed = default;

        bool gotProbe1;
        ReadResult probe1;
        try
        {
            gotProbe1 = reader.TryRead(out probe1);
        }
        catch (Exception probeEx) when (probeEx is InvalidOperationException or NotSupportedException)
        {
            // Either an unadvanced ReadResult is still active on the inner PipeReader (prior AdvanceTo threw
            // before forwarding) or a custom PipeReader does not implement TryRead.
            try
            {
                reader.AdvanceTo(savedConsumed, savedConsumed);
                error = null;
                return true;
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                consumed = savedConsumed;
                error = advanceEx;
                return false;
            }
        }
        catch (Exception otherProbeEx) when (otherProbeEx is not StackOverflowException)
        {
            consumed = savedConsumed;
            error = otherProbeEx;
            return false;
        }

        if (!gotProbe1)
        {
            // When prior AdvanceTo already forwarded on Pipe.Reader or StreamPipeReader (non-EOF), TryRead
            // returns false; only replay an EOF position if the StreamPipeReader segment has not been freed.
            if (wasCompleted && savedConsumed.GetObject() is { } obj)
            {
                if (obj is ReadOnlySequenceSegment<byte> seg && seg.Memory.Length < savedConsumed.GetInteger())
                {
                    error = null;
                    return true;
                }

                if (savedConsumed.GetInteger() > 0)
                {
                    try
                    {
                        reader.AdvanceTo(savedConsumed, savedConsumed);
                    }
                    catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                    {
                        consumed = savedConsumed;
                        error = advanceEx;
                        return false;
                    }
                }
            }

            error = null;
            return true;
        }

        try
        {
            // Pipe.Reader sets single-read active state on probe1 so a second TryRead immediately throws
            // InvalidOperationException, whereas stateless readers such as StreamPipeReader return true again.
            _ = reader.TryRead(out _);
        }
        catch (Exception probe2Ex) when (probe2Ex is InvalidOperationException or NotSupportedException)
        {
            SequencePosition freshStart = probe1.Buffer.Start;
            SequencePosition freshExamined = wasCompleted && probe1.Buffer.IsEmpty
                ? probe1.Buffer.End
                : freshStart;
            try
            {
                reader.AdvanceTo(freshStart, freshExamined);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                consumed = freshStart;
                error = ex;
                return false;
            }
        }
        catch (Exception otherProbe2Ex) when (otherProbe2Ex is not StackOverflowException)
        {
            consumed = probe1.Buffer.Start;
            error = otherProbe2Ex;
            return false;
        }

        // Stateless reader (for example PipeReader.Create(Stream)): probe1 did not advance or recycle segments.
        if (probe1.Buffer.IsEmpty)
        {
            if (probe1.Buffer.Start.GetObject() is not null)
            {
                try
                {
                    reader.AdvanceTo(probe1.Buffer.Start, probe1.Buffer.End);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    consumed = probe1.Buffer.Start;
                    error = ex;
                    return false;
                }
            }

            error = null;
            return true;
        }

        try
        {
            reader.AdvanceTo(savedConsumed, savedConsumed);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            consumed = savedConsumed;
            error = ex;
            return false;
        }
    }

    public static ValueTask<ReadResult> ReplayUnadvancedOrReadAsync(
        PipeReader reader,
        ref bool hasUnadvancedRead,
        ref SequencePosition consumed,
        ref SequencePosition examined,
        ref bool wasCompleted,
        CancellationToken cancellationToken,
        out bool completedWithoutRead)
    {
        if (!hasUnadvancedRead)
        {
            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            completedWithoutRead = false;
            return ValueTask.FromCanceled<ReadResult>(cancellationToken);
        }

        SequencePosition savedConsumed = consumed;
        SequencePosition savedExamined = examined;
        bool savedWasCompleted = wasCompleted;
        hasUnadvancedRead = false;
        consumed = default;
        examined = default;
        wasCompleted = false;

        bool gotProbe1;
        ReadResult probe1;
        try
        {
            gotProbe1 = reader.TryRead(out probe1);
        }
        catch (Exception probeEx) when (probeEx is InvalidOperationException or NotSupportedException)
        {
            try
            {
                reader.AdvanceTo(savedConsumed, savedExamined);
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                hasUnadvancedRead = true;
                consumed = savedConsumed;
                examined = savedExamined;
                wasCompleted = savedWasCompleted;
                throw;
            }

            if (savedWasCompleted)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }
        catch (Exception otherProbeEx) when (otherProbeEx is not StackOverflowException)
        {
            hasUnadvancedRead = true;
            consumed = savedConsumed;
            examined = savedExamined;
            wasCompleted = savedWasCompleted;
            throw;
        }

        if (!gotProbe1)
        {
            if (savedWasCompleted)
            {
                if (savedConsumed.GetObject() is { } obj
                    && !(obj is ReadOnlySequenceSegment<byte> seg && seg.Memory.Length < savedConsumed.GetInteger())
                    && (savedConsumed.GetInteger() > 0 || !savedConsumed.Equals(savedExamined)))
                {
                    try
                    {
                        reader.AdvanceTo(savedConsumed, savedExamined);
                    }
                    catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                    {
                        hasUnadvancedRead = true;
                        consumed = savedConsumed;
                        examined = savedExamined;
                        wasCompleted = true;
                        throw;
                    }
                }

                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        try
        {
            _ = reader.TryRead(out _);
        }
        catch (Exception probe2Ex) when (probe2Ex is InvalidOperationException or NotSupportedException)
        {
            if (savedWasCompleted)
            {
                SequencePosition freshExamined = probe1.Buffer.IsEmpty ? probe1.Buffer.End : probe1.Buffer.Start;
                try
                {
                    reader.AdvanceTo(probe1.Buffer.Start, freshExamined);
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                {
                    hasUnadvancedRead = true;
                    consumed = probe1.Buffer.Start;
                    examined = freshExamined;
                    wasCompleted = probe1.IsCompleted && probe1.Buffer.IsEmpty;
                    throw;
                }

                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return ValueTask.FromResult(probe1);
        }
        catch (Exception otherProbe2Ex) when (otherProbe2Ex is not StackOverflowException)
        {
            hasUnadvancedRead = true;
            consumed = probe1.Buffer.Start;
            examined = probe1.Buffer.Start;
            wasCompleted = false;
            throw;
        }

        // Stateless reader (for example StreamPipeReader): prior AdvanceTo never forwarded, so advance saved
        // positions now before reading further from the underlying stream.
        if (probe1.Buffer.IsEmpty)
        {
            if (probe1.Buffer.Start.GetObject() is not null)
            {
                try
                {
                    reader.AdvanceTo(probe1.Buffer.Start, probe1.Buffer.End);
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                {
                    hasUnadvancedRead = true;
                    consumed = probe1.Buffer.Start;
                    examined = probe1.Buffer.End;
                    wasCompleted = savedWasCompleted || probe1.IsCompleted;
                    throw;
                }
            }

            if (savedWasCompleted || probe1.IsCompleted)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        try
        {
            reader.AdvanceTo(savedConsumed, savedExamined);
        }
        catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
        {
            hasUnadvancedRead = true;
            consumed = savedConsumed;
            examined = savedExamined;
            wasCompleted = savedWasCompleted;
            throw;
        }

        if (savedWasCompleted)
        {
            completedWithoutRead = true;
            return default;
        }

        completedWithoutRead = false;
        return reader.ReadAsync(cancellationToken);
    }

    public static void Register(PipeReader reader, IPipeAbandonedRead read)
    {
        List<IPipeAbandonedRead> bucket = table.GetOrCreateValue(reader);
        lock (bucket)
        {
            if (!bucket.Contains(read))
            {
                bucket.Add(read);
                _ = Interlocked.Increment(ref activeCount);
            }
        }
    }

    public static void Unregister(PipeReader reader, IPipeAbandonedRead read)
    {
        if (table.TryGetValue(reader, out List<IPipeAbandonedRead>? bucket))
        {
            lock (bucket)
            {
                if (bucket.Remove(read))
                {
                    _ = Interlocked.Decrement(ref activeCount);
                }
            }
        }
    }
}

/// <summary>
/// Host contract implemented by sequential pipe readers that drive <see cref="PipePendingRead{TOwner}"/>.
/// </summary>
internal interface IPipePendingReadHost
{
    PipeReader PipeReader { get; }
    bool HasCompletedPipeReader { get; }
    void DetachPendingRead(bool keepForDeferredDrain);
    void OnPendingReadAborted(bool preserveRowResult, bool pendingResult);
    void ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken);
    bool TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow);
    void OnPendingReadAwaitingGetResult();
    void OnPendingReadCompleted();
}

/// <summary>
/// Shared manual-reset <see cref="IValueTaskSource{TResult}"/> state machine coordinating asynchronous
/// <see cref="PipeReader"/> refills, inline-scheduler trampolining, cancellation/abort draining,
/// and context isolation across CSV, Fixed-Width, and JSONL pipe readers.
/// </summary>
internal sealed class PipePendingRead<TOwner> : IValueTaskSource<bool>, IPipeAbandonedRead
    where TOwner : class, IPipePendingReadHost
{
    private const int HANDOFF_NONE = 0;
    private const int HANDOFF_REGISTERING = 1;
    private const int HANDOFF_CONTINUE = 2;
    private const int HANDOFF_DONE_RESULT = 3;
    private const int HANDOFF_DONE_EXCEPTION = 4;
    private const int HANDOFF_ABORTED = 5;
    private const int HANDOFF_CALLBACK_ACTIVE = 6;
    private const int HANDOFF_ABORT_REQUESTED = 7;
    private const int HANDOFF_ABORT_DRAINING = 8;
    private const int HANDOFF_ABORT_DELAYED_DRAIN = 9;
    private const int HANDOFF_ABORT_DRAINING_NOTIFIED = 10;
    private const int HANDOFF_ABORT_PROBING = 11;
    private const int HANDOFF_ABORT_UNADVANCED_DRAIN = 12;

    private const int GATE_OPEN = 0;
    private const int GATE_ADVANCING = 1;
    private const int GATE_DISPOSING = 2;

    private static readonly ContextCallback registerInContext = static state =>
    {
        var self = (PipePendingRead<TOwner>)state!;
        self.readAwaiter.UnsafeOnCompleted(self.onReadCompleted);
    };

    private static readonly ContextCallback runCallbackInContext = static state =>
        ((PipePendingRead<TOwner>)state!).OnReadCompletedCore();

    private readonly TOwner owner;
    private readonly Action onReadCompleted;
    private ManualResetValueTaskSourceCore<bool> core;
    private ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter readAwaiter;
    private CancellationToken cancellationToken;
    private ExecutionContext? pendingExecutionContext;
    private bool pendingFlowSuppressed;
    private ExecutionContext? callbackExecutionContext;
    private PipeSynchronizationContextContinuation? syncContextContinuation;
    private int registeringThreadId;
    private int handoffState;
    private bool pendingResult;
    private Exception? pendingException;
    private Exception? abortedException;
    private SequencePosition unadvancedDrainedStart;
    private TaskCompletionSource? drainCompletedTcs;
    private int pipeCompletionGate;
    private int inFlight;
    private int awaitingGetResult;
    private long publishingState;
    private int publishEpoch;

    public PipePendingRead(TOwner owner)
    {
        this.owner = owner;
        onReadCompleted = OnReadCompleted;
    }

    public bool IsAborted => Volatile.Read(ref handoffState) == HANDOFF_ABORTED;
    internal bool IsInFlight => Volatile.Read(ref inFlight) != 0;
    internal bool CanReuse => Volatile.Read(ref inFlight) == 0 && Volatile.Read(ref awaitingGetResult) == 0 && IsPublishCompleteForCurrentThread();

    private bool IsPublishCompleteForCurrentThread()
    {
        long pub = Volatile.Read(ref publishingState);
        return pub == 0 || (int)(uint)pub == Environment.CurrentManagedThreadId;
    }

    public ValueTask<bool> Start(
        ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter awaiter,
        CancellationToken cancellationToken)
    {
        Volatile.Write(ref awaitingGetResult, 0);
        core.Reset();
        core.RunContinuationsAsynchronously = false;
        this.cancellationToken = cancellationToken;
        readAwaiter = awaiter;
        pendingExecutionContext = null;
        pendingFlowSuppressed = false;
        callbackExecutionContext = null;
        registeringThreadId = 0;
        abortedException = null;
        unadvancedDrainedStart = default;
        drainCompletedTcs = null;
        Volatile.Write(ref pipeCompletionGate, GATE_OPEN);
        Volatile.Write(ref handoffState, HANDOFF_NONE);
        Volatile.Write(ref inFlight, 1);
        short token = core.Version;
        if (TryRegisterAwaiterLoop(out bool result, out Exception? exception))
        {
            if (exception is not null)
            {
                CompleteException(exception);
            }
            else
            {
                CompleteResult(result);
            }
        }

        return new ValueTask<bool>(this, token);
    }

    private bool TryRegisterAwaiterLoop(out bool result, out Exception? exception)
    {
        while (true)
        {
            ExecutionContext? context = pendingExecutionContext;
            bool suppressFlow = pendingFlowSuppressed;
            pendingExecutionContext = null;
            pendingFlowSuppressed = false;
            callbackExecutionContext = context ?? (suppressFlow || ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.Capture());
            Volatile.Write(ref handoffState, HANDOFF_REGISTERING);
            Volatile.Write(ref registeringThreadId, Environment.CurrentManagedThreadId);
            try
            {
                if (context is not null)
                {
                    ExecutionContext.Run(context, registerInContext, this);
                }
                else if (suppressFlow && !ExecutionContext.IsFlowSuppressed())
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        readAwaiter.UnsafeOnCompleted(onReadCompleted);
                    }
                }
                else
                {
                    readAwaiter.UnsafeOnCompleted(onReadCompleted);
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                Volatile.Write(ref registeringThreadId, 0);
                int failedState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_REGISTERING);
                if (failedState == HANDOFF_REGISTERING)
                {
                    cancellationToken = default;
                    DrainOrDeferPendingAwaiter();
                    result = false;
                    exception = ex;
                    return true;
                }

                if (failedState == HANDOFF_CALLBACK_ACTIVE)
                {
                    abortedException = ex;
                    int activeState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_REQUESTED, HANDOFF_CALLBACK_ACTIVE);
                    if (activeState == HANDOFF_CALLBACK_ACTIVE)
                    {
                        result = false;
                        exception = null;
                        return false;
                    }

                    abortedException = null;
                    failedState = activeState;
                }

                Volatile.Write(ref handoffState, HANDOFF_NONE);
                if (failedState == HANDOFF_CONTINUE)
                {
                    continue;
                }

                readAwaiter = default;
                cancellationToken = default;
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
                    result = false;
                    return true;
                }

                result = false;
                exception = ex;
                return true;
            }

            Volatile.Write(ref registeringThreadId, 0);
            int state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_REGISTERING);
            if (state == HANDOFF_REGISTERING)
            {
                result = false;
                exception = null;
                return false;
            }

            if (state == HANDOFF_CALLBACK_ACTIVE)
            {
                state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_CALLBACK_ACTIVE);
                if (state == HANDOFF_CALLBACK_ACTIVE)
                {
                    result = false;
                    exception = null;
                    return false;
                }
            }

            Volatile.Write(ref handoffState, HANDOFF_NONE);
            if (state == HANDOFF_CONTINUE)
            {
                continue;
            }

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
                result = false;
                return true;
            }

            result = false;
            exception = null;
            return false;
        }
    }

    private void OnReadCompleted()
    {
        var scope = new CallbackScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
    }

    private Exception ConsumeAbortException(bool preserveRowResult = false, bool hasUnadvancedDrain = false)
    {
        owner.DetachPendingRead(keepForDeferredDrain: hasUnadvancedDrain);
        owner.OnPendingReadAborted(preserveRowResult, pendingResult);
        readAwaiter = default;
        cancellationToken = default;
        callbackExecutionContext = null;
        Exception abortEx = abortedException!;
        abortedException = null;
        if (hasUnadvancedDrain)
        {
            PipeAbandonedReadRegistry.Register(owner.PipeReader, this);
            _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
        }
        else
        {
            _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
        }

        Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
        return abortEx;
    }

    private bool DrainAndMarkAborted()
    {
        var scope = new DrainScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.FullyAborted;
    }

    private struct DrainScope(PipePendingRead<TOwner> pending) : IAsyncStateMachine
    {
        public bool FullyAborted;

        public void MoveNext()
        {
            var awaiter = pending.readAwaiter;
            pending.readAwaiter = default;
            pending.callbackExecutionContext = null;
            bool unadvancedDrain = false;
            try
            {
                ReadResult drained = awaiter.GetResult();
                unadvancedDrain = !pending.TryAdvanceDrainedBufferIfOpen(drained.Buffer.Start);
            }
            catch (Exception drainEx) when (drainEx is not StackOverflowException)
            {
                // Ignore drain failure; the original OnCompleted fault has already been surfaced.
            }
            finally
            {
                if (unadvancedDrain)
                {
                    FullyAborted = false;
                    pending.owner.DetachPendingRead(keepForDeferredDrain: true);
                    PipeAbandonedReadRegistry.Register(pending.owner.PipeReader, pending);
                    _ = Interlocked.Exchange(ref pending.handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
                    Interlocked.Exchange(ref pending.drainCompletedTcs, null)?.TrySetResult();
                }
                else
                {
                    FullyAborted = true;
                    PipeAbandonedReadRegistry.Unregister(pending.owner.PipeReader, pending);
                    _ = Interlocked.Exchange(ref pending.handoffState, HANDOFF_ABORTED);
                    Volatile.Read(ref pending.drainCompletedTcs)?.TrySetResult();
                }
            }
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private bool TryAdvanceDrainedBufferIfOpen(SequencePosition start)
    {
        if (owner.HasCompletedPipeReader ||
            Interlocked.CompareExchange(ref pipeCompletionGate, GATE_ADVANCING, GATE_OPEN) != GATE_OPEN)
        {
            return true;
        }

        try
        {
            owner.PipeReader.AdvanceTo(start, start);
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            unadvancedDrainedStart = start;
            return false;
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref pipeCompletionGate, GATE_OPEN, GATE_ADVANCING);
        }
    }

    private bool HasActiveDrainInFlight()
        => Volatile.Read(ref pipeCompletionGate) == GATE_ADVANCING ||
           Volatile.Read(ref handoffState) is HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_DRAINING_NOTIFIED;

    public bool TryPrepareForDispose(out Task? activeDrainTask)
    {
        _ = TryDrainCompleted();
        while (true)
        {
            int gate = Volatile.Read(ref pipeCompletionGate);
            bool drainingInFlight = Volatile.Read(ref handoffState) is HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_DRAINING_NOTIFIED;
            if (gate == GATE_DISPOSING && !drainingInFlight)
            {
                activeDrainTask = null;
                return true;
            }

            if (gate == GATE_OPEN &&
                !drainingInFlight &&
                Interlocked.CompareExchange(ref pipeCompletionGate, GATE_DISPOSING, GATE_OPEN) == GATE_OPEN)
            {
                activeDrainTask = null;
                return true;
            }

            if (Volatile.Read(ref drainCompletedTcs) is not { } tcs)
            {
                var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = Interlocked.CompareExchange(ref drainCompletedTcs, created, null) ?? created;
            }

            if (!HasActiveDrainInFlight())
            {
                continue;
            }

            activeDrainTask = tcs.Task;
            return false;
        }
    }

    public bool TryWaitForInFlightAdvance(out Task? activeDrainTask)
    {
        _ = TryDrainCompleted();
        while (true)
        {
            if (!HasActiveDrainInFlight())
            {
                activeDrainTask = null;
                return true;
            }

            if (Volatile.Read(ref drainCompletedTcs) is not { } tcs)
            {
                var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = Interlocked.CompareExchange(ref drainCompletedTcs, created, null) ?? created;
            }

            if (!HasActiveDrainInFlight())
            {
                continue;
            }

            activeDrainTask = tcs.Task;
            return false;
        }
    }

    public bool TryDrainCompleted()
    {
        while (true)
        {
            int state = Volatile.Read(ref handoffState);
            if (state == HANDOFF_ABORTED)
            {
                return true;
            }

            if (state == HANDOFF_ABORT_UNADVANCED_DRAIN)
            {
                if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_UNADVANCED_DRAIN) != HANDOFF_ABORT_UNADVANCED_DRAIN)
                {
                    continue;
                }

                if (owner.HasCompletedPipeReader || Volatile.Read(ref pipeCompletionGate) == GATE_DISPOSING)
                {
                    unadvancedDrainedStart = default;
                    PipeAbandonedReadRegistry.Unregister(owner.PipeReader, this);
                    _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
                    Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
                    return true;
                }

                if (Interlocked.CompareExchange(ref pipeCompletionGate, GATE_ADVANCING, GATE_OPEN) != GATE_OPEN)
                {
                    if (Volatile.Read(ref pipeCompletionGate) == GATE_DISPOSING)
                    {
                        unadvancedDrainedStart = default;
                        PipeAbandonedReadRegistry.Unregister(owner.PipeReader, this);
                        _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
                        Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
                        return true;
                    }

                    _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
                    return false;
                }

                bool released;
                try
                {
                    released = PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(owner.PipeReader, ref unadvancedDrainedStart, out _);
                }
                finally
                {
                    _ = Interlocked.CompareExchange(ref pipeCompletionGate, GATE_OPEN, GATE_ADVANCING);
                }

                if (released)
                {
                    PipeAbandonedReadRegistry.Unregister(owner.PipeReader, this);
                    _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORTED);
                    Volatile.Read(ref drainCompletedTcs)?.TrySetResult();
                    return true;
                }

                _ = Interlocked.Exchange(ref handoffState, HANDOFF_ABORT_UNADVANCED_DRAIN);
                Interlocked.Exchange(ref drainCompletedTcs, null)?.TrySetResult();
                return false;
            }

            if (state != HANDOFF_ABORT_DELAYED_DRAIN)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_PROBING, HANDOFF_ABORT_DELAYED_DRAIN) != HANDOFF_ABORT_DELAYED_DRAIN)
            {
                continue;
            }

            while (!readAwaiter.IsCompleted)
            {
                int previous = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_PROBING);
                if (previous == HANDOFF_ABORT_PROBING)
                {
                    Interlocked.Exchange(ref drainCompletedTcs, null)?.TrySetResult();
                    return false;
                }

                // A callback arrived while we held HANDOFF_ABORT_PROBING; reclaim ownership and re-check completion.
                Volatile.Write(ref handoffState, HANDOFF_ABORT_PROBING);
            }

            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
            return DrainAndMarkAborted();
        }
    }

    public bool TryDrainOrGetActiveDrainTask(out Task? activeDrainTask)
    {
        while (true)
        {
            if (TryDrainCompleted())
            {
                activeDrainTask = null;
                return true;
            }

            int state = Volatile.Read(ref handoffState);
            if (state == HANDOFF_ABORTED)
            {
                activeDrainTask = null;
                return true;
            }

            if (state is HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_DRAINING_NOTIFIED)
            {
                if (Volatile.Read(ref drainCompletedTcs) is not { } tcs)
                {
                    var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    tcs = Interlocked.CompareExchange(ref drainCompletedTcs, created, null) ?? created;
                }

                int recheckState = Volatile.Read(ref handoffState);
                if (recheckState == HANDOFF_ABORTED)
                {
                    tcs.TrySetResult();
                    activeDrainTask = null;
                    return true;
                }

                if (recheckState is HANDOFF_ABORT_DELAYED_DRAIN or HANDOFF_ABORT_UNADVANCED_DRAIN)
                {
                    continue;
                }

                activeDrainTask = tcs.Task;
                return false;
            }

            activeDrainTask = null;
            return false;
        }
    }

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

    private void OnReadCompletedCore()
    {
        int entryState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CALLBACK_ACTIVE, HANDOFF_REGISTERING);
        while (entryState is HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DELAYED_DRAIN)
        {
            if (entryState is HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_PROBING)
            {
                int prev = Interlocked.CompareExchange(
                    ref handoffState,
                    HANDOFF_ABORT_DRAINING_NOTIFIED,
                    entryState);
                if (prev == entryState)
                {
                    return;
                }

                entryState = prev;
            }
            else
            {
                entryState = Interlocked.CompareExchange(
                    ref handoffState,
                    HANDOFF_ABORT_DRAINING,
                    HANDOFF_ABORT_DELAYED_DRAIN);
                if (entryState == HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    DrainAndMarkAborted();
                    return;
                }
            }
        }

        if (entryState is not (HANDOFF_REGISTERING or HANDOFF_NONE or HANDOFF_ABORT_REQUESTED))
        {
            return;
        }

        if (entryState == HANDOFF_ABORT_REQUESTED)
        {
            if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_REQUESTED) != HANDOFF_ABORT_REQUESTED)
            {
                return;
            }

            var awaiter = readAwaiter;
            readAwaiter = default;
            Exception abortEx;
            bool unadvancedDrain = false;
            try
            {
                ReadResult drained = awaiter.GetResult();
                unadvancedDrain = !TryAdvanceDrainedBufferIfOpen(drained.Buffer.Start);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Ignore drain failure and surface the original OnCompleted registration fault.
            }
            finally
            {
                abortEx = ConsumeAbortException(hasUnadvancedDrain: unadvancedDrain);
            }

            CompleteException(abortEx);
            return;
        }

        bool hasResult = false;
        bool completionResult = false;
        bool continueLoop = false;
        Exception? failure = null;
        Exception? abortFailure = null;
        try
        {
            ReadResult result = readAwaiter.GetResult();
            readAwaiter = default;
            if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
            {
                bool hasUnadvanced = !TryAdvanceDrainedBufferIfOpen(result.Buffer.Start);
                abortFailure = ConsumeAbortException(hasUnadvancedDrain: hasUnadvanced);
            }
            else
            {
                owner.ProcessPendingReadResult(result, cancellationToken);

                while (true)
                {
                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                    {
                        abortFailure = ConsumeAbortException();
                        break;
                    }

                    if (owner.TryAdvancePendingBuffered(cancellationToken, out bool hasRow))
                    {
                        cancellationToken = default;
                        pendingResult = hasRow;
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            abortFailure = ConsumeAbortException(preserveRowResult: true);
                            break;
                        }

                        hasResult = true;
                        completionResult = hasRow;
                        break;
                    }

                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                    {
                        abortFailure = ConsumeAbortException();
                        break;
                    }

                    ValueTask<ReadResult> nextRead = owner.PipeReader.ReadAsync(cancellationToken);
                    if (!nextRead.IsCompleted)
                    {
                        readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                        pendingFlowSuppressed = ExecutionContext.IsFlowSuppressed();
                        pendingExecutionContext = pendingFlowSuppressed ? null : ExecutionContext.Capture();
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CONTINUE, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        pendingExecutionContext = null;
                        pendingFlowSuppressed = false;
                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            owner.OnPendingReadAborted(preserveRowResult: false, pendingResult: false);
                            cancellationToken = default;
                            callbackExecutionContext = null;
                            Exception abortEx = abortedException!;
                            abortedException = null;
                            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                            DrainOrDeferPendingAwaiter();
                            abortFailure = abortEx;
                            break;
                        }

                        continueLoop = true;
                        break;
                    }

                    ReadResult nextResult = nextRead.Result;
                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                    {
                        bool hasUnadvanced = !TryAdvanceDrainedBufferIfOpen(nextResult.Buffer.Start);
                        abortFailure = ConsumeAbortException(hasUnadvancedDrain: hasUnadvanced);
                        break;
                    }

                    owner.ProcessPendingReadResult(nextResult, cancellationToken);
                }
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
                abortFailure = ConsumeAbortException();
            }
            else
            {
                failure = ex;
            }
        }

        if (abortFailure is not null)
        {
            CompleteException(abortFailure);
        }
        else if (continueLoop && TryRegisterAwaiterLoop(out bool loopResult, out Exception? loopFailure))
        {
            if (loopFailure is not null)
            {
                CompleteException(loopFailure);
            }
            else
            {
                CompleteResult(loopResult);
            }
        }
        else if (failure is not null)
        {
            CompleteException(failure);
        }
        else if (hasResult)
        {
            CompleteResult(completionResult);
        }
    }

    private void CompleteResult(bool result)
    {
        long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
        Volatile.Write(ref publishingState, publishToken);
        try
        {
            Volatile.Write(ref awaitingGetResult, 1);
            owner.OnPendingReadAwaitingGetResult();
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetResult(result);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
        }
    }

    private void CompleteException(Exception exception)
    {
        long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
        Volatile.Write(ref publishingState, publishToken);
        try
        {
            Volatile.Write(ref awaitingGetResult, 1);
            owner.OnPendingReadAwaitingGetResult();
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetException(exception);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
        }
    }

    public bool GetResult(short token)
    {
        bool releaseGate = token == core.Version &&
            Interlocked.CompareExchange(ref awaitingGetResult, 0, 1) == 1;
        try
        {
            return core.GetResult(token);
        }
        finally
        {
            if (releaseGate)
            {
                Volatile.Write(ref inFlight, 0);
                owner.OnPendingReadCompleted();
            }
        }
    }
    public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => PipeSynchronizationContextContinuation.OnCompleted(ref core, ref syncContextContinuation, continuation, state, token, flags);

    private struct CallbackScope(PipePendingRead<TOwner> owner) : IAsyncStateMachine
    {
        public readonly void MoveNext()
        {
            ExecutionContext? context = owner.callbackExecutionContext;
            owner.callbackExecutionContext = null;
            bool isInlineOnRegisteringThread = Volatile.Read(ref owner.registeringThreadId) == Environment.CurrentManagedThreadId;
            if (context is not null && !isInlineOnRegisteringThread)
            {
                ExecutionContext.Run(context, runCallbackInContext, owner);
            }
            else
            {
                owner.OnReadCompletedCore();
            }
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }
}

internal sealed class PipeStreamCleanupScope(PipeReader reader) : IAsyncDisposable
{
    private Stream? pipeStream;
    public bool OwnershipTransferred { get; private set; }
    public bool PrimaryFaulted { get; set; }

    public Stream Open()
    {
        Stream stream = reader.AsStream(leaveOpen: true);
        pipeStream = stream;
        OwnershipTransferred = true;
        return stream;
    }

    public async ValueTask DisposeAsync()
    {
        Exception? streamDisposeError = null;
        if (pipeStream is { } stream)
        {
            pipeStream = null;
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                if (!PrimaryFaulted)
                {
                    streamDisposeError = ex;
                }
            }
        }

        if (OwnershipTransferred)
        {
            await PipeAbandonedReadRegistry.CompletePipeSafelyAsync(
                reader,
                suppressCleanupFailure: PrimaryFaulted || streamDisposeError is not null).ConfigureAwait(false);
        }

        if (streamDisposeError is not null)
        {
            ExceptionDispatchInfo.Capture(streamDisposeError).Throw();
        }
    }
}
