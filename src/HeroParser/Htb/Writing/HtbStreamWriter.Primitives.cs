using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

public partial class HtbStreamWriter
{
    /// <summary>Writes an Int32 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt32(int val)
    {
        EnsureBuffer(4);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), val);
        bufferPos += 4;
    }

    /// <summary>Writes an Int64 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt64(long val)
    {
        EnsureBuffer(8);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(bufferPos), val);
        bufferPos += 8;
    }

    /// <summary>Writes a Single directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteFloat(float val)
    {
        EnsureBuffer(4);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(bufferPos), val);
        bufferPos += 4;
    }

    /// <summary>Writes a Double directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDouble(double val)
    {
        EnsureBuffer(8);
        BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(bufferPos), val);
        bufferPos += 8;
    }

    /// <summary>Writes a Decimal directly into the stream buffer without heap allocations.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDecimal(decimal val)
    {
        EnsureBuffer(16);
        Span<int> decimalBits = stackalloc int[4];
        decimal.GetBits(val, decimalBits);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), decimalBits[0]);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos + 4), decimalBits[1]);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos + 8), decimalBits[2]);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos + 12), decimalBits[3]);
        bufferPos += 16;
    }

    /// <summary>Writes a Boolean directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBoolean(bool val)
    {
        EnsureBuffer(1);
        buffer[bufferPos++] = (byte)(val ? 1 : 0);
    }

    /// <summary>Writes a DateTime directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDateTime(DateTime val)
    {
        EnsureBuffer(8);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(bufferPos), val.Ticks);
        bufferPos += 8;
    }

    /// <summary>Writes a Guid directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteGuid(Guid val)
    {
        EnsureBuffer(16);
        bool written = val.TryWriteBytes(buffer.AsSpan(bufferPos, 16));
        if (!written)
        {
            throw new HtbException(HtbErrorCode.SerializationError, "Failed to write Guid bytes.");
        }
        bufferPos += 16;
    }

    /// <summary>Writes a String directly into the stream buffer.</summary>
    public void WriteString(string val)
    {
        ArgumentNullException.ThrowIfNull(val);
        int byteCount = Encoding.UTF8.GetByteCount(val);
        if (byteCount > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"String byte length {byteCount} exceeds maximum HTB payload size of {HtbSchema.MAX_PAYLOAD_BYTES} bytes.");
        }

        EnsureCanWriteBytes(4L + byteCount);
        EnsureBuffer(4);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), byteCount);
        bufferPos += 4;

        if (byteCount <= buffer.Length)
        {
            EnsureBuffer(byteCount);
            Encoding.UTF8.GetBytes(val, buffer.AsSpan(bufferPos, byteCount));
            bufferPos += byteCount;
        }
        else
        {
            Flush();
            byte[] temp = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                Encoding.UTF8.GetBytes(val, 0, val.Length, temp, 0);
                stream.Write(temp, 0, byteCount);
                bytesWrittenTotal += byteCount;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
    }

    internal async ValueTask WriteStringAsync(string val, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(val);
        int byteCount = Encoding.UTF8.GetByteCount(val);
        if (byteCount > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"String byte length {byteCount} exceeds maximum HTB payload size of {HtbSchema.MAX_PAYLOAD_BYTES} bytes.");
        }

        EnsureCanWriteBytes(4L + byteCount);
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), byteCount);
        bufferPos += 4;

        if (byteCount <= buffer.Length)
        {
            await EnsureBufferAsync(byteCount, cancellationToken).ConfigureAwait(false);
            Encoding.UTF8.GetBytes(val, buffer.AsSpan(bufferPos, byteCount));
            bufferPos += byteCount;
        }
        else
        {
            await FlushInternalAsync(cancellationToken).ConfigureAwait(false);
            byte[] temp = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                Encoding.UTF8.GetBytes(val, 0, val.Length, temp, 0);
                await stream.WriteAsync(temp.AsMemory(0, byteCount), cancellationToken).ConfigureAwait(false);
                bytesWrittenTotal += byteCount;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
    }

    /// <summary>Writes a FloatArray directly into the stream buffer.</summary>
    public void WriteFloatArray(float[] val)
    {
        ArgumentNullException.ThrowIfNull(val);
        if (val.Length > HtbSchema.MAX_FLOAT_ARRAY_LENGTH)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"Float array length {val.Length} exceeds maximum HTB length of {HtbSchema.MAX_FLOAT_ARRAY_LENGTH} elements.");
        }

        int byteLen = val.Length * 4;
        EnsureCanWriteBytes(4L + byteLen);
        EnsureBuffer(4);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), val.Length);
        bufferPos += 4;

        if (!BitConverter.IsLittleEndian)
        {
            if (val.Length > 0)
            {
                float[] temp = ArrayPool<float>.Shared.Rent(val.Length);
                try
                {
                    val.AsSpan().CopyTo(temp);
                    var intSpan = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(temp.AsSpan(0, val.Length));
                    for (int i = 0; i < intSpan.Length; i++)
                    {
                        intSpan[i] = BinaryPrimitives.ReverseEndianness(intSpan[i]);
                    }

                    var byteSpan = System.Runtime.InteropServices.MemoryMarshal.AsBytes(temp.AsSpan(0, val.Length));
                    if (byteLen <= buffer.Length)
                    {
                        EnsureBuffer(byteLen);
                        byteSpan.CopyTo(buffer.AsSpan(bufferPos, byteLen));
                        bufferPos += byteLen;
                    }
                    else
                    {
                        Flush();
                        stream.Write(byteSpan);
                        bytesWrittenTotal += byteLen;
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(temp);
                }
            }
            return;
        }

        if (byteLen <= buffer.Length)
        {
            EnsureBuffer(byteLen);
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(val.AsSpan()).CopyTo(buffer.AsSpan(bufferPos, byteLen));
            bufferPos += byteLen;
        }
        else
        {
            Flush();
            var floatBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(val.AsSpan());
            stream.Write(floatBytes);
            bytesWrittenTotal += byteLen;
        }
    }

    internal async ValueTask WriteFloatArrayAsync(float[] val, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(val);
        if (val.Length > HtbSchema.MAX_FLOAT_ARRAY_LENGTH)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"Float array length {val.Length} exceeds maximum HTB length of {HtbSchema.MAX_FLOAT_ARRAY_LENGTH} elements.");
        }

        int byteLen = val.Length * 4;
        EnsureCanWriteBytes(4L + byteLen);
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), val.Length);
        bufferPos += 4;

        if (val.Length == 0)
            return;

        if (byteLen <= buffer.Length)
        {
            await EnsureBufferAsync(byteLen, cancellationToken).ConfigureAwait(false);
            CopyFloatBytesLittleEndian(val, buffer.AsSpan(bufferPos, byteLen));
            bufferPos += byteLen;
        }
        else
        {
            await FlushInternalAsync(cancellationToken).ConfigureAwait(false);
            byte[] temp = ArrayPool<byte>.Shared.Rent(byteLen);
            try
            {
                CopyFloatBytesLittleEndian(val, temp.AsSpan(0, byteLen));
                await stream.WriteAsync(temp.AsMemory(0, byteLen), cancellationToken).ConfigureAwait(false);
                bytesWrittenTotal += byteLen;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
    }

    private static void CopyFloatBytesLittleEndian(float[] val, Span<byte> destination)
    {
        if (BitConverter.IsLittleEndian)
        {
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(val.AsSpan()).CopyTo(destination);
            return;
        }

        var intDest = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(destination);
        var intSrc = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(val.AsSpan());
        for (int i = 0; i < intSrc.Length; i++)
        {
            intDest[i] = BinaryPrimitives.ReverseEndianness(intSrc[i]);
        }
    }

}
