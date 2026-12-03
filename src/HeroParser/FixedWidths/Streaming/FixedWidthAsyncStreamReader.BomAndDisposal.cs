using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths;
using System.Globalization;

namespace HeroParser.FixedWidths.Streaming;

public sealed partial class FixedWidthAsyncStreamReader
{
    private bool MatchConfiguredPreambleIncrementally()
    {
        int available = byteLength - byteOffset;
        int remainingToCompare = Math.Min(available, configuredPreamble.Length) - preambleMatched;
        if (remainingToCompare <= 0)
        {
            return true;
        }

        ReadOnlySpan<byte> bufferedSlice = byteBuffer.AsSpan(byteOffset + preambleMatched, remainingToCompare);
        ReadOnlySpan<byte> expectedSlice = configuredPreamble.AsSpan(preambleMatched, remainingToCompare);
        if (!bufferedSlice.SequenceEqual(expectedSlice))
        {
            return false;
        }

        preambleMatched += remainingToCompare;
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ResolveStandardBomAsync(CancellationToken cancellationToken)
    {
        while (detectEncoding && byteOffset < byteLength)
        {
            DetectStandardBom(streamEof);
            if (!detectEncoding)
            {
                return;
            }

            if (streamEof)
            {
                detectEncoding = false;
                return;
            }

            if (!IsAmbiguousStandardBomPrefix(byteBuffer.AsSpan(byteOffset, byteLength - byteOffset)))
            {
                // Initial bytes cannot start any standard BOM; stop detection before payload reaches the decoder.
                detectEncoding = false;
                return;
            }

            if (byteOffset > 0)
            {
                var unread = byteBuffer.AsSpan(byteOffset, byteLength - byteOffset);
                unread.CopyTo(byteBuffer);
                byteLength = unread.Length;
                byteOffset = 0;
            }

            if (byteLength == byteBuffer.Length)
            {
                GrowByteBuffer();
            }

            int bytesToRead = Math.Min(readChunkSize, byteBuffer.Length - byteLength);
            cancellationToken.ThrowIfCancellationRequested();
            int moreRead = await ReadIntoByteBufferAsync(byteLength, bytesToRead, cancellationToken).ConfigureAwait(false);
            if (moreRead == 0)
            {
                streamEof = true;
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }

            byteLength += moreRead;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static bool IsAmbiguousStandardBomPrefix(ReadOnlySpan<byte> available)
    {
        return available.Length switch
        {
            1 => available[0] is 0xEF or 0xFE or 0xFF or 0x00,
            2 => IsAmbiguousTwoByteBomPrefix(available[0], available[1]),
            3 => IsAmbiguousThreeByteBomPrefix(available[0], available[1], available[2]),
            _ => false
        };
    }

    private static bool IsAmbiguousTwoByteBomPrefix(byte b0, byte b1) => (b0, b1) switch
    {
        (0xEF, 0xBB) => true,
        (0xFF, 0xFE) => true,
        (0x00, 0x00) => true,
        _ => false
    };

    private static bool IsAmbiguousThreeByteBomPrefix(byte b0, byte b1, byte b2) => (b0, b1, b2) switch
    {
        (0xFF, 0xFE, 0x00) => true,
        (0x00, 0x00, 0xFE) => true,
        _ => false
    };

    private void DetectStandardBom(bool isEof)
    {
        int count = byteLength - byteOffset;
        if (count < 2)
        {
            if (isEof || !IsAmbiguousStandardBomPrefix(byteBuffer.AsSpan(byteOffset, count)))
            {
                detectEncoding = false;
            }

            return;
        }

        var available = byteBuffer.AsSpan(byteOffset, count);

        if (available[0] == 0xFE && available[1] == 0xFF)
        {
            SwitchEncoding(Encoding.BigEndianUnicode);
            byteOffset += 2;
            detectEncoding = false;
            return;
        }

        if (available[0] == 0xFF && available[1] == 0xFE)
        {
            if (count >= 4 && available[2] == 0x00 && available[3] == 0x00)
            {
                SwitchEncoding(Encoding.UTF32);
                byteOffset += 4;
                detectEncoding = false;
                return;
            }

            if (!isEof && (count == 2 || (count == 3 && available[2] == 0x00)))
            {
                return;
            }

            SwitchEncoding(Encoding.Unicode);
            byteOffset += 2;
            detectEncoding = false;
            return;
        }

        if (count >= 3 && available[0] == 0xEF && available[1] == 0xBB && available[2] == 0xBF)
        {
            SwitchEncoding(Encoding.UTF8);
            byteOffset += 3;
            detectEncoding = false;
            return;
        }

        if (count >= 4 && available[0] == 0x00 && available[1] == 0x00 && available[2] == 0xFE && available[3] == 0xFF)
        {
            SwitchEncoding(new UTF32Encoding(bigEndian: true, byteOrderMark: true));
            byteOffset += 4;
            detectEncoding = false;
            return;
        }

        if (count == 2 && !isEof && IsAmbiguousStandardBomPrefix(available))
        {
            return;
        }

        if (count == 3 && !isEof && IsAmbiguousStandardBomPrefix(available))
        {
            return;
        }

        detectEncoding = false;
    }

    private void GrowByteBuffer()
    {
        if (byteBuffer.Length >= maxBufferSize)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.ParseError,
                string.Create(CultureInfo.InvariantCulture, $"Record exceeds maximum size of {maxBufferSize:N0} characters. ") +
                "Ensure records have proper line endings.");
        }

        int nextSize = (int)Math.Min((long)byteBuffer.Length * 2, maxBufferSize);
        var newBuffer = bytePool.Rent(nextSize);
        byteBuffer.AsSpan(0, byteLength).CopyTo(newBuffer);
        bytePool.Return(byteBuffer, clearArray: true);
        byteBuffer = newBuffer;
    }

    private void SwitchEncoding(Encoding detected)
    {
        // Always adopt the auto-detected BOM encoding and its decoder/fallback behavior
        // when the configured encoding's own preamble did not match (e.g., UTF8Encoding(false, true)).
        activeEncoding = detected;
        decoder = detected.GetDecoder();
    }

    internal void Dispose()
    {
        var scope = new DisposeSyncScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
    }

    private void DisposeCore()
    {
        if (!TryBeginDispose())
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            return;
        }

        try
        {
            countingStream.Dispose();
        }
        finally
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        }
    }

    /// <summary>
    /// Asynchronously releases resources used by the reader.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    /// <remarks>
    /// The underlying stream is only closed if <c>leaveOpen</c> was <see langword="false"/> when the reader was created.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        var scope = new DisposeAsyncScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeAsyncCore()
    {
        if (!TryBeginDispose())
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            return ValueTask.CompletedTask;
        }

        ValueTask disposeTask;
        try
        {
            disposeTask = countingStream.DisposeAsync();
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            if (suppressCleanupFailure)
            {
                return ValueTask.CompletedTask;
            }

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
                Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
                Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
            }

            return ValueTask.CompletedTask;
        }

        return DisposeStreamSlowAsync(this, disposeTask);
    }

    private static async ValueTask DisposeStreamSlowAsync(FixedWidthAsyncStreamReader owner, ValueTask disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StackOverflowException && owner.suppressCleanupFailure)
        {
            // Preserve the primary read or setup failure when cleanup also faults.
        }
        finally
        {
            Volatile.Read(ref owner.rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
            Volatile.Read(ref owner.steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        }
    }

    private readonly struct DisposeSyncScope(FixedWidthAsyncStreamReader owner) : IAsyncStateMachine
    {
        public void MoveNext() => owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private struct DisposeAsyncScope(FixedWidthAsyncStreamReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeAsyncCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private void EnterActiveOperation()
    {
        Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
        Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
            {
                throw new ObjectDisposedException(nameof(FixedWidthAsyncStreamReader));
            }

            if ((state & (LEASE_ACTIVE_MASK | LEASE_AWAITING_GET_RESULT_BIT)) != 0)
            {
                throw new InvalidOperationException("Concurrent reads on FixedWidthAsyncStreamReader are not supported.");
            }

            if (Interlocked.CompareExchange(ref leaseState, state + 1, state) == state)
            {
                return;
            }
        }
    }

    private void IncrementActiveLease() => Interlocked.Increment(ref leaseState);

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
                    hasCurrent = false;
                    hasDeferredResult = false;
                    deferredResult = false;
                    ReturnAllPooledBuffers();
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
            hasCurrent = false;
            hasDeferredResult = false;
            deferredResult = false;
            ReturnAllPooledBuffers();
        }
    }

    private bool TryBeginDispose()
    {
        Volatile.Read(ref rawReadSource)?.DrainOrWaitCompletedAbandonedRead();
        Volatile.Read(ref steadyRefillSource)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref leaseState, (state & ~LEASE_AWAITING_GET_RESULT_BIT) | LEASE_DISPOSED_BIT, state) == state)
            {
                hasCurrent = false;
                hasDeferredResult = false;
                deferredResult = false;
                if ((state & LEASE_ACTIVE_MASK) == 0)
                {
                    ReturnAllPooledBuffers();
                }

                Volatile.Read(ref rawReadSource)?.StartFallbackDrainPollIfNeeded();
                Volatile.Read(ref steadyRefillSource)?.StartFallbackDrainPollIfNeeded();
                return true;
            }
        }
    }

    private void ReturnAllPooledBuffers()
    {
        char[]? charBuffer = Interlocked.Exchange(ref buffer, null!);
        if (charBuffer is not null)
        {
            ReturnBuffer(charBuffer);
        }

        stagedOffset = 0;
        stagedLength = 0;
        if (Interlocked.Exchange(ref stagedChars, null) is { } staged)
        {
            ReturnBuffer(staged);
        }

        if (Interlocked.Exchange(ref byteBuffer, null!) is { } bBuf)
        {
            bytePool.Return(bBuf, clearArray: true);
        }
    }

    private char[] RentBuffer(int minimumLength)
    {
        return charPool.Rent(minimumLength);
    }

    private void ReturnBuffer(char[] toReturn)
    {
        charPool.Return(toReturn, clearArray: true);
    }

    private void ThrowIfDisposed()
    {
        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
        {
            throw new ObjectDisposedException(nameof(FixedWidthAsyncStreamReader));
        }
    }
}
