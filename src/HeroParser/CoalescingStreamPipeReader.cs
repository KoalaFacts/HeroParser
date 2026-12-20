using System.Buffers;
using System.IO.Pipelines;

namespace HeroParser;

/// <summary>
/// Internal coalescing adapter for a <c>StreamPipeReader</c>: fills a pooled contiguous buffer from
/// multiple synchronous 4 KiB pipe reads so the CSV cursor can scan a larger single-segment window,
/// while never blocking for more data once some data is available and an inner read would be async.
/// </summary>
internal sealed class CoalescingStreamPipeReader : PipeReader
{
    private const string STREAM_PIPE_READER_TYPE = "System.IO.Pipelines.StreamPipeReader";

    private readonly PipeReader inner;
    private readonly int targetSize;
    private byte[] buffer = [];
    private int start;
    private int end;
    private bool sourceCompleted;
    private bool bufferReturned;
    private bool passthrough;
    private bool coalescingStarted;
    private Task<ReadResult>? pendingRead;

    private CoalescingStreamPipeReader(PipeReader inner, int targetSize)
    {
        this.inner = inner;
        this.targetSize = targetSize;
    }

    internal static PipeReader? TryWrap(PipeReader reader, int targetSize)
        => string.Equals(reader.GetType().FullName, STREAM_PIPE_READER_TYPE, StringComparison.Ordinal)
            ? new CoalescingStreamPipeReader(reader, targetSize)
            : null;

    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        => ReadCoreAsync(cancellationToken);

    private async ValueTask<ReadResult> ReadCoreAsync(CancellationToken cancellationToken)
    {
        if (bufferReturned)
        {
            return await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        if (passthrough)
        {
            return await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (start > 0)
        {
            int remaining = end - start;
            if (remaining > 0)
                Buffer.BlockCopy(buffer, start, buffer, 0, remaining);
            start = 0;
            end = remaining;
        }

        while (!sourceCompleted)
        {
            ReadResult part;
            if (pendingRead is { } pending)
            {
                try
                {
                    part = cancellationToken.CanBeCanceled
                        ? await pending.WaitAsync(cancellationToken).ConfigureAwait(false)
                        : await pending.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !pending.IsCompleted)
                {
                    // Keep the inner read pending for the next caller/token.
                    throw;
                }
                catch
                {
                    if (pending.IsCompleted)
                        pendingRead = null;
                    throw;
                }

                pendingRead = null;
            }
            else
            {
                if (cancellationToken.IsCancellationRequested)
                    cancellationToken.ThrowIfCancellationRequested();

                // Inner reads are started with no token and observed through WaitAsync below,
                // so a canceled caller never poisons a pending read for the next MoveNextAsync.
                ValueTask<ReadResult> task = inner.ReadAsync(CancellationToken.None);
                if (task.IsCompletedSuccessfully)
                {
                    part = task.Result;
                }
                else
                {
                    Task<ReadResult> pendingTask = task.AsTask();
                    if (end > 0)
                    {
                        pendingRead = pendingTask;
                        break;
                    }

                    pendingRead = pendingTask;
                    try
                    {
                        part = cancellationToken.CanBeCanceled
                            ? await pendingTask.WaitAsync(cancellationToken).ConfigureAwait(false)
                            : await pendingTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !pendingTask.IsCompleted)
                    {
                        throw;
                    }
                    catch
                    {
                        if (pendingTask.IsCompleted)
                            pendingRead = null;
                        throw;
                    }

                    pendingRead = null;
                }
            }

            if (part.IsCanceled)
            {
                if (end == 0)
                {
                    // No copied bytes to preserve: pass the inner canceled buffer through so the
                    // caller's released position reaches the inner reader unchanged.
                    return new ReadResult(part.Buffer, true, false);
                }

                inner.AdvanceTo(part.Buffer.Start);
                return new ReadResult(default, true, false);
            }

            if (!coalescingStarted && part.Buffer.Length < 1024)
            {
                // Tiny/trickled reads gain nothing from coalescing and keep the original
                // segmentation-dependent diagnostics by staying on the inner reader.
                passthrough = true;
                return part;
            }

            int length = checked((int)part.Buffer.Length);
            if (length > 0)
            {
                EnsureCapacity(end + length);
                part.Buffer.CopyTo(buffer.AsSpan(end));
                end += length;
                coalescingStarted = true;
            }

            inner.AdvanceTo(part.Buffer.End);
            if (part.IsCompleted)
            {
                sourceCompleted = true;
                break;
            }

            if (length == 0 || end >= targetSize)
                break;
        }

        return new ReadResult(new ReadOnlySequence<byte>(buffer, 0, end), false, sourceCompleted);
    }

    public override void AdvanceTo(SequencePosition consumed)
        => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        object? segment = consumed.GetObject();
        if (segment is null)
            return;

        if (segment is not (byte[] or ArraySegment<byte>))
        {
            // Canceled inner buffer passthrough: forward to the underlying reader unchanged.
            inner.AdvanceTo(consumed, examined);
            return;
        }

        int offset = consumed.GetInteger();
        if (offset <= 0)
            return;
        if (offset >= end)
        {
            start = 0;
            end = 0;
            return;
        }

        start = offset;
    }

    public override bool TryRead(out ReadResult result)
    {
        result = default;
        return false;
    }

    public override void CancelPendingRead() => inner.CancelPendingRead();

    public override void Complete(Exception? exception = null)
    {
        if (pendingRead is { } pending)
        {
            pendingRead = null;
            inner.CancelPendingRead();
            try
            {
                _ = pending.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Completion owns the failure; the abandoned read is discarded.
            }
        }

        ReturnBuffer();
        inner.Complete(exception);
    }

    public override ValueTask CompleteAsync(Exception? exception = null)
        => CompleteCoreAsync(exception);

    private async ValueTask CompleteCoreAsync(Exception? exception)
    {
        if (pendingRead is { } pending)
        {
            pendingRead = null;
            inner.CancelPendingRead();
            try
            {
                _ = await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Completion owns the failure; the abandoned speculative read is discarded.
            }
        }

        ReturnBuffer();
        await inner.CompleteAsync(exception).ConfigureAwait(false);
    }

    private void EnsureCapacity(int required)
    {
        if (required <= buffer.Length)
            return;

        int newSize = buffer.Length == 0
            ? Math.Max(required, Math.Max(targetSize + 8 * 1024, 16 * 1024))
            : Math.Max(required, buffer.Length * 2);
        byte[] next = ArrayPool<byte>.Shared.Rent(newSize);
        if (end > 0)
            Buffer.BlockCopy(buffer, 0, next, 0, end);
        byte[] previous = buffer;
        buffer = next;
        ArrayPool<byte>.Shared.Return(previous);
    }

    private void ReturnBuffer()
    {
        if (bufferReturned)
            return;

        bufferReturned = true;
        if (buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = [];
        }
    }
}
