using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

public partial class HtbStreamWriter
{
    private void WriteLengthPrefixedBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"Binary payload length {bytes.Length} exceeds maximum HTB payload size of {HtbSchema.MAX_PAYLOAD_BYTES} bytes.");
        }

        EnsureCanWriteBytes(4L + bytes.Length);
        EnsureBuffer(4);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), bytes.Length);
        bufferPos += 4;

        if (bytes.Length == 0)
            return;

        if (bytes.Length <= buffer.Length)
        {
            EnsureBuffer(bytes.Length);
            bytes.CopyTo(buffer.AsSpan(bufferPos));
            bufferPos += bytes.Length;
        }
        else
        {
            Flush();
            stream.Write(bytes);
            bytesWrittenTotal += bytes.Length;
        }
    }

    internal void WriteRawBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;

        EnsureCanWriteBytes(bytes.Length);
        if (bytes.Length <= buffer.Length)
        {
            EnsureBuffer(bytes.Length);
            bytes.CopyTo(buffer.AsSpan(bufferPos));
            bufferPos += bytes.Length;
        }
        else
        {
            Flush();
            stream.Write(bytes);
            bytesWrittenTotal += bytes.Length;
        }
    }

    internal async ValueTask WriteRawBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (bytes.IsEmpty)
            return;

        EnsureCanWriteBytes(bytes.Length);
        if (bytes.Length <= buffer.Length)
        {
            await EnsureBufferAsync(bytes.Length, cancellationToken).ConfigureAwait(false);
            bytes.Span.CopyTo(buffer.AsSpan(bufferPos));
            bufferPos += bytes.Length;
        }
        else
        {
            await FlushInternalAsync(cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            bytesWrittenTotal += bytes.Length;
        }
    }

    /// <summary>
    /// Flushes all buffered writes out to the underlying stream.
    /// </summary>
    public void Flush()
    {
        EnsureCanWriteBytes(0);
        if (bufferPos > 0)
        {
            stream.Write(buffer, 0, bufferPos);
            bytesWrittenTotal += bufferPos;
            bufferPos = 0;
        }
    }

    /// <summary>
    /// Flushes all buffered writes out to the underlying stream asynchronously.
    /// </summary>
    public Task FlushAsync()
        => FlushInternalAsync(activeCancellationToken).AsTask();

    internal async ValueTask FlushInternalAsync(CancellationToken cancellationToken)
    {
        EnsureCanWriteBytes(0);
        if (bufferPos > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, bufferPos), cancellationToken).ConfigureAwait(false);
            bytesWrittenTotal += bufferPos;
            bufferPos = 0;
        }
    }

    internal void ResetBuffer()
    {
        bufferPos = 0;
        bytesWrittenTotal = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasBufferSpace(int count)
        => buffer.Length - bufferPos >= count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureBuffer(int count)
    {
        EnsureCanWriteBytes(count);
        if (buffer.Length - bufferPos >= count) return;
        Flush();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask EnsureBufferAsync(int count, CancellationToken cancellationToken)
    {
        EnsureCanWriteBytes(count);
        if (buffer.Length - bufferPos >= count) return default;
        return FlushInternalAsync(cancellationToken);
    }

    internal void SetMaxOutputSize(long? maxOutputSize) => maxOutputSizeLimit = maxOutputSize;

    internal void EnsureCanWriteBytes(long additionalBytes)
    {
        if (maxOutputSizeLimit is not { } maxOutputSize)
            return;

        long current = bytesWrittenTotal + bufferPos;
        if (current > maxOutputSize || additionalBytes > maxOutputSize - current)
        {
            throw new HtbException(HtbErrorCode.LimitExceeded, "MaxOutputSize limit exceeded.");
        }
    }

    private void CheckDisposed()
    {
        if (isDisposed)
            throw new ObjectDisposedException("HtbStreamWriter");
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;

        try
        {
            Flush();
        }
        catch
        {
            // Suppress exceptions in finalizers/disposes
        }

        ArrayPool<byte>.Shared.Return(buffer);
        if (!leaveOpen)
        {
            stream.Dispose();
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (isDisposed) return;
        isDisposed = true;

        try
        {
            await FlushInternalAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Suppress exceptions in finalizers/disposes
        }

        ArrayPool<byte>.Shared.Return(buffer);
        if (!leaveOpen)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
