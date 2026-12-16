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
    private void ProcessReadResult(ReadResult result, CancellationToken cancellationToken)
    {
        ReadOnlySequence<byte> prevTrusted = RetainedTrustedTail ? bufferedData : default;
        RetainedTrustedTail = false;
        bufferedData = default;

        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel a read without canceling the caller's token.
            // Keep any buffered data unconsumed and unexamined so a retry can resume.
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var originalBuffer = result.Buffer;
        long newBytes = originalBuffer.Length - previousUnreadBytes;
        if (newBytes > 0)
        {
            totalBytesRead += newBytes;
            if (options.MaxInputSize.HasValue && totalBytesRead > options.MaxInputSize.Value)
            {
                ReleaseOrRetainUnadvancedRead(originalBuffer.Start);
            }

            options.ValidateInputSize(totalBytesRead);
        }

        var buffer = originalBuffer;
        if (auxState is { Bom: not null, BomChecked: false } state)
        {
            bool finishedCustomCheck = TryProcessNonUtf8Bom(
                ref buffer,
                result.IsCompleted,
                state,
                out bool customBomMatched);
            if (!finishedCustomCheck)
            {
                previousUnreadBytes = buffer.Length;
                AdvanceOrRetainUnadvancedRead(buffer.Start, buffer.End);
                return;
            }

            if (customBomMatched)
            {
                BomProcessed = true;
            }
        }

        if (!BomProcessed)
        {
            bool bomHandled = BomProcessed;
            bool processResult = FixedWidth.TryProcessUtf8Bom(ref buffer, result.IsCompleted, ref bomHandled, out bool bomDetected);
            BomProcessed = bomHandled;
            if (!processResult)
            {
                previousUnreadBytes = buffer.Length;
                AdvanceOrRetainUnadvancedRead(buffer.Start, buffer.End);
                return;
            }

            if (bomDetected)
            {
                Utf8BomDetected = true;
            }
        }

        bufferedData = buffer;
        BufferedIsCompleted = result.IsCompleted;
        BufferedIsTrustedMemory = new PipeBufferWindow(buffer).IsTrustedMemory(prevTrusted);
        HasBufferedRead = true;
    }

    PipeReader IPipePendingReadHost.PipeReader => reader;
    bool IPipePendingReadHost.HasCompletedPipeReader => PipeCompleted;
    void IPipePendingReadHost.OnPendingReadAwaitingGetResult() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
    void IPipePendingReadHost.OnPendingReadCompleted() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_IDLE, STATE_AWAITING_GET_RESULT);
    void IPipePendingReadHost.OnPendingReadFaulted(Exception exception)
    {
        if (exception is FixedWidthException or IOException)
        {
            SuppressCleanupFailure = true;
        }
    }

    void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        if (keepForDeferredDrain)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.AbandonedPendingRead = cold.PendingRead ?? cold.AbandonedPendingRead;
            cold.PendingRead = null;
        }
        else if (auxState is not null)
        {
            auxState.AbandonedPendingRead = null;
            auxState.PendingRead = null;
        }
    }

    internal bool ConsumeLastMoveNextWasRetryable()
    {
        bool retryable = Volatile.Read(ref lastMoveNextAbortedForRetry);
        if (retryable)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, false);
        }

        return retryable;
    }

    private void DrainAbandonedPendingReadIfCompleted()
    {
        if (auxState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
        {
            cold.AbandonedPendingRead = null;
        }

        PipeAbandonedReadRegistry.DrainCompleted(reader, auxState?.AbandonedPendingRead);
    }

    void IPipePendingReadHost.OnPendingReadAborted(bool preserveRowResult, bool pendingResult)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        if (preserveRowResult)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.HasDeferredResult = true;
            cold.DeferredResult = pendingResult;
            if (!pendingResult)
            {
                currentRowData = default;
            }
        }
        else
        {
            if (auxState is not null)
            {
                auxState.HasDeferredResult = false;
                auxState.DeferredResult = false;
            }

            currentRowData = default;
        }

        HasCurrent = false;
    }

    void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken)
        => ProcessReadResult(result, cancellationToken);

    bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow)
    {
        if (HasBufferedRead)
        {
            return TryAdvanceBuffered(cancellationToken, allowRelease: true, out hasRow);
        }

        hasRow = false;
        return false;
    }

}
