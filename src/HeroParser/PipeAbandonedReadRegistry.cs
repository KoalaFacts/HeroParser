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
            // When prior AdvanceTo(End, End) already forwarded on Pipe.Reader or StreamPipeReader (including an
            // empty EOF segment where Memory.Length == 0 and Next is null), do not replay stale SequencePositions.
            bool segmentAlreadyFreed = savedConsumed.GetObject() is ReadOnlySequenceSegment<byte> seg
                && ((seg.Memory.Length == 0 && seg.Next is null) || seg.Memory.Length < savedConsumed.GetInteger());
            if (!segmentAlreadyFreed)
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
            bool segmentAlreadyFreed = savedConsumed.GetObject() is ReadOnlySequenceSegment<byte> seg
                && ((seg.Memory.Length == 0 && seg.Next is null) || seg.Memory.Length < savedConsumed.GetInteger());
            if (!segmentAlreadyFreed)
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
            }

            if (savedWasCompleted)
            {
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
            if (savedWasCompleted && !probe1.IsCanceled)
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
        // positions now before reading further from the underlying stream, while preserving any signaled cancel.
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

            if (probe1.IsCanceled)
            {
                throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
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
