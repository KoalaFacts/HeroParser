using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

public partial class HtbStreamWriter
{
    /// <summary>Writes an Int32 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt32(int val)
    {
        var bytes = Reserve(4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, val);
    }

    /// <summary>Writes an Int64 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt64(long val)
    {
        var bytes = Reserve(8);
        BinaryPrimitives.WriteInt64LittleEndian(bytes, val);
    }

    /// <summary>Writes a Single directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteFloat(float val)
    {
        var bytes = Reserve(4);
        BinaryPrimitives.WriteSingleLittleEndian(bytes, val);
    }

    /// <summary>Writes a Double directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDouble(double val)
    {
        var bytes = Reserve(8);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, val);
    }

    /// <summary>Writes a Decimal directly into the stream buffer without heap allocations.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDecimal(decimal val)
    {
        var bytes = Reserve(16);
        if (BitConverter.IsLittleEndian)
        {
            decimal.GetBits(val, MemoryMarshal.Cast<byte, int>(bytes));
            return;
        }

        Span<int> decimalBits = stackalloc int[4];
        decimal.GetBits(val, decimalBits);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, decimalBits[0]);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], decimalBits[1]);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[8..], decimalBits[2]);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[12..], decimalBits[3]);
    }

    /// <summary>Writes a Boolean directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBoolean(bool val)
    {
        Reserve(1)[0] = (byte)(val ? 1 : 0);
    }

    /// <summary>Writes a DateTime directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDateTime(DateTime val)
    {
        var bytes = Reserve(8);
        BinaryPrimitives.WriteInt64LittleEndian(bytes, val.Ticks);
    }

    /// <summary>Writes a Guid directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteGuid(Guid val)
    {
        var bytes = Reserve(16);
        bool written = val.TryWriteBytes(bytes);
        if (!written)
        {
            throw new HtbException(HtbErrorCode.SerializationError, "Failed to write Guid bytes.");
        }
    }

    /// <summary>Writes a String directly into the stream buffer.</summary>
    public void WriteString(string val)
    {
        ArgumentNullException.ThrowIfNull(val);
        WriteText(val);
    }

    /// <summary>Writes a String value that is not a <see cref="string"/> yet.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteText(ReadOnlySpan<char> val)
    {
        // With room for the longest encoding (3 bytes per char), encode first and store the length afterwards.
        // Multiplied, not divided: a negative rest divided by 3 rounds to 0 and would let an empty value pass.
        int start = bufferPos + 4;
        if (3L * val.Length <= reserveLimit - start)
        {
            int length = EncodeUtf8(val, buffer.AsSpan(start));
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), length);
            bufferPos = start + length;
            return;
        }

        WriteStringMeasured(val);
    }

    private void WriteStringMeasured(ReadOnlySpan<char> val)
    {
        int byteCount = Encoding.UTF8.GetByteCount(val);
        if (byteCount > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"String byte length {byteCount} exceeds maximum HTB payload size of {HtbSchema.MAX_PAYLOAD_BYTES} bytes.");
        }

        EnsureCanWriteBytes(4L + byteCount);
        var bytes = Reserve(4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, byteCount);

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
                Encoding.UTF8.GetBytes(val, temp);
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
        var bytes = Reserve(4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, val.Length);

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
