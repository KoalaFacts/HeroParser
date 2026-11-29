using System.Buffers;
using System.Text;
using HeroParser.FixedWidths;
using System.Globalization;

namespace HeroParser.FixedWidths.Streaming;

/// <summary>
/// Async fixed-width reader that streams from a file or stream without loading the entire payload into memory.
/// </summary>
public sealed class FixedWidthAsyncStreamReader : IAsyncDisposable
{
    // Absolute maximum buffer size (128 MB) to prevent unbounded memory growth
    private const int ABSOLUTE_MAX_BUFFER_SIZE = 128 * 1024 * 1024;

    private readonly ArrayPool<char> charPool;
    private readonly ArrayPool<byte> bytePool;
    private readonly CountingReadStream countingStream;
    private readonly FixedWidthReadOptions options;
    private readonly bool trackLineNumbers;
    private Encoding activeEncoding;
    private Decoder decoder;
    private char[] buffer;
    private byte[] byteBuffer;
    private int byteOffset;
    private int byteLength;
    private bool bomChecked;
    private bool streamEof;
    private int offset;
    private int length;
    private int recordCount;
    // Keep track of fully skipped preamble records across canceled reads.
    private long initialRowsSkipped;
    private int sourceLineNumber;
    private bool previousRecordEndedWithCr;
    private bool endOfStream;
    private bool disposed;
    private bool hasCurrent;
    private int currentRowStart;
    private int currentRowLength;
    private int currentLineNumber;
    private int currentSourceLineNumber;

