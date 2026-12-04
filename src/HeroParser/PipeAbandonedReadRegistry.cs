using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace HeroParser;

internal static partial class PipeAbandonedReadRegistry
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
