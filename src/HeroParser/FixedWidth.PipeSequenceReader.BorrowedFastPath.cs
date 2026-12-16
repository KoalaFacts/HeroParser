using HeroParser.FixedWidths;

namespace HeroParser;

internal sealed partial class FixedWidthPipeSequenceReader
{
    /// <summary>
    /// Borrows the next buffered fixed-width record without taking the sequence-reader lifecycle lease.
    /// The async enumerator already serializes row access through its own lifecycle state, matching the
    /// CSV borrowed-row fast path.
    /// </summary>
    internal bool TryMoveNextBorrowedRowFast(
        CancellationToken cancellationToken,
        ref byte[]? rentedBuffer,
        out FixedWidthPipeRow row,
        out Exception? error,
        out bool advanced)
    {
        error = null;
        row = default;
        advanced = false;

        if (Volatile.Read(ref lifecycleState) != STATE_IDLE
            || Completed
            || Volatile.Read(ref lastMoveNextAbortedForRetry)
            || SuppressCleanupFailure
            || auxState is { HasDeferredResult: true } or { AbandonedPendingRead: not null } or { HasUnadvancedRead: true }
            || !BufferedIsTrustedMemory
            || !CanUseBufferedFastPath())
        {
            return false;
        }

        HasCurrent = false;
        try
        {
            if (!TryAdvanceBuffered(cancellationToken, allowRelease: false, out bool hasMore) || !hasMore)
                return false;

            // The caller mirrors MoveNextActive's post-advance cancellation checkpoint: it must
            // complete the reader and cancel rather than materializing another row.
            advanced = true;
            if (cancellationToken.IsCancellationRequested)
                return false;

            row = CreateBorrowedCurrentRowCore(ref rentedBuffer);
            return true;
        }
        catch (OperationCanceledException oce)
        {
            error = oce;
            return false;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (ex is FixedWidthException)
                SuppressCleanupFailure = true;
            error = ex;
            return false;
        }
    }
}
