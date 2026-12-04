using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    /// <summary>Skips column bytes sequentially without materialization.</summary>
    public void SkipColumnValue(HtbDataType type)
    {
        switch (type)
        {
            case HtbDataType.Boolean:
            case HtbDataType.Byte:
            case HtbDataType.SByte:
                SkipFixedBytes(1);
                break;

            case HtbDataType.Int16:
            case HtbDataType.UInt16:
            case HtbDataType.Char:
            case HtbDataType.Half:
                SkipFixedBytes(2);
                break;

            case HtbDataType.Int32:
            case HtbDataType.Float:
            case HtbDataType.DateOnly:
            case HtbDataType.UInt32:
                SkipFixedBytes(4);
                break;

            case HtbDataType.Int64:
            case HtbDataType.Double:
            case HtbDataType.DateTime:
            case HtbDataType.TimeOnly:
            case HtbDataType.TimeSpan:
            case HtbDataType.UInt64:
                SkipFixedBytes(8);
                break;

            case HtbDataType.DateTimeOffset:
                SkipFixedBytes(10);
                break;

            case HtbDataType.Decimal:
            case HtbDataType.Guid:
            case HtbDataType.Int128:
            case HtbDataType.UInt128:
                SkipFixedBytes(16);
                break;

            case HtbDataType.String:
                SkipLengthPrefixedBytes("string");
                break;

            case HtbDataType.ByteArray:
            case HtbDataType.BigInteger:
            case HtbDataType.Uri:
                SkipLengthPrefixedBytes("value");
                break;

            case HtbDataType.FloatArray:
                EnsureBuffer(4);
                if (bufferLen - bufferPos < 4)
                    throw new HtbException(HtbErrorCode.CorruptData, "Truncated stream while skipping float array length.");
                int arrLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
                bufferPos += 4;
                if (arrLen < 0 || arrLen > HtbSchema.MAX_FLOAT_ARRAY_LENGTH)
                {
                    throw new HtbException(HtbErrorCode.CorruptData, $"Invalid float array length: {arrLen}");
                }
                if (arrLen > 0)
                {
                    int byteLen = arrLen * 4;
                    int remaining = bufferLen - bufferPos;
                    if (byteLen <= remaining)
                    {
                        bufferPos += byteLen;
                    }
                    else
                    {
                        int toSkip = byteLen - remaining;
                        bufferPos = 0;
                        bufferLen = 0;
                        SkipFromStream(toSkip);
                    }
                }
                break;

            case HtbDataType.Unknown:
            default:
                throw new HtbException(HtbErrorCode.CorruptData, $"Invalid or unsupported column data type during skipping: {type}");
        }
    }

    /// <summary>Skips column bytes asynchronously without materialization.</summary>
    public ValueTask SkipColumnValueAsync(HtbDataType type)
        => SkipColumnValueAsync(type, activeCancellationToken);

    internal async ValueTask SkipColumnValueAsync(HtbDataType type, CancellationToken cancellationToken)
    {
        switch (type)
        {
            case HtbDataType.Boolean:
            case HtbDataType.Byte:
            case HtbDataType.SByte:
                await SkipFixedBytesAsync(1, cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.Int16:
            case HtbDataType.UInt16:
            case HtbDataType.Char:
            case HtbDataType.Half:
                await SkipFixedBytesAsync(2, cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.Int32:
            case HtbDataType.Float:
            case HtbDataType.DateOnly:
            case HtbDataType.UInt32:
                await SkipFixedBytesAsync(4, cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.Int64:
            case HtbDataType.Double:
            case HtbDataType.DateTime:
            case HtbDataType.TimeOnly:
            case HtbDataType.TimeSpan:
            case HtbDataType.UInt64:
                await SkipFixedBytesAsync(8, cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.DateTimeOffset:
                await SkipFixedBytesAsync(10, cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.Decimal:
            case HtbDataType.Guid:
            case HtbDataType.Int128:
            case HtbDataType.UInt128:
                await SkipFixedBytesAsync(16, cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.String:
                await SkipLengthPrefixedBytesAsync("string", cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.ByteArray:
            case HtbDataType.BigInteger:
            case HtbDataType.Uri:
                await SkipLengthPrefixedBytesAsync("value", cancellationToken).ConfigureAwait(false);
                break;

            case HtbDataType.FloatArray:
                await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
                if (bufferLen - bufferPos < 4)
                    throw new HtbException(HtbErrorCode.CorruptData, "Truncated stream while skipping float array length.");
                int arrLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
                bufferPos += 4;
                if (arrLen < 0 || arrLen > HtbSchema.MAX_FLOAT_ARRAY_LENGTH)
                {
                    throw new HtbException(HtbErrorCode.CorruptData, $"Invalid float array length: {arrLen}");
                }
                if (arrLen > 0)
                {
                    int byteLen = arrLen * 4;
                    int remaining = bufferLen - bufferPos;
                    if (byteLen <= remaining)
                    {
                        bufferPos += byteLen;
                    }
                    else
                    {
                        int toSkip = byteLen - remaining;
                        bufferPos = 0;
                        bufferLen = 0;
                        await SkipFromStreamAsync(toSkip, cancellationToken).ConfigureAwait(false);
                    }
                }
                break;

            case HtbDataType.Unknown:
            default:
                throw new HtbException(HtbErrorCode.CorruptData, $"Invalid or unsupported column data type during skipping: {type}");
        }
    }

    private void SkipFixedBytes(int count)
    {
        EnsureBuffer(count);
        if (bufferLen - bufferPos < count)
            throw new HtbException(HtbErrorCode.CorruptData, "Truncated stream while skipping value.");
        bufferPos += count;
    }

    private async ValueTask SkipFixedBytesAsync(int count, CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(count, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < count)
            throw new HtbException(HtbErrorCode.CorruptData, "Truncated stream while skipping value.");
        bufferPos += count;
    }

    private void SkipLengthPrefixedBytes(string label)
    {
        EnsureBuffer(4);
        if (bufferLen - bufferPos < 4)
            throw new HtbException(HtbErrorCode.CorruptData, $"Truncated stream while skipping {label} length.");
        int len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (len < 0 || len > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid {label} length: {len}");
        }
        if (len > 0)
        {
            int remaining = bufferLen - bufferPos;
            if (len <= remaining)
            {
                bufferPos += len;
            }
            else
            {
                int toSkip = len - remaining;
                bufferPos = 0;
                bufferLen = 0;
                SkipFromStream(toSkip);
            }
        }
    }

    private async ValueTask SkipLengthPrefixedBytesAsync(string label, CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
            throw new HtbException(HtbErrorCode.CorruptData, $"Truncated stream while skipping {label} length.");
        int len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (len < 0 || len > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid {label} length: {len}");
        }
        if (len > 0)
        {
            int remaining = bufferLen - bufferPos;
            if (len <= remaining)
            {
                bufferPos += len;
            }
            else
            {
                int toSkip = len - remaining;
                bufferPos = 0;
                bufferLen = 0;
                await SkipFromStreamAsync(toSkip, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void SkipFromStream(int count)
    {
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (count < 0 || count > remaining)
                throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while skipping data.");

            stream.Seek(count, SeekOrigin.Current);
            bytesReadTotal += count;
        }
        else
        {
            byte[] temp = ArrayPool<byte>.Shared.Rent(Math.Min(count, 8192));
            try
            {
                int remaining = count;
                while (remaining > 0)
                {
                    int toRead = Math.Min(remaining, temp.Length);
                    int read = stream.Read(temp, 0, toRead);
                    if (read <= 0)
                    {
                        throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while skipping data.");
                    }
                    remaining -= read;
                    bytesReadTotal += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
    }

    private async ValueTask SkipFromStreamAsync(int count, CancellationToken cancellationToken)
    {
        if (stream.CanSeek)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long remaining = stream.Length - stream.Position;
            if (count < 0 || count > remaining)
                throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while skipping data.");

            stream.Seek(count, SeekOrigin.Current);
            bytesReadTotal += count;
        }
        else
        {
            byte[] temp = ArrayPool<byte>.Shared.Rent(Math.Min(count, 8192));
            try
            {
                int remaining = count;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = Math.Min(remaining, temp.Length);
                    int read = await stream.ReadAsync(temp.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while skipping data.");
                    }
                    remaining -= read;
                    bytesReadTotal += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
    }
}
