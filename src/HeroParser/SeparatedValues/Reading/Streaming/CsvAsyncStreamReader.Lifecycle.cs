using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Streaming;

public sealed partial class CsvAsyncStreamReader
{
    private void PublishDeferredResultIfLive(bool hasRow)
    {
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
            {
                HasCurrent = false;
                DeferredResult = false;
                return;
            }

            DeferredResult = hasRow;
            HasCurrent = false;
            if (Interlocked.CompareExchange(ref leaseState, state | LEASE_DEFERRED_BIT, state) == state)
            {
                return;
            }
        }
    }

    private void EnterActiveOperation()
    {
        Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
                throw new ObjectDisposedException(nameof(CsvAsyncStreamReader));

            if (Volatile.Read(ref fastReaders) != 0)
                throw new InvalidOperationException("Concurrent reads on CsvAsyncStreamReader are not supported.");

            if ((state & (LEASE_ACTIVE_MASK | LEASE_AWAITING_GET_RESULT_BIT)) != 0)
                throw new InvalidOperationException("Concurrent reads on CsvAsyncStreamReader are not supported.");

            if (Interlocked.CompareExchange(ref leaseState, state + 1, state) == state)
            {
                if (Volatile.Read(ref fastReaders) != 0)
                {
                    ExitActiveOperation();
                    throw new InvalidOperationException("Concurrent reads on CsvAsyncStreamReader are not supported.");
                }

                return;
            }
        }
    }

    private bool TryCompleteActiveOperationAwaitingGetResult()
    {
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            bool disposed = (state & LEASE_DISPOSED_BIT) != 0;
            int next = disposed
                ? state - 1
                : ((state - 1) | LEASE_AWAITING_GET_RESULT_BIT);
            if (Interlocked.CompareExchange(ref leaseState, next, state) == state)
            {
                if ((next & (LEASE_DISPOSED_BIT | LEASE_ACTIVE_MASK)) == LEASE_DISPOSED_BIT)
                {
                    HasCurrent = false;
                    DeferredResult = false;
                    ReturnOwnedBuffers();
                }

                return !disposed;
            }
        }
    }

    private void ClearAwaitingGetResult()
        => _ = Interlocked.And(ref leaseState, ~LEASE_AWAITING_GET_RESULT_BIT);

    private void ExitActiveOperation()
    {
        int remaining = Interlocked.Decrement(ref leaseState);
        if ((remaining & (LEASE_DISPOSED_BIT | LEASE_ACTIVE_MASK)) == LEASE_DISPOSED_BIT)
        {
            HasCurrent = false;
            DeferredResult = false;
            ReturnOwnedBuffers();
        }
    }

    private bool TryBeginDispose()
    {
        Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
                return false;

            if (Interlocked.CompareExchange(
                ref leaseState,
                (state & ~(LEASE_DEFERRED_BIT | LEASE_AWAITING_GET_RESULT_BIT)) | LEASE_DISPOSED_BIT,
                state) == state)
            {
                if ((state & LEASE_ACTIVE_MASK) == 0)
                {
                    HasCurrent = false;
                    DeferredResult = false;
                    ReturnOwnedBuffers();
                }

                Volatile.Read(ref refillDriver)?.StartFallbackDrainPollIfNeeded();
                return true;
            }
        }
    }

    private void WaitForFastReadersToExit()
    {
        SpinWait spinner = default;
        while (Volatile.Read(ref fastReaders) != 0)
            spinner.SpinOnce();
    }

    private void ReturnOwnedBuffers()
    {
        // A fast batch-row operation is not counted in leaseState, so every cleanup path
        // (dispose, slow-path exit, awaiting-get-result completion) must wait for it before
        // returning the pooled buffers it may still be reading.
        WaitForFastReadersToExit();

        if (cursor is null && Interlocked.Exchange(ref columnEndsBuffer!, null!) is { } rentedEnds)
        {
            ArrayPool<int>.Shared.Return(rentedEnds, clearArray: false);
        }

        cursor?.Dispose();
        if (Interlocked.Exchange(ref buffer!, null!) is { } rentedBuf)
        {
            ReturnBuffer(rentedBuf);
        }
    }

    private void ThrowIfDisposed()
    {
        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
            throw new ObjectDisposedException(nameof(CsvAsyncStreamReader));
    }

    /// <summary>
    /// Asynchronously releases resources used by the reader.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        var scope = new DisposeScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeCore()
    {
        if (!TryBeginDispose())
        {
            Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
            return ValueTask.CompletedTask;
        }

        if (!LeaveOpen)
        {
            ValueTask disposeTask;
            try
            {
                disposeTask = stream.DisposeAsync();
            }
            catch
            {
                Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
                throw;
            }

            if (disposeTask.IsCompletedSuccessfully)
            {
                try
                {
                    disposeTask.GetAwaiter().GetResult();
                }
                finally
                {
                    Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
                }

                return ValueTask.CompletedTask;
            }

            return DisposeStreamSlowAsync(this, disposeTask);
        }

        return ValueTask.CompletedTask;
    }

    private static async ValueTask DisposeStreamSlowAsync(CsvAsyncStreamReader owner, ValueTask disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        finally
        {
            Volatile.Read(ref owner.refillDriver)?.DrainOrWaitCompletedAbandonedRead();
        }
    }

    private struct DisposeScope(CsvAsyncStreamReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private byte[] RentBuffer(int minimumLength)
    {
        int bufferSize = minimumLength;
        int maxBuffer = MaxBufferSize;
        if (bufferSize > maxBuffer)
            bufferSize = maxBuffer;
        return ArrayPool<byte>.Shared.Rent(bufferSize);
    }

    private static void ReturnBuffer(byte[] toReturn)
    {
        ArrayPool<byte>.Shared.Return(toReturn, clearArray: false);
    }

    private static int CalculateMaxBufferSize(int maxRowSize)
    {
        if (maxRowSize >= int.MaxValue - MAX_LINE_ENDING_LENGTH)
            return int.MaxValue;
        return maxRowSize + MAX_LINE_ENDING_LENGTH;
    }
}
