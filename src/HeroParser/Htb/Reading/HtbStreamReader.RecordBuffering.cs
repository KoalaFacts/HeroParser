using System.Buffers;
using System.Buffers.Binary;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    // Single values have a limit, but a record can have many of them, also in columns that the type doesn't use.
    private const int MAX_GROWN_BUFFER_BYTES = 256 * 1024 * 1024;

    /// <summary>
    /// Returns <see langword="true"/> when the next record can be read from the buffer without touching the stream.
    /// </summary>
    private protected bool IsNextRecordBuffered(HtbDataType[] columnTypes)
        => bufferPos < bufferLen && MeasureNextRecord(columnTypes) <= bufferLen - bufferPos;

    /// <summary>
    /// Reads until the next record is in the buffer. Never waits for bytes beyond that record.
    /// Returns <see langword="false"/> when the stream ends inside the record, or when the record is larger than the
    /// buffer and the buffer may not grow.
    /// </summary>
    private protected async ValueTask<bool> BufferNextRecordAsync(HtbDataType[] columnTypes, bool mayGrow, CancellationToken cancellationToken)
    {
        while (true)
        {
            int needed = MeasureNextRecord(columnTypes);
            if (needed <= bufferLen - bufferPos)
                return true;
            if (needed > buffer.Length)
            {
                if (!mayGrow)
                    return false;
                GrowBuffer(needed);
            }

            await EnsureBufferAsync(needed, cancellationToken).ConfigureAwait(false);
            if (bufferLen - bufferPos < needed)
                return false;
        }
    }

    /// <inheritdoc cref="BufferNextRecordAsync"/>
    private protected bool BufferNextRecord(HtbDataType[] columnTypes, bool mayGrow)
    {
        while (true)
        {
            int needed = MeasureNextRecord(columnTypes);
            if (needed <= bufferLen - bufferPos)
                return true;
            if (needed > buffer.Length)
            {
                if (!mayGrow)
                    return false;
                GrowBuffer(needed);
            }

            EnsureBuffer(needed);
            if (bufferLen - bufferPos < needed)
                return false;
        }
    }

    private void GrowBuffer(int size)
    {
        if (size > MAX_GROWN_BUFFER_BYTES)
        {
            throw new HtbException(
                HtbErrorCode.LimitExceeded,
                $"A struct record that is read asynchronously or can be skipped after an error may take at most {MAX_GROWN_BUFFER_BYTES} bytes.");
        }

        byte[] larger = ArrayPool<byte>.Shared.Rent(size);
        BufferedBytes.CopyTo(larger);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = larger;
        bufferLen -= bufferPos;
        bufferPos = 0;
    }

    /// <summary>
    /// Gets how many bytes from the current position the next record is known to need. A result within the
    /// buffered bytes is the full record, or ends at an invalid length, which the typed read then rejects.
    /// </summary>
    private int MeasureNextRecord(HtbDataType[] columnTypes)
    {
        var data = buffer.AsSpan(bufferPos, bufferLen - bufferPos);
        int position = (columnTypes.Length + 7) / 8;
        if (position > data.Length)
            return position;

        for (int i = 0; i < columnTypes.Length; i++)
        {
            if ((data[i / 8] & (1 << (i % 8))) != 0)
                continue;

            int size = GetFixedSize(columnTypes[i]);
            if (size > 0)
            {
                position += size;
                continue;
            }

            if (position + 4 > data.Length)
                return position + 4;

            int length = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
            position += 4;
            bool isFloatArray = columnTypes[i] == HtbDataType.FloatArray;
            if (length < 0 || length > (isFloatArray ? HtbSchema.MAX_FLOAT_ARRAY_LENGTH : HtbSchema.MAX_PAYLOAD_BYTES))
                return position;

            position += isFloatArray ? length * sizeof(float) : length;
            if (position > data.Length)
                return position;
        }

        return position;
    }

    /// <summary>Gets the size of a record without nulls, or 0 when a column has no fixed size.</summary>
    private protected static int GetFixedRecordSize(HtbDataType[] columnTypes)
    {
        int total = (columnTypes.Length + 7) / 8;
        foreach (var type in columnTypes)
        {
            int size = GetFixedSize(type);
            if (size == 0)
                return 0;
            total += size;
        }

        return total;
    }

    private protected ReadOnlySpan<byte> BufferedBytes => buffer.AsSpan(bufferPos, bufferLen - bufferPos);

    /// <summary>Goes back to a position whose bytes are still in the buffer.</summary>
    private protected void RewindInBuffer(long position) => bufferPos -= (int)(BytesRead - position);

    /// <summary>Moves past buffered records that were read together and counts them.</summary>
    private protected void SkipBufferedRecords(int count, int recordSize)
    {
        bufferPos += count * recordSize;
        RecordsRead += count;
    }

    /// <summary>Gets the encoded size of a fixed-size type, or 0 for a length-prefixed one.</summary>
    internal static int GetFixedSize(HtbDataType type) => type switch
    {
        HtbDataType.Boolean or HtbDataType.Byte or HtbDataType.SByte => 1,
        HtbDataType.Int16 or HtbDataType.UInt16 or HtbDataType.Char or HtbDataType.Half => 2,
        HtbDataType.Int32 or HtbDataType.Float or HtbDataType.DateOnly or HtbDataType.UInt32 => 4,
        HtbDataType.Int64 or HtbDataType.Double or HtbDataType.DateTime or HtbDataType.TimeOnly
            or HtbDataType.TimeSpan or HtbDataType.UInt64 => 8,
        HtbDataType.DateTimeOffset => 10,
        HtbDataType.Decimal or HtbDataType.Guid or HtbDataType.Int128 or HtbDataType.UInt128 => 16,
        _ => 0
    };
}
