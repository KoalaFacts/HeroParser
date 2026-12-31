using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    /// <summary>Reads a String directly from the stream buffer.</summary>
    public string ReadString()
    {
        int start = bufferPos + 4;
        if (start <= bufferLen)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
            if ((uint)length <= (uint)(bufferLen - start))
            {
                bufferPos = start + length;
                return DecodeUtf8(buffer, start, length);
            }
        }

        return ReadStringUnbuffered();
    }

    /// <summary>
    /// Reads a String value as UTF-8 when all of it is buffered. The span is valid until the next read.
    /// Returns <see langword="false"/> without moving when <see cref="ReadString"/> has to handle the value.
    /// </summary>
    internal bool TryReadBufferedText(out ReadOnlySpan<byte> utf8)
    {
        int start = bufferPos + 4;
        if (start <= bufferLen)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
            if ((uint)length <= (uint)(bufferLen - start))
            {
                bufferPos = start + length;
                utf8 = buffer.AsSpan(start, length);
                return true;
            }
        }

        utf8 = default;
        return false;
    }

    /// <summary>Like <see cref="TryReadBufferedText"/>, but reads from the stream first when the value fits the buffer.</summary>
    internal bool TryReadText(out ReadOnlySpan<byte> utf8)
    {
        if (TryReadBufferedText(out utf8))
            return true;

        EnsureBuffer(4);
        if (bufferLen - bufferPos < 4)
            return false;

        int length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        if ((uint)length > (uint)(buffer.Length - 4))
            return false;

        EnsureBuffer(4 + length);
        return TryReadBufferedText(out utf8);
    }

    private string ReadStringUnbuffered()
    {
        if (bufferLen - bufferPos < 4)
            FillBuffer(4, "Unexpected end of stream while reading string length.");
        int strLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (strLen < 0 || strLen > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid string length: {strLen}");
        }
        if (strLen == 0) return string.Empty;

        if (strLen <= buffer.Length)
        {
            if (bufferLen - bufferPos < strLen)
                FillBuffer(strLen, "Unexpected end of stream while reading string value.");
            string str = DecodeUtf8(buffer, bufferPos, strLen);
            bufferPos += strLen;
            return str;
        }
        else
        {
            int available = bufferLen - bufferPos;
            byte[] temp = ArrayPool<byte>.Shared.Rent(strLen);
            try
            {
                if (available > 0)
                {
                    Array.Copy(buffer, bufferPos, temp, 0, available);
                }
                bufferPos = 0;
                bufferLen = 0;

                int readTotal = available;
                while (readTotal < strLen)
                {
                    int read = stream.Read(temp, readTotal, strLen - readTotal);
                    if (read <= 0)
                    {
                        throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading large binary string.");
                    }
                    readTotal += read;
                    bytesReadTotal += read;
                }

                return Encoding.UTF8.GetString(temp, 0, strLen);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
    }

    /// <summary>Reads a String asynchronously from the stream buffer.</summary>
    public ValueTask<string> ReadStringAsync()
        => ReadStringAsync(activeCancellationToken);

    internal async ValueTask<string> ReadStringAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading string length.");
        }
        int strLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (strLen < 0 || strLen > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid string length: {strLen}");
        }
        if (strLen == 0) return string.Empty;

        if (strLen <= buffer.Length)
        {
            await EnsureBufferAsync(strLen, cancellationToken).ConfigureAwait(false);
            if (bufferLen - bufferPos < strLen)
            {
                throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading string value.");
            }
            string str = DecodeUtf8(buffer, bufferPos, strLen);
            bufferPos += strLen;
            return str;
        }
        else
        {
            int available = bufferLen - bufferPos;
            byte[] temp = ArrayPool<byte>.Shared.Rent(strLen);
            try
            {
                if (available > 0)
                {
                    Array.Copy(buffer, bufferPos, temp, 0, available);
                }
                bufferPos = 0;
                bufferLen = 0;

                int readTotal = available;
                while (readTotal < strLen)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = await stream.ReadAsync(temp.AsMemory(readTotal, strLen - readTotal), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading large binary string.");
                    }
                    readTotal += read;
                    bytesReadTotal += read;
                }

                return Encoding.UTF8.GetString(temp, 0, strLen);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
    }

    /// <summary>Reads a FloatArray directly from the stream buffer.</summary>
    public float[] ReadFloatArray()
    {
        if (bufferLen - bufferPos < 4)
            FillBuffer(4, "Unexpected end of stream while reading float array length.");
        int arrLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (arrLen < 0 || arrLen > HtbSchema.MAX_FLOAT_ARRAY_LENGTH)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid float array length: {arrLen}");
        }
        if (arrLen == 0) return [];

        float[] arr = new float[arrLen];
        int byteLen = arrLen * 4;

        if (byteLen <= buffer.Length)
        {
            if (bufferLen - bufferPos < byteLen)
                FillBuffer(byteLen, "Unexpected end of stream while reading float array values.");
            buffer.AsSpan(bufferPos, byteLen).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(arr.AsSpan()));
            bufferPos += byteLen;
        }
        else
        {
            int available = bufferLen - bufferPos;
            Span<byte> destBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(arr.AsSpan());
            if (available > 0)
            {
                buffer.AsSpan(bufferPos, available).CopyTo(destBytes);
            }
            bufferPos = 0;
            bufferLen = 0;

            int readTotal = available;
            while (readTotal < byteLen)
            {
                int read = stream.Read(destBytes[readTotal..]);
                if (read <= 0)
                {
                    throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading large float array.");
                }
                readTotal += read;
                bytesReadTotal += read;
            }
        }

        if (!BitConverter.IsLittleEndian)
        {
            var intSpan = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(arr.AsSpan());
            for (int i = 0; i < intSpan.Length; i++)
            {
                intSpan[i] = BinaryPrimitives.ReverseEndianness(intSpan[i]);
            }
        }

        return arr;
    }

    /// <summary>Reads a FloatArray asynchronously from the stream buffer.</summary>
    public ValueTask<float[]> ReadFloatArrayAsync()
        => ReadFloatArrayAsync(activeCancellationToken);

    internal async ValueTask<float[]> ReadFloatArrayAsync(CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading float array length.");
        }
        int arrLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (arrLen < 0 || arrLen > HtbSchema.MAX_FLOAT_ARRAY_LENGTH)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid float array length: {arrLen}");
        }
        if (arrLen == 0) return [];

        float[] arr = new float[arrLen];
        int byteLen = arrLen * 4;

        if (byteLen <= buffer.Length)
        {
            await EnsureBufferAsync(byteLen, cancellationToken).ConfigureAwait(false);
            if (bufferLen - bufferPos < byteLen)
            {
                throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading float array values.");
            }
            buffer.AsSpan(bufferPos, byteLen).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(arr.AsSpan()));
            bufferPos += byteLen;
        }
        else
        {
            int available = bufferLen - bufferPos;
            byte[] temp = ArrayPool<byte>.Shared.Rent(byteLen);
            try
            {
                if (available > 0)
                {
                    Array.Copy(buffer, bufferPos, temp, 0, available);
                }
                bufferPos = 0;
                bufferLen = 0;

                int readTotal = available;
                while (readTotal < byteLen)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = await stream.ReadAsync(temp.AsMemory(readTotal, byteLen - readTotal), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading large float array.");
                    }
                    readTotal += read;
                    bytesReadTotal += read;
                }

                Buffer.BlockCopy(temp, 0, arr, 0, byteLen);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }

        if (!BitConverter.IsLittleEndian)
        {
            var intSpan = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(arr.AsSpan());
            for (int i = 0; i < intSpan.Length; i++)
            {
                intSpan[i] = BinaryPrimitives.ReverseEndianness(intSpan[i]);
            }
        }

        return arr;
    }

    /// <summary>Reads a byte array directly from the stream buffer.</summary>
    public byte[] ReadByteArray() => ReadLengthPrefixedBytes("byte array");

    /// <summary>Reads a byte array asynchronously from the stream buffer.</summary>
    public ValueTask<byte[]> ReadByteArrayAsync() => ReadByteArrayAsync(activeCancellationToken);

    internal ValueTask<byte[]> ReadByteArrayAsync(CancellationToken cancellationToken)
        => ReadLengthPrefixedBytesAsync("byte array", cancellationToken);

    private byte[] ReadLengthPrefixedBytes(string typeLabel)
    {
        if (bufferLen - bufferPos < 4)
            FillBuffer(4, $"Unexpected end of stream while reading {typeLabel} length.");
        int len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (len < 0 || len > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid {typeLabel} length: {len}");
        }
        if (len == 0) return [];

        byte[] result = new byte[len];
        if (len <= buffer.Length)
        {
            if (bufferLen - bufferPos < len)
                FillBuffer(len, $"Unexpected end of stream while reading {typeLabel} value.");
            Buffer.BlockCopy(buffer, bufferPos, result, 0, len);
            bufferPos += len;
        }
        else
        {
            int available = bufferLen - bufferPos;
            if (available > 0)
            {
                Buffer.BlockCopy(buffer, bufferPos, result, 0, available);
            }
            bufferPos = 0;
            bufferLen = 0;

            int readTotal = available;
            while (readTotal < len)
            {
                int read = stream.Read(result, readTotal, len - readTotal);
                if (read <= 0)
                {
                    throw new HtbException(HtbErrorCode.CorruptData, $"Unexpected end of stream while reading large {typeLabel}.");
                }
                readTotal += read;
                bytesReadTotal += read;
            }
        }

        return result;
    }

    private async ValueTask<byte[]> ReadLengthPrefixedBytesAsync(string typeLabel, CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 4)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Unexpected end of stream while reading {typeLabel} length.");
        }
        int len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;
        if (len < 0 || len > HtbSchema.MAX_PAYLOAD_BYTES)
        {
            throw new HtbException(HtbErrorCode.CorruptData, $"Invalid {typeLabel} length: {len}");
        }
        if (len == 0) return [];

        byte[] result = new byte[len];
        if (len <= buffer.Length)
        {
            await EnsureBufferAsync(len, cancellationToken).ConfigureAwait(false);
            if (bufferLen - bufferPos < len)
            {
                throw new HtbException(HtbErrorCode.CorruptData, $"Unexpected end of stream while reading {typeLabel} value.");
            }
            Buffer.BlockCopy(buffer, bufferPos, result, 0, len);
            bufferPos += len;
        }
        else
        {
            int available = bufferLen - bufferPos;
            if (available > 0)
            {
                Buffer.BlockCopy(buffer, bufferPos, result, 0, available);
            }
            bufferPos = 0;
            bufferLen = 0;

            int readTotal = available;
            while (readTotal < len)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await stream.ReadAsync(result.AsMemory(readTotal, len - readTotal), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    throw new HtbException(HtbErrorCode.CorruptData, $"Unexpected end of stream while reading large {typeLabel}.");
                }
                readTotal += read;
                bytesReadTotal += read;
            }
        }

        return result;
    }
}
