using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

public partial class HtbStreamWriter
{
    /// <summary>Writes a DateTimeOffset directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDateTimeOffset(DateTimeOffset val)
    {
        var bytes = Reserve(10);
        BinaryPrimitives.WriteInt64LittleEndian(bytes, val.Ticks);
        BinaryPrimitives.WriteInt16LittleEndian(bytes[8..], (short)val.Offset.TotalMinutes);
    }

    /// <summary>Writes a DateOnly directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDateOnly(DateOnly val)
    {
        var bytes = Reserve(4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, val.DayNumber);
    }

    /// <summary>Writes a TimeOnly directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteTimeOnly(TimeOnly val)
    {
        var bytes = Reserve(8);
        BinaryPrimitives.WriteInt64LittleEndian(bytes, val.Ticks);
    }

    /// <summary>Writes a TimeSpan directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteTimeSpan(TimeSpan val)
    {
        var bytes = Reserve(8);
        BinaryPrimitives.WriteInt64LittleEndian(bytes, val.Ticks);
    }

    /// <summary>Writes an Int16 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt16(short val)
    {
        var bytes = Reserve(2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes, val);
    }

    /// <summary>Writes a UInt16 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt16(ushort val)
    {
        var bytes = Reserve(2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, val);
    }

    /// <summary>Writes a Byte directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteByte(byte val)
    {
        Reserve(1)[0] = val;
    }

    /// <summary>Writes an SByte directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSByte(sbyte val)
    {
        Reserve(1)[0] = unchecked((byte)val);
    }

    /// <summary>Writes a UInt32 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt32(uint val)
    {
        var bytes = Reserve(4);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, val);
    }

    /// <summary>Writes a UInt64 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt64(ulong val)
    {
        var bytes = Reserve(8);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, val);
    }

    /// <summary>Writes a Char directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteChar(char val)
    {
        var bytes = Reserve(2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, val);
    }

    /// <summary>Writes a Half directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteHalf(Half val)
    {
        var bytes = Reserve(2);
        BinaryPrimitives.WriteHalfLittleEndian(bytes, val);
    }

    /// <summary>Writes an Int128 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt128(Int128 val)
    {
        var bytes = Reserve(16);
        BinaryPrimitives.WriteInt128LittleEndian(bytes, val);
    }

    /// <summary>Writes a UInt128 directly into the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt128(UInt128 val)
    {
        var bytes = Reserve(16);
        BinaryPrimitives.WriteUInt128LittleEndian(bytes, val);
    }

    /// <summary>Writes a byte array directly into the stream buffer.</summary>
    public void WriteByteArray(byte[] val)
    {
        ArgumentNullException.ThrowIfNull(val);
        WriteLengthPrefixedBytes(val.AsSpan());
    }

    /// <summary>Writes a BigInteger directly into the stream buffer.</summary>
    public void WriteBigInteger(BigInteger val)
    {
        int byteCount = val.GetByteCount(isUnsigned: false);
        if (byteCount > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"BigInteger byte length {byteCount} exceeds maximum HTB payload size of {HtbSchema.MAX_PAYLOAD_BYTES} bytes.");
        }

        byte[]? rented = byteCount > 256 ? ArrayPool<byte>.Shared.Rent(byteCount) : null;
        Span<byte> scratch = rented is null ? stackalloc byte[256] : (Span<byte>)rented;
        try
        {
            if (!val.TryWriteBytes(scratch[..byteCount], out int bytesWritten, isUnsigned: false, isBigEndian: false))
            {
                throw new HtbException(HtbErrorCode.SerializationError, "Failed to write BigInteger bytes.");
            }
            WriteLengthPrefixedBytes(scratch[..bytesWritten]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Writes a Uri directly into the stream buffer.</summary>
    public void WriteUri(Uri val)
    {
        ArgumentNullException.ThrowIfNull(val);
        WriteString(val.OriginalString);
    }

    internal ValueTask WriteByteArrayAsync(byte[] val, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(val);
        return WriteLengthPrefixedBytesAsync(val.AsMemory(), cancellationToken);
    }

    internal async ValueTask WriteBigIntegerAsync(BigInteger val, CancellationToken cancellationToken)
    {
        int byteCount = val.GetByteCount(isUnsigned: false);
        if (byteCount > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"BigInteger byte length {byteCount} exceeds maximum HTB payload size of {HtbSchema.MAX_PAYLOAD_BYTES} bytes.");
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, byteCount));
        try
        {
            if (!val.TryWriteBytes(rented.AsSpan(0, byteCount), out int bytesWritten, isUnsigned: false, isBigEndian: false))
            {
                throw new HtbException(HtbErrorCode.SerializationError, "Failed to write BigInteger bytes.");
            }
            await WriteLengthPrefixedBytesAsync(rented.AsMemory(0, bytesWritten), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal ValueTask WriteUriAsync(Uri val, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(val);
        return WriteStringAsync(val.OriginalString, cancellationToken);
    }

    private async ValueTask WriteLengthPrefixedBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (bytes.Length > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.SerializationError,
                $"Binary payload length {bytes.Length} exceeds maximum HTB payload size of {HtbSchema.MAX_PAYLOAD_BYTES} bytes.");
        }

        EnsureCanWriteBytes(4L + bytes.Length);
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), bytes.Length);
        bufferPos += 4;

        if (bytes.Length == 0)
            return;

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

}
