using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    /// <summary>Reads an Int32 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32()
    {
        EnsureBuffer(4);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int32.");
        }
        int val = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return val;
    }

    /// <summary>Reads an Int32 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<int> ReadInt32Async()
        => ReadInt32Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<int> ReadInt32Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int32.");
        }
        int val = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return val;
    }

    /// <summary>Reads an Int64 directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadInt64()
    {
        EnsureBuffer(8);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int64.");
        }
        long val = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return val;
    }

    /// <summary>Reads an Int64 asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<long> ReadInt64Async()
        => ReadInt64Async(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<long> ReadInt64Async(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(8, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Int64.");
        }
        long val = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return val;
    }

    /// <summary>Reads a Single directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ReadFloat()
    {
        EnsureBuffer(4);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Float.");
        }
        float val = BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return val;
    }

    /// <summary>Reads a Single asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<float> ReadFloatAsync()
        => ReadFloatAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<float> ReadFloatAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Float.");
        }
        float val = BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        return val;
    }

    /// <summary>Reads a Double directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ReadDouble()
    {
        EnsureBuffer(8);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Double.");
        }
        double val = BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return val;
    }

    /// <summary>Reads a Double asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<double> ReadDoubleAsync()
        => ReadDoubleAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<double> ReadDoubleAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(8, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Double.");
        }
        double val = BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return val;
    }

    /// <summary>Reads a Decimal directly from the stream buffer without heap allocations.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public decimal ReadDecimal()
    {
        EnsureBuffer(16);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Decimal.");
        }
        Span<int> decimalBits = [
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos)),
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos + 4)),
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos + 8)),
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos + 12))
        ];
        bufferPos += 16;
        return new decimal(decimalBits);
    }

    /// <summary>Reads a Decimal asynchronously from the stream buffer without heap allocations.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<decimal> ReadDecimalAsync()
        => ReadDecimalAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<decimal> ReadDecimalAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(16, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Decimal.");
        }
        Span<int> decimalBits = [
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos)),
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos + 4)),
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos + 8)),
            BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos + 12))
        ];
        bufferPos += 16;
        return new decimal(decimalBits);
    }

    /// <summary>Reads a Boolean directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBoolean()
    {
        EnsureBuffer(1);
        if (bufferLen - bufferPos < 1)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Boolean.");
        }
        return buffer[bufferPos++] != 0;
    }

    /// <summary>Reads a Boolean asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> ReadBooleanAsync()
        => ReadBooleanAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<bool> ReadBooleanAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(1, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 1)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Boolean.");
        }
        return buffer[bufferPos++] != 0;
    }

    /// <summary>Reads a DateTime directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DateTime ReadDateTime()
    {
        EnsureBuffer(8);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading DateTime.");
        }
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return new DateTime(ticks);
    }

    /// <summary>Reads a DateTime asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<DateTime> ReadDateTimeAsync()
        => ReadDateTimeAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<DateTime> ReadDateTimeAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(8, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading DateTime.");
        }
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 8;
        return new DateTime(ticks);
    }

    /// <summary>Reads a Guid directly from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Guid ReadGuid()
    {
        EnsureBuffer(16);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Guid.");
        }
        var val = new Guid(buffer.AsSpan(bufferPos, 16));
        bufferPos += 16;
        return val;
    }

    /// <summary>Reads a Guid asynchronously from the stream buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<Guid> ReadGuidAsync()
        => ReadGuidAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<Guid> ReadGuidAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(16, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 16)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading Guid.");
        }
        var val = new Guid(buffer.AsSpan(bufferPos, 16));
        bufferPos += 16;
        return val;
    }
}
