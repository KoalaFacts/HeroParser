using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

public partial class HtbStreamWriter
{
    // Keeps what one writer borrows from the shared pool bounded; larger output is flushed in pieces of this size.
    private const int MAX_GROWN_BUFFER_BYTES = 1024 * 1024;

    // Blocks of collected output. Their number matters little, but a smaller block is more likely to be in the CPU cache.
    private const int MAX_BLOCK_BYTES = 256 * 1024;

    // Fits every buffer, so Reserve always finds room after a flush.
    private const uint MAX_FIXED_BYTES = 256;

    internal void WriteLengthPrefixedBytes(ReadOnlySpan<byte> bytes)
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

    /// <summary>Gets the next <paramref name="count"/> bytes of the buffer to fill, flushing first when they don't fit.</summary>
    /// <remarks>Slicing the buffer would repeat the bounds check: the limit never exceeds the array.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> Reserve(int count)
    {
        if (reserveLimit - bufferPos < count)
            EnsureBuffer(count);
        int start = bufferPos;
        bufferPos = start + count;
        return MemoryMarshal.CreateSpan(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), start), count);
    }

    /// <summary>
    /// Gets the next <paramref name="count"/> bytes of the output to fill. For source-generated binders, which write
    /// neighboring fixed-size values together; application code does not need it.
    /// </summary>
    /// <param name="count">The number of bytes, at most 256.</param>
    /// <returns>The bytes, all of which the caller must set before the next write.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetFixedBytes(int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)count, MAX_FIXED_BYTES, nameof(count));
        return Reserve(count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnsureBuffer(int count)
    {
        EnsureCanWriteBytes(count);
        if (buffer.Length - bufferPos >= count || TryGrowBuffer(count)) return;
        Flush();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask EnsureBufferAsync(int count, CancellationToken cancellationToken)
    {
        EnsureCanWriteBytes(count);
        if (buffer.Length - bufferPos >= count || TryGrowBuffer(count)) return default;
        return FlushInternalAsync(cancellationToken);
    }

    /// <summary>Makes room without counting the bytes against the output limit, for values that check it themselves.</summary>
    internal ValueTask MakeRoomAsync(int count, CancellationToken cancellationToken)
        => HasBufferSpace(count) || TryGrowBuffer(count) ? default : FlushInternalAsync(cancellationToken);

    private bool TryGrowBuffer(int count)
    {
        if (collectedOutput is not null)
            return TryStartNextBlock(collectedOutput, count);

        long needed = (long)bufferPos + count;
        if (!growsBuffer || needed > MAX_GROWN_BUFFER_BYTES)
            return false;

        byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max((int)needed, Math.Min(buffer.Length * 2, MAX_GROWN_BUFFER_BYTES)));
        buffer.AsSpan(0, bufferPos).CopyTo(larger);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = larger;
        SetMaxOutputSize(maxOutputSizeLimit);
        return true;
    }

    /// <summary>Hands the buffer over instead of copying it, and continues in a new one.</summary>
    private bool TryStartNextBlock(PooledOutputStream output, int count)
    {
        if (count > MAX_BLOCK_BYTES)
            return false;

        byte[] next = ArrayPool<byte>.Shared.Rent(Math.Max(count, Math.Min(buffer.Length * 2, MAX_BLOCK_BYTES)));
        output.Append(buffer, bufferPos);
        buffer = next;
        bytesWrittenTotal += bufferPos;
        bufferPos = 0;
        SetMaxOutputSize(maxOutputSizeLimit);
        return true;
    }

    /// <summary>Gets everything written as an array, when the destination is a <see cref="PooledOutputStream"/>.</summary>
    internal byte[] ToArray()
    {
        EnsureCanWriteBytes(0);
        byte[] output = collectedOutput!.ToArray(buffer.AsSpan(0, bufferPos));
        bufferPos = 0;
        return output;
    }

    internal void SetMaxOutputSize(long? maxOutputSize)
    {
        maxOutputSizeLimit = maxOutputSize;
        reserveLimit = maxOutputSize.HasValue ? 0 : buffer.Length;
    }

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