    /// <summary>The current row; valid until the next <see cref="MoveNextAsync"/> call.</summary>
    public FixedWidthCharSpanRow Current
    {
        get
        {
            ThrowIfDisposed();
            if (!hasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            return new FixedWidthCharSpanRow(
                buffer.AsSpan(currentRowStart, currentRowLength),
                currentLineNumber,
                currentSourceLineNumber,
                options);
        }
    }

    /// <summary>Gets the number of raw bytes consumed from the underlying stream.</summary>
    public long BytesRead => countingStream.BytesRead;

    internal FixedWidthAsyncStreamReader(Stream stream, FixedWidthReadOptions options, Encoding encoding, bool leaveOpen, int initialBufferSize)
    {
        this.options = options;
        trackLineNumbers = options.TrackSourceLineNumbers;
        // Resolve the decoder before renting pooled arrays so constructor failures
        // never leak pooled buffers while closing any owned file stream.
        activeEncoding = encoding;
        decoder = encoding.GetDecoder();
        // Use shared pools for better memory efficiency - arrays are always cleared on return.
        charPool = ArrayPool<char>.Shared;
        bytePool = ArrayPool<byte>.Shared;
        countingStream = new CountingReadStream(stream, options, leaveOpen);
        buffer = RentBuffer(Math.Max(initialBufferSize, 4096) + 256);
        try
        {
            byteBuffer = bytePool.Rent(initialBufferSize > 0 ? Math.Max(initialBufferSize, 1024) : 4096);
        }
        catch
        {
            ReturnBuffer(buffer);
            buffer = null!;
            throw;
        }
        byteOffset = 0;
        byteLength = 0;
        bomChecked = false;
        streamEof = false;
        offset = 0;
        length = 0;
        recordCount = 0;
        initialRowsSkipped = 0;
        sourceLineNumber = 1;
        previousRecordEndedWithCr = false;
        endOfStream = false;
        disposed = false;
        hasCurrent = false;
        currentRowStart = 0;
        currentRowLength = 0;
        currentLineNumber = 0;
        currentSourceLineNumber = 1;
    }

    /// <summary>
    /// Advances to the next record, reading from the underlying stream asynchronously as needed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when another record was parsed; otherwise, <see langword="false"/>.</returns>
    public async ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        hasCurrent = false;
        cancellationToken.ThrowIfCancellationRequested();

        // Use a widened sum and resume any partial skip after cancellation.
        if (recordCount == 0)
        {
            long totalSkip = (long)options.SkipRows + (options.HasHeaderRow ? 1 : 0);
            if (initialRowsSkipped < totalSkip)
            {
                await SkipInitialRowsAsync(totalSkip, cancellationToken).ConfigureAwait(false);
            }
        }

        if (options.RecordLength is { } fixedLength)
        {
            return await MoveNextFixedLengthAsync(fixedLength, cancellationToken).ConfigureAwait(false);
        }

        return await MoveNextLineBasedAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<string?> ReadHeaderRowTextAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        hasCurrent = false;
        cancellationToken.ThrowIfCancellationRequested();

        if (options.SkipRows > 0 && initialRowsSkipped < options.SkipRows)
        {
            await SkipInitialRowsAsync(options.SkipRows, cancellationToken).ConfigureAwait(false);
        }

        if (options.RecordLength is { } fixedLength)
        {
            while (length - offset < fixedLength && !endOfStream)
            {
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
            }

            if (length - offset < fixedLength)
            {
                offset = length;
                initialRowsSkipped = (long)options.SkipRows + 1;
                return null;
            }

            ReadOnlySpan<char> headerSpan = buffer.AsSpan(offset, fixedLength);
            string header = new(headerSpan);
            if (trackLineNumbers)
            {
                sourceLineNumber += new FixedWidthLineScanner().CountNewlines(headerSpan, ref previousRecordEndedWithCr);
            }

            offset += fixedLength;
            initialRowsSkipped = (long)options.SkipRows + 1;
            return header;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var span = buffer.AsSpan(offset, length - offset);
            if (!endOfStream && !new FixedWidthLineScanner().ContainsLineBreak(span))
            {
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (span.IsEmpty && endOfStream)
            {
                initialRowsSkipped = (long)options.SkipRows + 1;
                return null;
            }

            var lineEnd = new FixedWidthLineScanner().FindLineEnd(span);
            if (!endOfStream && lineEnd >= 0 && lineEnd == span.Length - 1 && span[lineEnd] == '\r')
            {
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            ReadOnlySpan<char> lineSpan;
            int consumed;
            if (lineEnd == -1)
            {
                if (!endOfStream)
                {
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                lineSpan = span;
                consumed = span.Length;
            }
            else
            {
                lineSpan = span[..lineEnd];
                consumed = lineEnd + 1;
                if (lineEnd < span.Length - 1 && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n')
                {
                    consumed++;
                }
            }

            offset += consumed;
            if (trackLineNumbers)
                sourceLineNumber++;

            if (lineSpan.IsEmpty && options.SkipEmptyLines)
                continue;

            initialRowsSkipped = (long)options.SkipRows + 1;
            return lineSpan.ToString();
        }
    }

    private async ValueTask SkipInitialRowsAsync(long rowsToSkip, CancellationToken cancellationToken)
    {
        if (options.RecordLength is { } fixedLength)
        {
            await SkipInitialFixedLengthRowsAsync(rowsToSkip, fixedLength, cancellationToken).ConfigureAwait(false);
            return;
        }

        while (initialRowsSkipped < rowsToSkip)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var span = buffer.AsSpan(offset, length - offset);
            if (!endOfStream && !new FixedWidthLineScanner().ContainsLineBreak(span))
            {
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var lineEnd = new FixedWidthLineScanner().FindLineEnd(span);
            // A split CRLF is one terminator, not a CR record followed by an empty LF record.
            if (!endOfStream && lineEnd >= 0 && lineEnd == span.Length - 1 && span[lineEnd] == '\r')
            {
                // A large StreamReader.ReadAsync request can await unrelated input
                // even after receiving the LF that completes this record.
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (lineEnd == -1)
            {
                if (endOfStream)
                {
                    offset = length;
                    return;
                }
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            int consumed = lineEnd + 1;
            if (lineEnd < span.Length - 1 && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n')
            {
                consumed++;
            }

            offset += consumed;

            if (trackLineNumbers)
                sourceLineNumber++;

            initialRowsSkipped++;
        }
    }

    private async ValueTask SkipInitialFixedLengthRowsAsync(long rowsToSkip, int recordLength, CancellationToken cancellationToken)
    {
        while (initialRowsSkipped < rowsToSkip)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var available = length - offset;
            if (available < recordLength)
            {
                if (endOfStream)
                {
                    offset = length;
                    return;
                }
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (trackLineNumbers)
            {
                sourceLineNumber += new FixedWidthLineScanner().CountNewlines(buffer.AsSpan(offset, recordLength), ref previousRecordEndedWithCr);
            }

            offset += recordLength;
            initialRowsSkipped++;
        }
    }

    private async ValueTask<bool> MoveNextFixedLengthAsync(int recordLength, CancellationToken cancellationToken)
    {
        while (true)
        {
            var available = length - offset;

            // Check if we have enough data for a record
            if (available >= recordLength)
            {
                recordCount++;
                if (recordCount > options.MaxRecordCount)
                {
                    throw new FixedWidthException(
                        FixedWidthErrorCode.TooManyRecords,
                        $"Maximum record count of {options.MaxRecordCount} exceeded.");
                }

                int rowStartLine = trackLineNumbers ? sourceLineNumber : 0;
                currentRowStart = offset;
                currentRowLength = recordLength;
                currentLineNumber = recordCount;
                currentSourceLineNumber = rowStartLine;

                // Count newlines in the record for source line tracking
                if (trackLineNumbers)
                {
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(buffer.AsSpan(offset, recordLength), ref previousRecordEndedWithCr);
                }

                offset += recordLength;
                hasCurrent = true;
                return true;
            }

            if (endOfStream)
            {
                // Handle partial record at end
                if (available > 0)
                {
                    throw new FixedWidthException(
                        FixedWidthErrorCode.InvalidRecordLength,
                        $"Expected record length of {recordLength}, but only {available} characters remaining.",
                        recordCount + 1);
                }
                return false;
            }

            await FillBufferAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> MoveNextLineBasedAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var span = buffer.AsSpan(offset, length - offset);

            // Ensure we have a complete line or reached end of stream
            if (!endOfStream && !new FixedWidthLineScanner().ContainsLineBreak(span))
            {
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (span.IsEmpty && endOfStream)
            {
                return false;
            }

            var lineEnd = new FixedWidthLineScanner().FindLineEnd(span);
            // Look ahead when CR is the final buffered character, including when skipping is complete.
            if (!endOfStream && lineEnd >= 0 && lineEnd == span.Length - 1 && span[lineEnd] == '\r')
            {
                // A large StreamReader.ReadAsync request can await unrelated input
                // even after receiving the LF that completes this record.
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            ReadOnlySpan<char> line;
            int consumed;

            if (lineEnd == -1)
            {
                if (!endOfStream)
                {
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                // Last line without newline
                line = span;
                consumed = span.Length;
            }
            else
            {
                line = span[..lineEnd];
                consumed = lineEnd + 1;
                if (lineEnd < span.Length - 1 && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n')
                {
                    consumed++;
                }
            }

            int rowStartLine = trackLineNumbers ? sourceLineNumber : 0;
            offset += consumed;

            // Handle empty lines
            if (line.IsEmpty && options.SkipEmptyLines)
            {
                if (trackLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            // Handle comment lines
            if (options.CommentCharacter is { } commentChar && line.Length > 0 && line[0] == commentChar)
            {
                if (trackLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            recordCount++;
            if (recordCount > options.MaxRecordCount)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRecords,
                    $"Maximum record count of {options.MaxRecordCount} exceeded.");
            }

            // Store the row data (need to ensure it's before the offset adjustment)
            currentRowStart = offset - consumed;
            currentRowLength = line.Length;
            currentLineNumber = recordCount;
            currentSourceLineNumber = rowStartLine;

            if (trackLineNumbers)
                sourceLineNumber++;

            hasCurrent = true;
            return true;
        }
    }

    private async ValueTask FillBufferAsync(CancellationToken cancellationToken)
    {
        if (offset > 0)
        {
            var remaining = buffer.AsSpan(offset, length - offset);
            remaining.CopyTo(buffer);
            length = remaining.Length;
            offset = 0;
        }

        if (buffer.Length - length < 8)
        {
            GrowCharBuffer();
        }

        while (true)
        {
            if (!bomChecked)
            {
                while (!streamEof && CouldBeBomPrefix(byteBuffer.AsSpan(byteOffset, byteLength - byteOffset), activeEncoding.Preamble))
                {
                    if (byteOffset > 0)
                    {
                        var unread = byteBuffer.AsSpan(byteOffset, byteLength - byteOffset);
                        unread.CopyTo(byteBuffer);
                        byteLength = unread.Length;
                        byteOffset = 0;
                    }

                    int bomRead = await countingStream.ReadAsync(
                        byteBuffer.AsMemory(byteLength, byteBuffer.Length - byteLength),
                        cancellationToken).ConfigureAwait(false);
                    if (bomRead == 0)
                    {
                        streamEof = true;
                        break;
                    }

                    byteLength += bomRead;
                }

                ProcessBom();
                bomChecked = true;
            }

            if (byteOffset < byteLength)
            {
                int availableBytes = byteLength - byteOffset;
                int availableChars = buffer.Length - length;
                int bytesToDecode = availableBytes;

                // Ensure the char slice can hold activeEncoding.GetMaxCharCount(bytesToDecode) so
                // DecoderNLS.Convert never sees an output-full condition and lazily allocates a 72 B fallback state.
                if (activeEncoding.GetMaxCharCount(bytesToDecode) > availableChars)
                {
                    if (availableChars < 8)
                    {
                        GrowCharBuffer();
                        continue;
                    }

                    int safeBytes = Math.Min(bytesToDecode, availableChars - 2);
                    while (safeBytes > 1 && activeEncoding.GetMaxCharCount(safeBytes) > availableChars)
                    {
                        safeBytes >>= 1;
                    }

                    if (activeEncoding.GetMaxCharCount(safeBytes) > availableChars)
                    {
                        GrowCharBuffer();
                        continue;
                    }

                    bytesToDecode = safeBytes;
                }

                bool isFinalSlice = streamEof && bytesToDecode == availableBytes;
                decoder.Convert(
                    byteBuffer.AsSpan(byteOffset, bytesToDecode),
                    buffer.AsSpan(length),
                    flush: isFinalSlice,
                    out int bytesUsed,
                    out int charsUsed,
                    out bool completed);

                byteOffset += bytesUsed;
                length += charsUsed;

                if (charsUsed > 0)
                {
                    return;
                }

                if (!completed && bytesUsed == 0)
                {
                    GrowCharBuffer();
                    continue;
                }

                continue;
            }

            if (streamEof)
            {
                decoder.Convert(
                    [],
                    buffer.AsSpan(length),
                    flush: true,
                    out _,
                    out int flushedChars,
                    out bool flushCompleted);

                length += flushedChars;
                if (flushCompleted)
                {
                    if (flushedChars == 0)
                    {
                        endOfStream = true;
                    }

                    return;
                }

                GrowCharBuffer();
                continue;
            }

            byteOffset = 0;
            byteLength = 0;
            int read = await countingStream.ReadAsync(byteBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                streamEof = true;
                continue;
            }

            byteLength = read;
        }
    }

    private void GrowCharBuffer()
    {
        // Check to prevent unbounded buffer growth (DoS protection)
        if (buffer.Length >= ABSOLUTE_MAX_BUFFER_SIZE)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.ParseError,
                string.Create(CultureInfo.InvariantCulture, $"Record exceeds maximum size of {ABSOLUTE_MAX_BUFFER_SIZE:N0} characters. ") +
                "Ensure records have proper line endings.");
        }

        var newBuffer = RentBuffer(buffer.Length * 2);
        buffer.AsSpan(0, length).CopyTo(newBuffer);
        ReturnBuffer(buffer);
        buffer = newBuffer;
    }

    private void ProcessBom()
    {
        var available = byteBuffer.AsSpan(byteOffset, byteLength - byteOffset);

        if (available.Length >= 4 && available[0] == 0xFF && available[1] == 0xFE && available[2] == 0x00 && available[3] == 0x00)
        {
            SwitchEncodingIfNeeded(Encoding.UTF32);
            byteOffset += 4;
            return;
        }

        if (available.Length >= 4 && available[0] == 0x00 && available[1] == 0x00 && available[2] == 0xFE && available[3] == 0xFF)
        {
            SwitchEncodingIfNeeded(new UTF32Encoding(bigEndian: true, byteOrderMark: true));
            byteOffset += 4;
            return;
        }

        if (available.Length >= 3 && available[0] == 0xEF && available[1] == 0xBB && available[2] == 0xBF)
        {
            SwitchEncodingIfNeeded(Encoding.UTF8);
            byteOffset += 3;
            return;
        }

        if (available.Length >= 2 && available[0] == 0xFF && available[1] == 0xFE)
        {
            SwitchEncodingIfNeeded(Encoding.Unicode);
            byteOffset += 2;
            return;
        }

        if (available.Length >= 2 && available[0] == 0xFE && available[1] == 0xFF)
        {
            SwitchEncodingIfNeeded(Encoding.BigEndianUnicode);
            byteOffset += 2;
            return;
        }

        var preamble = activeEncoding.Preamble;
        if (!preamble.IsEmpty && available.Length >= preamble.Length && available[..preamble.Length].SequenceEqual(preamble))
        {
            byteOffset += preamble.Length;
        }
    }

    private void SwitchEncodingIfNeeded(Encoding detected)
    {
        if (activeEncoding.CodePage != detected.CodePage)
        {
            activeEncoding = detected;
            decoder = detected.GetDecoder();
        }
    }

    private static bool CouldBeBomPrefix(ReadOnlySpan<byte> span, ReadOnlySpan<byte> customPreamble)
    {
        if (span.IsEmpty)
        {
            return true;
        }

        bool couldMatchStandard = span[0] switch
        {
            0xEF => span.Length == 1 || (span.Length == 2 && span[1] == 0xBB),
            0xFF => span.Length == 1
                    || (span.Length == 2 && span[1] == 0xFE)
                    || (span.Length == 3 && span[1] == 0xFE && span[2] == 0x00),
            0x00 => span.Length == 1
                    || (span.Length == 2 && span[1] == 0x00)
                    || (span.Length == 3 && span[1] == 0x00 && span[2] == 0xFE),
            0xFE => span.Length == 1,
            _ => false
        };

        if (couldMatchStandard)
        {
            return true;
        }

        return !customPreamble.IsEmpty && customPreamble.Length > span.Length && customPreamble.StartsWith(span);
    }

    /// <summary>
    /// Asynchronously releases resources used by the reader.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    /// <remarks>
    /// The underlying stream is only closed if <c>leaveOpen</c> was <see langword="false"/> when the reader was created.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (disposed)
            return ValueTask.CompletedTask;

        disposed = true;
        hasCurrent = false;
        ReturnBuffer(buffer);
        buffer = null!; // Prevent use-after-free
        bytePool.Return(byteBuffer, clearArray: true);
        byteBuffer = null!;
        return countingStream.DisposeAsync();
    }

    private char[] RentBuffer(int minimumLength)
    {
        return charPool.Rent(minimumLength);
    }

    private void ReturnBuffer(char[] toReturn)
    {
        charPool.Return(toReturn, clearArray: true);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(FixedWidthAsyncStreamReader));
        }
    }
}
