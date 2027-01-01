using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading;

/// <summary>
/// A non-generic reader providing high-performance, buffered parsing of schema headers and raw column values
/// directly from an input stream in the High-Throughput Tabular Binary (HTB) format.
/// </summary>
public partial class HtbStreamReader : IDisposable, IAsyncDisposable
{
    private readonly Stream stream;
    private readonly HtbReadOptions options;
    private readonly bool leaveOpen;
    private byte[] buffer;
    private int bufferPos;
    private int bufferLen;
    private long bytesReadTotal;

    /// <summary>
    /// The parsed schema of the HTB stream.
    /// </summary>
    protected HtbSchema? schema;
    private protected CancellationToken activeCancellationToken;
    private bool headerParsed;
    private bool isDisposed;

    /// <summary>
    /// Gets the number of bytes read from the underlying stream so far.
    /// </summary>
    public long BytesRead => bytesReadTotal - (bufferLen - bufferPos);

    /// <summary>
    /// Gets the number of records read so far.
    /// </summary>
    public long RecordsRead { get; private set; }

    /// <summary>
    /// Gets the schema of this stream, if parsed.
    /// </summary>
    public HtbSchema? Schema => schema;

    /// <summary>
    /// Initializes a new instance of <see cref="HtbStreamReader"/>.
    /// </summary>
    public HtbStreamReader(Stream stream, HtbReadOptions? options = null, bool leaveOpen = false)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        this.options = options ?? HtbReadOptions.Default;
        this.leaveOpen = leaveOpen;
        buffer = ArrayPool<byte>.Shared.Rent(64 * 1024); // Fewer records cross its end than with 16 KB
    }

    /// <summary>
    /// Reads and parses the HTB header block synchronously.
    /// </summary>
    public HtbSchema ParseHeader()
    {
        CheckDisposed();
        if (headerParsed)
        {
            return schema!;
        }

        EnsureBuffer(4 + 4); // Magic (4) + ColumnCount (4)
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.InvalidHeader, "Truncated stream while reading magic header.");
        }
        if (TryReuseHeader())
        {
            return schema;
        }
        long headerStart = BytesRead;

        // 1. Magic check: HTB\x01
        if (buffer[bufferPos] != 0x48 || buffer[bufferPos + 1] != 0x54 || buffer[bufferPos + 2] != 0x42 || buffer[bufferPos + 3] != 0x01)
        {
            throw new HtbException(HtbErrorCode.InvalidHeader, "Corrupt or invalid HTB magic bytes.");
        }
        bufferPos += 4;

        // 2. Read Column count
        int colCount = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;

        if (colCount <= 0 || colCount > 2048)
        {
            throw new HtbException(HtbErrorCode.InvalidHeader, $"Invalid schema column count: {colCount}");
        }

        var columns = new HtbColumn[colCount];
        for (int i = 0; i < colCount; i++)
        {
            EnsureBuffer(1 + 4); // DataType (1) + NameLength (4)
            if (bufferLen - bufferPos < 5)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, "Truncated stream while reading column schema details.");
            }
            HtbDataType dataType = (HtbDataType)buffer[bufferPos++];
            if (dataType < HtbDataType.Int32 || dataType > HtbDataType.Uri)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, $"Invalid or unsupported column data type byte value: {(byte)dataType}");
            }
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
            bufferPos += 4;

            if (nameLen <= 0 || nameLen > 2048)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, $"Invalid column name length: {nameLen}");
            }

            EnsureBuffer(nameLen);
            if (bufferLen - bufferPos < nameLen)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, "Truncated stream while reading column name.");
            }
            string name = DecodeUtf8(buffer, bufferPos, nameLen);
            bufferPos += nameLen;

            columns[i] = new HtbColumn(name, dataType, isNullable: true);
        }

        schema = new HtbSchema(columns);
        headerParsed = true;
        RememberHeader(headerStart);
        return schema;
    }

    /// <summary>
    /// Reads and parses the HTB header block asynchronously.
    /// </summary>
    public ValueTask<HtbSchema> ParseHeaderAsync()
        => ParseHeaderAsync(activeCancellationToken);

    internal async ValueTask<HtbSchema> ParseHeaderAsync(CancellationToken cancellationToken)
    {
        CheckDisposed();
        if (headerParsed)
        {
            return schema!;
        }

        await EnsureBufferAsync(4 + 4, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < 8)
        {
            throw new HtbException(HtbErrorCode.InvalidHeader, "Truncated stream while reading magic header.");
        }
        if (TryReuseHeader())
        {
            return schema;
        }
        long headerStart = BytesRead;

        if (buffer[bufferPos] != 0x48 || buffer[bufferPos + 1] != 0x54 || buffer[bufferPos + 2] != 0x42 || buffer[bufferPos + 3] != 0x01)
        {
            throw new HtbException(HtbErrorCode.InvalidHeader, "Corrupt or invalid HTB magic bytes.");
        }
        bufferPos += 4;

        int colCount = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
        bufferPos += 4;

        if (colCount <= 0 || colCount > 2048)
        {
            throw new HtbException(HtbErrorCode.InvalidHeader, $"Invalid schema column count: {colCount}");
        }

        var columns = new HtbColumn[colCount];
        for (int i = 0; i < colCount; i++)
        {
            await EnsureBufferAsync(1 + 4, cancellationToken).ConfigureAwait(false);
            if (bufferLen - bufferPos < 5)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, "Truncated stream while reading column schema details.");
            }
            HtbDataType dataType = (HtbDataType)buffer[bufferPos++];
            if (dataType < HtbDataType.Int32 || dataType > HtbDataType.Uri)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, $"Invalid or unsupported column data type byte value: {(byte)dataType}");
            }
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(bufferPos));
            bufferPos += 4;

            if (nameLen <= 0 || nameLen > 2048)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, $"Invalid column name length: {nameLen}");
            }

            await EnsureBufferAsync(nameLen, cancellationToken).ConfigureAwait(false);
            if (bufferLen - bufferPos < nameLen)
            {
                throw new HtbException(HtbErrorCode.InvalidHeader, "Truncated stream while reading column name.");
            }
            string name = DecodeUtf8(buffer, bufferPos, nameLen);
            bufferPos += nameLen;

            columns[i] = new HtbColumn(name, dataType, isNullable: true);
        }

        schema = new HtbSchema(columns);
        headerParsed = true;
        RememberHeader(headerStart);
        return schema;
    }

    /// <summary>
    /// Checks if the end of the input stream has been reached.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsEndOfStream()
    {
        return bufferPos >= bufferLen && !FillEmptyBuffer();
    }

    // Not a part of IsEndOfStream, which runs for every record and has to stay small enough to be inlined.
    private bool FillEmptyBuffer()
    {
        // Empty the buffer first: when the stream throws, its old bytes must not be read again.
        bufferPos = bufferLen = 0;
        int read = stream.Read(buffer, 0, buffer.Length);
        bufferLen = read;
        bytesReadTotal += read;
        return read > 0;
    }

    /// <summary>
    /// Checks if the end of the input stream has been reached asynchronously.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> IsEndOfStreamAsync()
        => IsEndOfStreamAsync(activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask<bool> IsEndOfStreamAsync(CancellationToken cancellationToken)
    {
        if (bufferPos < bufferLen) return false;
        cancellationToken.ThrowIfCancellationRequested();
        bufferPos = bufferLen = 0;
        int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
        bufferLen = read;
        if (bufferLen <= 0) return true;
        bytesReadTotal += bufferLen;
        return false;
    }

    /// <summary>
    /// Increments the record count and performs limit and progress validations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementRecordCount()
    {
        if (RecordsRead >= options.MaxRowCount)
        {
            throw new HtbException(
                HtbErrorCode.LimitExceeded,
                $"MaxRowCount limit of {options.MaxRowCount} was exceeded.");
        }

        RecordsRead++;

        // Report progress
        if (options.Progress != null && RecordsRead % options.ProgressIntervalRows == 0)
        {
            options.Progress.Report(new HtbProgress
            {
                BytesRead = BytesRead,
                RecordsRead = RecordsRead
            });
        }
    }

    /// <summary>
    /// Reads and copies the null bitmask.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReadMask(Span<byte> mask)
    {
        if (bufferLen - bufferPos < mask.Length)
            FillBuffer(mask.Length, "Unexpected end of stream while reading null mask.");
        if (mask.Length == 1)
            mask[0] = buffer[bufferPos]; // Up to 8 columns; cheaper than a block copy.
        else
            buffer.AsSpan(bufferPos, mask.Length).CopyTo(mask);
        bufferPos += mask.Length;
    }

    /// <summary>
    /// Reads and copies the null bitmask asynchronously.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask ReadMaskAsync(Memory<byte> mask)
        => ReadMaskAsync(mask, activeCancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal async ValueTask ReadMaskAsync(Memory<byte> mask, CancellationToken cancellationToken)
    {
        await EnsureBufferAsync(mask.Length, cancellationToken).ConfigureAwait(false);
        if (bufferLen - bufferPos < mask.Length)
        {
            throw new HtbException(HtbErrorCode.CorruptData, "Unexpected end of stream while reading null mask.");
        }
        buffer.AsMemory(bufferPos, mask.Length).CopyTo(mask);
        bufferPos += mask.Length;
    }

    /// <summary>Gets the next <paramref name="count"/> bytes and moves past them. The span is valid until the next read.</summary>
    /// <remarks>Slicing the buffer would repeat the bounds check: the buffered range never exceeds the array.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> Take(int count, string truncatedMessage)
    {
        if (bufferLen - bufferPos < count)
            FillBuffer(count, truncatedMessage);
        int start = bufferPos;
        bufferPos = start + count;
        return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), start), count);
    }

    /// <summary>
    /// Reads the next <paramref name="count"/> bytes when they are already in the buffer. For source-generated binders,
    /// which read neighboring fixed-size values together; application code does not need it.
    /// </summary>
    /// <param name="count">The number of bytes.</param>
    /// <param name="bytes">The bytes, valid until the next read.</param>
    /// <returns><see langword="false"/>, with nothing consumed, when fewer bytes are buffered.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadFixedBytes(int count, out ReadOnlySpan<byte> bytes)
    {
        int start = bufferPos;
        if ((uint)count > (uint)(bufferLen - start))
        {
            bytes = default;
            return false;
        }

        bufferPos = start + count;
        bytes = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), start), count);
        return true;
    }

    // Kept out of line so the typed read methods stay small enough to inline into generated binders.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FillBuffer(int count, string truncatedMessage)
    {
        EnsureBuffer(count);
        if (bufferLen - bufferPos < count)
            throw new HtbException(HtbErrorCode.CorruptData, truncatedMessage);
    }

    private void EnsureBuffer(int count)
    {
        if (bufferLen - bufferPos >= count) return;

        int remaining = bufferLen - bufferPos;
        if (remaining > 0)
        {
            Array.Copy(buffer, bufferPos, buffer, 0, remaining);
        }
        bufferPos = 0;
        bufferLen = remaining;

        while (bufferLen < count && bufferLen < buffer.Length)
        {
            int read = stream.Read(buffer, bufferLen, buffer.Length - bufferLen);
            if (read <= 0)
            {
                break;
            }
            bufferLen += read;
            bytesReadTotal += read;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private async ValueTask EnsureBufferAsync(int count, CancellationToken cancellationToken)
    {
        if (bufferLen - bufferPos >= count) return;

        int remaining = bufferLen - bufferPos;
        if (remaining > 0)
        {
            Array.Copy(buffer, bufferPos, buffer, 0, remaining);
        }
        bufferPos = 0;
        bufferLen = remaining;

        while (bufferLen < count && bufferLen < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(buffer.AsMemory(bufferLen, buffer.Length - bufferLen), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            bufferLen += read;
            bytesReadTotal += read;
        }
    }

    private void CheckDisposed()
    {
        if (isDisposed)
            throw new ObjectDisposedException("HtbStreamReader");
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;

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

        ArrayPool<byte>.Shared.Return(buffer);
        if (!leaveOpen)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
