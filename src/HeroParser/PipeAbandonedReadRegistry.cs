using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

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

internal interface IPipeUnadvancedReadState
{
    void RestoreUnadvancedRead(SequencePosition consumed, SequencePosition examined, bool wasCompleted);
}

internal static class PipeAbandonedReadRegistry
{
    private sealed class Bucket
    {
        public readonly List<IPipeAbandonedRead> Entries = [];

        ~Bucket()
        {
            int remaining;
            lock (Entries)
            {
                remaining = Entries.Count;
                Entries.Clear();
            }

            if (remaining != 0)
            {
                _ = Interlocked.Add(ref activeCount, -remaining);
            }
        }
    }

    private static readonly ConditionalWeakTable<PipeReader, Bucket> table = [];
    private static int activeCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasActiveReads(PipeReader reader)
        => Volatile.Read(ref activeCount) != 0 && table.TryGetValue(reader, out Bucket? bucket) && HasEntries(bucket.Entries);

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
        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out Bucket? bucket))
        {
            return;
        }

        DrainCompletedBucket(bucket.Entries);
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

        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out Bucket? bucket))
        {
            activeDrainTask = null;
            return true;
        }

        return TryPrepareBucketForDispose(bucket.Entries, out activeDrainTask);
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

        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out Bucket? bucket))
        {
            activeDrainTask = null;
            return true;
        }

        return TryWaitBucketForInFlightAdvance(bucket.Entries, out activeDrainTask);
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
        catch (Exception ex) when (ex is not StackOverflowException && suppressCleanupFailure)
        {
            // Preserve the primary read failure when async reacquire cleanup faults.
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
        if (Volatile.Read(ref activeCount) == 0 || !table.TryGetValue(reader, out Bucket? bucket))
        {
            activeDrainTask = null;
            return true;
        }

        return TryDrainBucket(bucket.Entries, out activeDrainTask);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSystemPipeSegment(SequencePosition position)
        => position.GetObject() is ReadOnlySequenceSegment<byte> seg
            && seg.GetType().Assembly == typeof(Pipe).Assembly;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsEmptySystemSegmentAtZero(SequencePosition position)
        => IsSystemPipeSegment(position)
            && ((ReadOnlySequenceSegment<byte>)position.GetObject()!).Memory.Length == 0
            && ((ReadOnlySequenceSegment<byte>)position.GetObject()!).Next is null
            && position.GetInteger() == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAlreadyAdvancedEmptySystemSegment(SequencePosition position, Exception advanceEx)
        => advanceEx is InvalidOperationException
            && string.Equals(advanceEx.Source, "System.IO.Pipelines", StringComparison.Ordinal)
            && IsEmptySystemSegmentAtZero(position);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSegmentAlreadyFreed(SequencePosition position)
        => position.GetObject() is ReadOnlySequenceSegment<byte> seg
            && seg.Memory.Length < position.GetInteger();

    private static bool TryProbeSystemPipeAdvanceState(
        PipeReader reader,
        out bool shouldSkipAdvance,
        out bool needsPipeReacquire,
        out Exception? probeError)
    {
        shouldSkipAdvance = false;
        needsPipeReacquire = false;
        try
        {
            reader.AdvanceTo(default, default);
        }
        catch (InvalidOperationException ex) when (string.Equals(ex.Source, "System.IO.Pipelines", StringComparison.Ordinal))
        {
            // Pipe.Reader has no active reading operation: prior AdvanceTo already forwarded
            // before throwing (even if the writer recycled and flushed the segment).
            shouldSkipAdvance = true;
            probeError = null;
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            probeError = ex;
            return false;
        }

        try
        {
            reader.AdvanceTo(default, default);
        }
        catch (InvalidOperationException ex) when (string.Equals(ex.Source, "System.IO.Pipelines", StringComparison.Ordinal))
        {
            // First AdvanceTo(default, default) ended an active Pipe.Reader read without moving cursors.
            needsPipeReacquire = true;
            probeError = null;
            return true;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            probeError = ex;
            return false;
        }

        // Stateless reader (for example StreamPipeReader): both AdvanceTo(default, default) calls were no-ops.
        probeError = null;
        return true;
    }

    private static bool TryReacquirePipeRead(
        PipeReader reader,
        out ValueTask<ReadResult> pendingReacquire,
        out bool isPendingAsync,
        out bool sawCancel,
        out Exception? error)
    {
        sawCancel = false;
        try
        {
            if (reader.TryRead(out ReadResult syncProbe))
            {
                if (!syncProbe.IsCanceled)
                {
                    pendingReacquire = default;
                    isPendingAsync = false;
                    error = null;
                    return true;
                }

                sawCancel = true;
                if (reader.TryRead(out _))
                {
                    pendingReacquire = default;
                    isPendingAsync = false;
                    error = null;
                    return true;
                }
            }
        }
        catch (Exception probeEx) when (probeEx is InvalidOperationException or NotSupportedException)
        {
            // Async-only wrapper or reader with active state: fall back to ReadAsync below.
        }
        catch (Exception otherProbeEx) when (otherProbeEx is not StackOverflowException)
        {
            pendingReacquire = default;
            isPendingAsync = false;
            error = otherProbeEx;
            return false;
        }

        ValueTask<ReadResult> attempt;
        try
        {
            attempt = reader.ReadAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            pendingReacquire = default;
            isPendingAsync = false;
            error = ex;
            return false;
        }

        if (!attempt.IsCompleted)
        {
            pendingReacquire = attempt;
            isPendingAsync = true;
            error = null;
            return true;
        }

        ReadResult firstResult;
        try
        {
            firstResult = attempt.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            pendingReacquire = default;
            isPendingAsync = false;
            error = ex;
            return false;
        }

        if (!sawCancel && firstResult.IsCanceled)
        {
            sawCancel = true;
            try
            {
                attempt = reader.ReadAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                pendingReacquire = default;
                isPendingAsync = false;
                error = ex;
                return false;
            }

            if (!attempt.IsCompleted)
            {
                pendingReacquire = attempt;
                isPendingAsync = true;
                error = null;
                return true;
            }

            try
            {
                _ = attempt.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                pendingReacquire = default;
                isPendingAsync = false;
                error = ex;
                return false;
            }
        }

        pendingReacquire = default;
        isPendingAsync = false;
        error = null;
        return true;
    }

    private static async ValueTask<ReadResult> FinishPipeReacquireAndReadAsync(
        PipeReader reader,
        ValueTask<ReadResult> reacquire,
        bool sawCancel,
        SequencePosition savedConsumed,
        SequencePosition savedExamined,
        bool savedWasCompleted,
        IPipeUnadvancedReadState? unadvancedState,
        CancellationToken cancellationToken)
    {
        try
        {
            ReadResult result = await reacquire.ConfigureAwait(false);
            if (!sawCancel && result.IsCanceled)
            {
                sawCancel = true;
                _ = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            _ = ex;
            unadvancedState?.RestoreUnadvancedRead(savedConsumed, savedExamined, savedWasCompleted);
            throw;
        }

        try
        {
            reader.AdvanceTo(savedConsumed, savedExamined);
            if (sawCancel)
            {
                reader.CancelPendingRead();
            }
        }
        catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
        {
            if (!IsAlreadyAdvancedEmptySystemSegment(savedConsumed, advanceEx))
            {
                unadvancedState?.RestoreUnadvancedRead(savedConsumed, savedExamined, savedWasCompleted);
                throw;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class PendingReacquireRelease : IPipeAbandonedRead
    {
        private readonly PipeReader reader;
        private readonly SequencePosition savedConsumed;
        private readonly bool savedWasCompleted;
        private readonly IPipeUnadvancedReadState? unadvancedState;
        private bool sawCancel;
        private int completed;

        public PendingReacquireRelease(
            PipeReader reader,
            ValueTask<ReadResult> pendingReacquire,
            bool initialSawCancel,
            SequencePosition savedConsumed,
            bool savedWasCompleted,
            IPipeUnadvancedReadState? unadvancedState)
        {
            this.reader = reader;
            this.savedConsumed = savedConsumed;
            this.savedWasCompleted = savedWasCompleted;
            this.unadvancedState = unadvancedState;
            sawCancel = initialSawCancel;
            Register(reader, this);
            Task = CompleteAsync(pendingReacquire);
        }

        public Task Task { get; }
        public bool IsAborted => Volatile.Read(ref completed) != 0;
        public bool TryDrainCompleted() => IsAborted;
        public bool TryDrainOrGetActiveDrainTask(out Task? activeDrainTask) => TryGetTaskOrComplete(out activeDrainTask);
        public bool TryPrepareForDispose(out Task? activeDrainTask) => TryGetTaskOrComplete(out activeDrainTask);
        public bool TryWaitForInFlightAdvance(out Task? activeDrainTask) => TryGetTaskOrComplete(out activeDrainTask);

        private bool TryGetTaskOrComplete(out Task? activeDrainTask)
        {
            if (Volatile.Read(ref completed) != 0)
            {
                activeDrainTask = null;
                return true;
            }

            activeDrainTask = Task;
            return false;
        }

        private async Task CompleteAsync(ValueTask<ReadResult> pendingReacquire)
        {
            try
            {
                ReadResult result = await pendingReacquire.ConfigureAwait(false);
                if (!sawCancel && result.IsCanceled)
                {
                    sawCancel = true;
                    _ = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                }

                try
                {
                    reader.AdvanceTo(savedConsumed, savedConsumed);
                    if (sawCancel)
                    {
                        reader.CancelPendingRead();
                    }
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException && IsAlreadyAdvancedEmptySystemSegment(savedConsumed, advanceEx))
                {
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                _ = ex;
                unadvancedState?.RestoreUnadvancedRead(savedConsumed, savedConsumed, savedWasCompleted);
                throw;
            }
            finally
            {
                Volatile.Write(ref completed, 1);
                Unregister(reader, this);
            }
        }
    }

    public static bool TryReleaseUnadvancedRead(PipeReader reader, ref SequencePosition consumed, out Exception? error)
        => TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted: false, out error, unadvancedState: null, out _);

    public static bool TryReleaseUnadvancedRead(
        PipeReader reader,
        ref SequencePosition consumed,
        bool wasCompleted,
        out Exception? error,
        IPipeUnadvancedReadState? unadvancedState,
        out Task? pendingReleaseTask)
    {
        pendingReleaseTask = null;
        SequencePosition savedConsumed = consumed;
        consumed = default;
        if (IsSegmentAlreadyFreed(savedConsumed))
        {
            error = null;
            return true;
        }

        // Probe System.IO.Pipelines state BEFORE TryRead: calling Pipe.Reader.TryRead when NotReading
        // creates ReadingTentative, which would otherwise look like an active read to AdvanceTo(default, default).
        if (IsSystemPipeSegment(savedConsumed))
        {
            if (!TryProbeSystemPipeAdvanceState(reader, out bool skipAdvance, out bool needsPipeReacquire, out Exception? probeError))
            {
                consumed = savedConsumed;
                error = probeError;
                return false;
            }

            if (skipAdvance)
            {
                error = null;
                return true;
            }

            bool sawCancel = false;
            if (needsPipeReacquire)
            {
                if (IsEmptySystemSegmentAtZero(savedConsumed))
                {
                    error = null;
                    return true;
                }

                if (!TryReacquirePipeRead(reader, out ValueTask<ReadResult> pendingReacquire, out bool isPendingAsync, out sawCancel, out Exception? reacquireError))
                {
                    consumed = savedConsumed;
                    error = reacquireError;
                    return false;
                }

                if (isPendingAsync)
                {
                    var release = new PendingReacquireRelease(reader, pendingReacquire, sawCancel, savedConsumed, wasCompleted, unadvancedState);
                    pendingReleaseTask = release.Task;
                    error = null;
                    return true;
                }
            }

            try
            {
                reader.AdvanceTo(savedConsumed, savedConsumed);
                if (sawCancel)
                {
                    reader.CancelPendingRead();
                }
            }
            catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
            {
                if (!IsAlreadyAdvancedEmptySystemSegment(savedConsumed, advanceEx))
                {
                    consumed = savedConsumed;
                    error = advanceEx;
                    return false;
                }
            }

            error = null;
            return true;
        }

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

        ReadResult activeProbe = probe1;
        bool isStatefulReader = false;
        try
        {
            // Pipe.Reader sets single-read active state on probe1 so a second TryRead immediately throws
            // InvalidOperationException, whereas stateless readers such as StreamPipeReader return true again.
            // When probe1 observed CancelPendingRead(), Pipe.Reader enters ReadingTentative so probe2
            // starts the actual Reading operation and probe3 throws InvalidOperationException.
            bool gotProbe2 = reader.TryRead(out ReadResult probe2);
            if (probe1.IsCanceled && gotProbe2)
            {
                activeProbe = probe2;
                _ = reader.TryRead(out _);
            }
        }
        catch (Exception probe2Ex) when (probe2Ex is InvalidOperationException or NotSupportedException)
        {
            isStatefulReader = true;
        }
        catch (Exception otherProbe2Ex) when (otherProbe2Ex is not StackOverflowException)
        {
            consumed = activeProbe.Buffer.Start;
            error = otherProbe2Ex;
            return false;
        }

        if (isStatefulReader)
        {
            SequencePosition freshStart = activeProbe.Buffer.Start;
            SequencePosition freshExamined = wasCompleted && activeProbe.Buffer.IsEmpty
                ? activeProbe.Buffer.End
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

        // Stateless reader (for example PipeReader.Create(Stream)): probe1 did not advance or recycle segments.
        if (activeProbe.Buffer.IsEmpty)
        {
            if (activeProbe.Buffer.Start.GetObject() is not null)
            {
                try
                {
                    reader.AdvanceTo(activeProbe.Buffer.Start, activeProbe.Buffer.End);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    consumed = activeProbe.Buffer.Start;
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
        out bool completedWithoutRead,
        IPipeUnadvancedReadState? unadvancedState = null)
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

        if (IsSegmentAlreadyFreed(savedConsumed) || IsSegmentAlreadyFreed(savedExamined))
        {
            if (savedWasCompleted)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        // Probe System.IO.Pipelines state BEFORE TryRead so Pipe.Reader never enters ReadingTentative
        // on an empty NotReading pipe, and wrappers throwing NotSupportedException from TryRead are handled uniformly.
        if (IsSystemPipeSegment(savedConsumed))
        {
            if (!TryProbeSystemPipeAdvanceState(reader, out bool skipAdvance, out bool needsPipeReacquire, out Exception? probeError))
            {
                hasUnadvancedRead = true;
                consumed = savedConsumed;
                examined = savedExamined;
                wasCompleted = savedWasCompleted;
                ExceptionDispatchInfo.Capture(probeError!).Throw();
            }

            bool sawCancel = false;
            if (!skipAdvance)
            {
                bool handledEmptyReacquireClose = false;
                if (needsPipeReacquire)
                {
                    if (savedConsumed.Equals(savedExamined) && IsEmptySystemSegmentAtZero(savedConsumed))
                    {
                        handledEmptyReacquireClose = true;
                    }
                    else
                    {
                        if (!TryReacquirePipeRead(reader, out ValueTask<ReadResult> pendingReacquire, out bool isPendingAsync, out sawCancel, out Exception? reacquireError))
                        {
                            hasUnadvancedRead = true;
                            consumed = savedConsumed;
                            examined = savedExamined;
                            wasCompleted = savedWasCompleted;
                            ExceptionDispatchInfo.Capture(reacquireError!).Throw();
                        }

                        if (isPendingAsync)
                        {
                            completedWithoutRead = false;
                            return FinishPipeReacquireAndReadAsync(
                                reader,
                                pendingReacquire,
                                sawCancel,
                                savedConsumed,
                                savedExamined,
                                savedWasCompleted,
                                unadvancedState,
                                cancellationToken);
                        }
                    }
                }

                if (!handledEmptyReacquireClose)
                {
                    try
                    {
                        reader.AdvanceTo(savedConsumed, savedExamined);
                        if (sawCancel)
                        {
                            reader.CancelPendingRead();
                        }
                    }
                    catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                    {
                        if (!IsAlreadyAdvancedEmptySystemSegment(savedConsumed, advanceEx))
                        {
                            hasUnadvancedRead = true;
                            consumed = savedConsumed;
                            examined = savedExamined;
                            wasCompleted = savedWasCompleted;
                            throw;
                        }
                    }
                }
            }

            if (savedWasCompleted && !sawCancel)
            {
                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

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

        ReadResult activeProbe = probe1;
        bool isStatefulReader = false;
        try
        {
            bool gotProbe2 = reader.TryRead(out ReadResult probe2);
            if (probe1.IsCanceled && gotProbe2)
            {
                activeProbe = probe2;
                _ = reader.TryRead(out _);
            }
        }
        catch (Exception probe2Ex) when (probe2Ex is InvalidOperationException or NotSupportedException)
        {
            isStatefulReader = true;
        }
        catch (Exception otherProbe2Ex) when (otherProbe2Ex is not StackOverflowException)
        {
            hasUnadvancedRead = true;
            consumed = activeProbe.Buffer.Start;
            examined = activeProbe.Buffer.Start;
            wasCompleted = false;
            throw;
        }

        if (isStatefulReader)
        {
            if (savedWasCompleted && !probe1.IsCanceled)
            {
                SequencePosition freshExamined = activeProbe.Buffer.IsEmpty ? activeProbe.Buffer.End : activeProbe.Buffer.Start;
                try
                {
                    reader.AdvanceTo(activeProbe.Buffer.Start, freshExamined);
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                {
                    hasUnadvancedRead = true;
                    consumed = activeProbe.Buffer.Start;
                    examined = freshExamined;
                    wasCompleted = activeProbe.IsCompleted && activeProbe.Buffer.IsEmpty;
                    throw;
                }

                completedWithoutRead = true;
                return default;
            }

            completedWithoutRead = false;
            ReadResult resultToReturn = probe1.IsCanceled && !activeProbe.IsCanceled
                ? new ReadResult(activeProbe.Buffer, isCanceled: true, isCompleted: activeProbe.IsCompleted)
                : activeProbe;
            return ValueTask.FromResult(resultToReturn);
        }

        // Stateless reader (for example StreamPipeReader): prior AdvanceTo never forwarded, so advance saved
        // positions now before reading further from the underlying stream, while preserving any signaled cancel.
        if (activeProbe.Buffer.IsEmpty)
        {
            if (activeProbe.Buffer.Start.GetObject() is not null)
            {
                try
                {
                    reader.AdvanceTo(activeProbe.Buffer.Start, activeProbe.Buffer.End);
                }
                catch (Exception advanceEx) when (advanceEx is not StackOverflowException)
                {
                    hasUnadvancedRead = true;
                    consumed = activeProbe.Buffer.Start;
                    examined = activeProbe.Buffer.End;
                    wasCompleted = savedWasCompleted || activeProbe.IsCompleted;
                    throw;
                }
            }

            if (probe1.IsCanceled)
            {
                throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
            }

            if (savedWasCompleted || activeProbe.IsCompleted)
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

        if (probe1.IsCanceled)
        {
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (savedWasCompleted)
        {
            completedWithoutRead = true;
            return default;
        }

        completedWithoutRead = false;
        return reader.ReadAsync(cancellationToken);
    }

    internal static Task? CombineDrainTasks(Task? first, Task? second)
        => first is null
            ? second
            : second is null || ReferenceEquals(first, second)
                ? first
                : Task.WhenAll(first, second);

    public static void Register(PipeReader reader, IPipeAbandonedRead read)
    {
        List<IPipeAbandonedRead> entries = table.GetOrCreateValue(reader).Entries;
        lock (entries)
        {
            if (!entries.Contains(read))
            {
                entries.Add(read);
                _ = Interlocked.Increment(ref activeCount);
            }
        }
    }

    public static void Unregister(PipeReader reader, IPipeAbandonedRead read)
    {
        if (table.TryGetValue(reader, out Bucket? bucket))
        {
            List<IPipeAbandonedRead> entries = bucket.Entries;
            lock (entries)
            {
                if (entries.Remove(read))
                {
                    _ = Interlocked.Decrement(ref activeCount);
                }
            }
        }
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
