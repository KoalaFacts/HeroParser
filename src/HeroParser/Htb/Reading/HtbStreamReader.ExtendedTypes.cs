using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    /// <summary>Reads a DateTimeOffset directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DateTimeOffset ReadDateTimeOffset()
    {
        EnsureBuffer(10);
        if (bufferLen - bufferPos < 10)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading DateTimeOffset.");
        }
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        short offsetMinutes = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(bufferPos + 8));
        bufferPos += 10;
        return CreateDateTimeOffset(ticks, offsetMinutes);
    }

    /// <summary>Reads a DateTimeOffset asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<DateTimeOffset> ReadDateTimeOffsetAsync()
        => ReadDateTimeOffsetAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<DateTimeOffset> ReadDateTimeOffsetAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(10, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 10)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading DateTimeOffset.");
        }
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        short offsetMinutes = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(bufferPos + 8));
        bufferPos += 10;
        return CreateDateTimeOffset(ticks, offsetMinutes);
    }

    /// <summary>Reads a DateOnly directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DateOnly ReadDateOnly()
    {
        EnsureBuffer(4);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading DateOnly.");
        }
        int dayNumber = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return CreateDateOnly(dayNumber);
    }

    /// <summary>Reads a DateOnly asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<DateOnly> ReadDateOnlyAsync()
        => ReadDateOnlyAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<DateOnly> ReadDateOnlyAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading DateOnly.");
        }
        int dayNumber = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return CreateDateOnly(dayNumber);
    }

    /// <summary>Reads a TimeOnly directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimeOnly ReadTimeOnly()
    {
        EnsureBuffer(8);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading TimeOnly.");
        }
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return CreateTimeOnly(ticks);
    }

    /// <summary>Reads a TimeOnly asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<TimeOnly> ReadTimeOnlyAsync()
        => ReadTimeOnlyAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<TimeOnly> ReadTimeOnlyAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(8, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading TimeOnly.");
        }
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return CreateTimeOnly(ticks);
    }

    /// <summary>Reads a TimeSpan directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimeSpan ReadTimeSpan() => new(ReadInt64());

    /// <summary>Reads a TimeSpan asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<TimeSpan> ReadTimeSpanAsync() => ReadTimeSpanAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<TimeSpan> ReadTimeSpanAsync(CancellationToken cancellationToken)
        => new(await ReadInt64Async(cancellationToken).ConfigureAwait(false));

    /// <summary>Reads an Int16 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public short ReadInt16()
    {
        EnsureBuffer(2);
        if (bufferLen - bufferPos < 2)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int16.");
        }
        short val = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 2;
        return val;
    }

    /// <summary>Reads an Int16 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<short> ReadInt16Async()
        => ReadInt16Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<short> ReadInt16Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(2, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 2)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int16.");
        }
        short val = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 2;
        return val;
    }

    /// <summary>Reads a UInt16 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ReadUInt16()
    {
        EnsureBuffer(2);
        if (bufferLen - bufferPos < 2)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt16.");
        }
        ushort val = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 2;
        return val;
    }

    /// <summary>Reads a UInt16 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ushort> ReadUInt16Async()
        => ReadUInt16Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<ushort> ReadUInt16Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(2, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 2)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt16.");
        }
        ushort val = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 2;
        return val;
    }

    /// <summary>Reads a Byte directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadByte()
    {
        EnsureBuffer(1);
        if (bufferLen - bufferPos < 1)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Byte.");
        }
        return buffer[bufferPos++];
    }

    /// <summary>Reads a Byte asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<byte> ReadByteAsync()
        => ReadByteAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<byte> ReadByteAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(1, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 1)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Byte.");
        }
        return buffer[bufferPos++];
    }

    /// <summary>Reads an SByte directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public sbyte ReadSByte() => unchecked((sbyte)ReadByte());

    /// <summary>Reads an SByte asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<sbyte> ReadSByteAsync() => ReadSByteAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<sbyte> ReadSByteAsync(CancellationToken cancellationToken)
        => unchecked((sbyte)await ReadByteAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Reads a UInt32 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUInt32()
    {
        EnsureBuffer(4);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt32.");
        }
        uint val = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return val;
    }

    /// <summary>Reads a UInt32 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<uint> ReadUInt32Async()
        => ReadUInt32Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<uint> ReadUInt32Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt32.");
        }
        uint val = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return val;
    }

    /// <summary>Reads a UInt64 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ReadUInt64()
    {
        EnsureBuffer(8);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt64.");
        }
        ulong val = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return val;
    }

    /// <summary>Reads a UInt64 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ulong> ReadUInt64Async()
        => ReadUInt64Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<ulong> ReadUInt64Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(8, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt64.");
        }
        ulong val = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return val;
    }

    /// <summary>Reads a Char directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public char ReadChar() => (char)ReadUInt16();

    /// <summary>Reads a Char asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<char> ReadCharAsync() => ReadCharAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<char> ReadCharAsync(CancellationToken cancellationToken)
        => (char)await ReadUInt16Async(cancellationToken).ConfigureAwait(false);

    /// <summary>Reads a Half directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Half ReadHalf()
    {
        EnsureBuffer(2);
        if (bufferLen - bufferPos < 2)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Half.");
        }
        Half val = BinaryPrimitives.ReadHalfLittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 2;
        return val;
    }

    /// <summary>Reads a Half asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<Half> ReadHalfAsync()
        => ReadHalfAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<Half> ReadHalfAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(2, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 2)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Half.");
        }
        Half val = BinaryPrimitives.ReadHalfLittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 2;
        return val;
    }

    /// <summary>Reads an Int128 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Int128 ReadInt128()
    {
        EnsureBuffer(16);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int128.");
        }
        Int128 val = BinaryPrimitives.ReadInt128LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 16;
        return val;
    }

    /// <summary>Reads an Int128 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<Int128> ReadInt128Async()
        => ReadInt128Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<Int128> ReadInt128Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(16, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int128.");
        }
        Int128 val = BinaryPrimitives.ReadInt128LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 16;
        return val;
    }

    /// <summary>Reads a UInt128 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public UInt128 ReadUInt128()
    {
        EnsureBuffer(16);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt128.");
        }
        UInt128 val = BinaryPrimitives.ReadUInt128LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 16;
        return val;
    }

    /// <summary>Reads a UInt128 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<UInt128> ReadUInt128Async()
        => ReadUInt128Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<UInt128> ReadUInt128Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(16, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading UInt128.");
        }
        UInt128 val = BinaryPrimitives.ReadUInt128LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 16;
        return val;
    }

    /// <summary>Reads a BigInteger directly from the stream buffer without intermediate byte array allocations.</summary>
    public BigInteger ReadBigInteger()
    {
        EnsureBuffer(4);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading BigInteger length.");
        }
        int len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (len < 0 || len > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid BigInteger length: {len}");
        }
        if (len == 0) return BigInteger.Zero;

        if (len <= buffer.Length)
        {
            EnsureBuffer(len);
            if (bufferLen - bufferPos < len)
            {
                throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading BigInteger value.");
            }
            var val = new BigInteger(buffer.AsSpan(bufferPos, len), isUnsigned: false, isBigEndian: false);
            bufferPos += len;
            return val;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            int available = bufferLen - bufferPos;
            if (available > 0)
            {
                Buffer.BlockCopy(buffer, bufferPos, rented, 0, available);
            }
            bufferPos = 0;
            bufferLen = 0;

            int readTotal = available;
            while (readTotal < len)
            {
                int read = stream.Read(rented, readTotal, len - readTotal);
                if (read <= 0)
                {
                    throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading large BigInteger.");
                }
                readTotal += read;
                bytesReadTotal += read;
            }

            return new BigInteger(rented.AsSpan(0, len), isUnsigned: false, isBigEndian: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Reads a BigInteger asynchronously from the stream buffer without intermediate byte array allocations.</summary>
    public ValueTask<BigInteger> ReadBigIntegerAsync()
        => ReadBigIntegerAsync(activeCancellationToken);

    internal async ValueTask<BigInteger> ReadBigIntegerAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading BigInteger length.");
        }
        int len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (len < 0 || len > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid BigInteger length: {len}");
        }
        if (len == 0) return BigInteger.Zero;

        if (len <= buffer.Length)
        {
            await EnsureBufferAsync(len, cancellationToken).ConfigureAwait(false);
            if (bufferLen - bufferPos < len)
            {
                throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading BigInteger value.");
            }
            var val = new BigInteger(buffer.AsSpan(bufferPos, len), isUnsigned: false, isBigEndian: false);
            bufferPos += len;
            return val;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            int available = bufferLen - bufferPos;
            if (available > 0)
            {
                Buffer.BlockCopy(buffer, bufferPos, rented, 0, available);
            }
            bufferPos = 0;
            bufferLen = 0;

            int readTotal = available;
            while (readTotal < len)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await stream.ReadAsync(rented.AsMemory(readTotal, len - readTotal), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading large BigInteger.");
                }
                readTotal += read;
                bytesReadTotal += read;
            }

            return new BigInteger(rented.AsSpan(0, len), isUnsigned: false, isBigEndian: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Reads a Uri directly from the stream buffer.</summary>
    public Uri ReadUri() => CreateUri(ReadString());

    /// <summary>Reads a Uri asynchronously from the stream buffer.</summary>
    public ValueTask<Uri> ReadUriAsync() => ReadUriAsync(activeCancellationToken);

    internal async ValueTask<Uri> ReadUriAsync(CancellationToken cancellationToken)
        => CreateUri(await ReadStringAsync(cancellationToken).ConfigureAwait(false));

    private static DateTimeOffset CreateDateTimeOffset(long ticks, short offsetMinutes)
    {
        if (offsetMinutes is < -840 or > 840)
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid DateTimeOffset offset minutes: {offsetMinutes}");

        var offset = TimeSpan.FromMinutes(offsetMinutes);
        long utcTicks = ticks - offset.Ticks;
        if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks || (ulong)utcTicks > (ulong)DateTime.MaxValue.Ticks)
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid DateTimeOffset ticks: {ticks}");

        return new DateTimeOffset(ticks, offset);
    }

    private static DateOnly CreateDateOnly(int dayNumber)
    {
        if ((uint)dayNumber > (uint)DateOnly.MaxValue.DayNumber)
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid DateOnly day number: {dayNumber}");

        return DateOnly.FromDayNumber(dayNumber);
    }

    private static TimeOnly CreateTimeOnly(long ticks)
    {
        if ((ulong)ticks > (ulong)TimeOnly.MaxValue.Ticks)
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid TimeOnly ticks: {ticks}");

        return new TimeOnly(ticks);
    }

    private static Uri CreateUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var uri))
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid URI value: '{value}'.");

        return uri;
    }
}
