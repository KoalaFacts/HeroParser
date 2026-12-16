using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed partial class FixedWidthPipeSequenceReader
{
    internal ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        if (lastMoveNextAbortedForRetry)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, false);
        }

        int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
        if (prevLifecycle == STATE_DISPOSED)
        {
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader)));
        }

        if (prevLifecycle != STATE_IDLE)
        {
            return ValueTask.FromException<bool>(
                new NotSupportedException($"Concurrent MoveNextAsync calls on {nameof(FixedWidthPipeSequenceReader)} are not supported."));
        }

        bool handedOffToSlow = false;
        try
        {
            // Current is invalid after any MoveNextAsync attempt, even one canceled
            // before a new PipeReader read. Buffered bytes remain available to retry.
            HasCurrent = false;
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<bool>(cancellationToken);
            }

            if (!Completed && SuppressCleanupFailure)
            {
                SuppressCleanupFailure = false;
            }

            if (auxState is { HasDeferredResult: true } cold)
            {
                cold.HasDeferredResult = false;
                if (cold.DeferredResult)
                {
                    HasCurrent = true;
                    return ValueTask.FromResult(true);
                }

                Completed = true;
                return ValueTask.FromResult(false);
            }

            if (Completed)
            {
                return ValueTask.FromResult(false);
            }

            bool releaseBufferedFirst = false;
            if (CanUseBufferedFastPath())
            {
                try
                {
                    if (TryAdvanceBuffered(cancellationToken, allowRelease: false, out bool hasMore))
                    {
                        return ValueTask.FromResult(hasMore);
                    }

                    releaseBufferedFirst = true;
                }
                catch (OperationCanceledException oce)
                {
                    return FromCanceledException(oce);
                }
                catch (FixedWidthException ex)
                {
                    SuppressCleanupFailure = true;
                    return ValueTask.FromException<bool>(ex);
                }
            }

            handedOffToSlow = true;
            return MoveNextSlow(cancellationToken, releaseBufferedFirst);
        }
        finally
        {
            if (!handedOffToSlow)
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }
    }

}
