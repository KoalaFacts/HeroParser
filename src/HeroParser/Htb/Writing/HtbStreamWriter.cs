using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// A non-generic writer providing buffered binary serialization of schema headers and raw column values
/// directly into an output stream for the High-Throughput Tabular Binary (HTB) format.
/// </summary>
public partial class HtbStreamWriter : IDisposable, IAsyncDisposable
{
    private readonly Stream stream;
    private readonly HtbWriteOptions options;
    private long? maxOutputSizeLimit;
    private readonly bool leaveOpen;
    private readonly byte[] buffer;
    private int bufferPos;
    private long bytesWrittenTotal;
    private protected CancellationToken activeCancellationToken;

    private bool headerWritten;
    private bool isDisposed;

    /// <summary>
    /// Gets the number of bytes written to the underlying stream so far.
    /// </summary>
    public long BytesWritten => bytesWrittenTotal + bufferPos;

    /// <summary>
    /// Gets the number of records written so far.
    /// </summary>
    public long RecordsWritten { get; private set; }

    /// <summary>
    /// Gets the schema of this writer, if written.
    /// </summary>
    public HtbSchema? Schema { get; private set; }

    /// <summary>
    /// Initializes a new instance of <see cref="HtbStreamWriter"/>.
    /// </summary>
    public HtbStreamWriter(Stream stream, HtbWriteOptions? options = null, bool leaveOpen = false)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        this.options = options ?? HtbWriteOptions.Default;
        maxOutputSizeLimit = this.options.MaxOutputSize;
        this.leaveOpen = leaveOpen;
        buffer = ArrayPool<byte>.Shared.Rent(16 * 1024); // 16 KB internal write buffer
    }

    /// <summary>
    /// Writes the HTB header block synchronously.
    /// </summary>
    public void WriteHeader(HtbSchema schema)
    {
        CheckDisposed();
        ArgumentNullException.ThrowIfNull(schema);
        if (headerWritten)
        {
            throw new HtbException(HtbErrorCode.SerializationError, "Header was already written.");
        }
        ValidateSchemaColumnNames(schema);

        Schema = schema;
        EnsureBuffer(4 + 4); // Magic (4) + ColumnCount (4)

        // 1. Magic: HTB\x01
        buffer[bufferPos] = 0x48;
        buffer[bufferPos + 1] = 0x54;
        buffer[bufferPos + 2] = 0x42;
        buffer[bufferPos + 3] = 0x01;
        bufferPos += 4;

        // 2. Column count
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), schema.Columns.Count);
        bufferPos += 4;

        foreach (var col in schema.Columns)
        {
            EnsureBuffer(1);
            buffer[bufferPos++] = (byte)col.DataType;

            int nameByteCount = Encoding.UTF8.GetByteCount(col.Name);
            EnsureBuffer(4);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), nameByteCount);
            bufferPos += 4;

            if (nameByteCount <= buffer.Length)
            {
                EnsureBuffer(nameByteCount);
                Encoding.UTF8.GetBytes(col.Name, buffer.AsSpan(bufferPos, nameByteCount));
                bufferPos += nameByteCount;
            }
            else
            {
                EnsureCanWriteBytes(nameByteCount);
                Flush();
                byte[] temp = ArrayPool<byte>.Shared.Rent(nameByteCount);
                try
                {
                    Encoding.UTF8.GetBytes(col.Name, 0, col.Name.Length, temp, 0);
                    stream.Write(temp, 0, nameByteCount);
                    bytesWrittenTotal += nameByteCount;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(temp);
                }
            }
        }

        headerWritten = true;
    }

    private static void ValidateSchemaColumnNames(HtbSchema schema)
    {
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            int nameByteCount = Encoding.UTF8.GetByteCount(schema.Columns[i].Name);
            if (nameByteCount > HtbSchema.MAX_COLUMN_NAME_BYTES)
            {
                throw new HtbException(
                    HtbErrorCode.SerializationError,
                    $"Column name at index {i} exceeds the maximum UTF-8 length of {HtbSchema.MAX_COLUMN_NAME_BYTES} bytes (got {nameByteCount} bytes).");
            }
        }
    }

    /// <summary>
    /// Writes the HTB header block asynchronously.
    /// </summary>
    public Task WriteHeaderAsync(HtbSchema schema)
        => WriteHeaderAsync(schema, activeCancellationToken).AsTask();

    internal async ValueTask WriteHeaderAsync(HtbSchema schema, CancellationToken cancellationToken)
    {
        CheckDisposed();
        ArgumentNullException.ThrowIfNull(schema);
        if (headerWritten)
        {
            throw new HtbException(HtbErrorCode.SerializationError, "Header was already written.");
        }
        ValidateSchemaColumnNames(schema);

        Schema = schema;
        await EnsureBufferAsync(4 + 4, cancellationToken).ConfigureAwait(false);

        // 1. Magic: HTB\x01
        buffer[bufferPos] = 0x48;
        buffer[bufferPos + 1] = 0x54;
        buffer[bufferPos + 2] = 0x42;
        buffer[bufferPos + 3] = 0x01;
        bufferPos += 4;

        // 2. Column count
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), schema.Columns.Count);
        bufferPos += 4;

        foreach (var col in schema.Columns)
        {
            await EnsureBufferAsync(1, cancellationToken).ConfigureAwait(false);
            buffer[bufferPos++] = (byte)col.DataType;

            int nameByteCount = Encoding.UTF8.GetByteCount(col.Name);
            await EnsureBufferAsync(4, cancellationToken).ConfigureAwait(false);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(bufferPos), nameByteCount);
            bufferPos += 4;

            if (nameByteCount <= buffer.Length)
            {
                await EnsureBufferAsync(nameByteCount, cancellationToken).ConfigureAwait(false);
                Encoding.UTF8.GetBytes(col.Name, buffer.AsSpan(bufferPos, nameByteCount));
                bufferPos += nameByteCount;
            }
            else
            {
                EnsureCanWriteBytes(nameByteCount);
                await FlushInternalAsync(cancellationToken).ConfigureAwait(false);
                byte[] temp = ArrayPool<byte>.Shared.Rent(nameByteCount);
                try
                {
                    Encoding.UTF8.GetBytes(col.Name, 0, col.Name.Length, temp, 0);
                    await stream.WriteAsync(temp.AsMemory(0, nameByteCount), cancellationToken).ConfigureAwait(false);
                    bytesWrittenTotal += nameByteCount;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(temp);
                }
            }
        }

        headerWritten = true;
    }

    /// <summary>
    /// Increments the record count and performs limit and progress validations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementRecordCount()
    {
        if (options.MaxRowCount.HasValue && RecordsWritten >= options.MaxRowCount.Value)
        {
            throw new HtbException(
                HtbErrorCode.LimitExceeded,
                $"MaxRowCount limit of {options.MaxRowCount.Value} was exceeded.");
        }

        RecordsWritten++;

        // Report progress
        if (options.Progress != null && RecordsWritten % options.ProgressIntervalRows == 0)
        {
            options.Progress.Report(new HtbWriteProgress
            {
                BytesWritten = bytesWrittenTotal + bufferPos,
                RecordsWritten = RecordsWritten
            });
        }
    }

    /// <summary>
    /// Writes the null bitmask directly.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteMask(ReadOnlySpan<byte> mask)
    {
        EnsureBuffer(mask.Length);
        mask.CopyTo(buffer.AsSpan(bufferPos));
        bufferPos += mask.Length;
    }

    /// <summary>
    /// Writes the null bitmask asynchronously.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask WriteMaskAsync(ReadOnlyMemory<byte> mask)
        => WriteMaskAsync(mask, activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask WriteMaskAsync(ReadOnlyMemory<byte> mask, CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(mask.Length, cancellationToken).ConfigureAwait(false);
        mask.CopyTo(buffer.AsMemory(bufferPos, mask.Length));
        bufferPos += mask.Length;
    }

}
