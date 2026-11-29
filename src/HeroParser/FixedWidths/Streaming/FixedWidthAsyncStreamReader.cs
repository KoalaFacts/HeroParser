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
    private readonly byte[] configuredPreamble;
    private Encoding activeEncoding;
    private Decoder decoder;
    private char[] buffer;
    private byte[] byteBuffer;
    private int byteOffset;
    private int byteLength;
    private bool configuredPreambleSettled;
    private bool detectEncoding;
    private bool streamEof;
    private bool decoderFlushed;
    private int preambleMatched;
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
        if (!stream.CanRead)
        {
            throw new ArgumentException("Stream was not readable.", nameof(stream));
        }

        this.options = options;
        trackLineNumbers = options.TrackSourceLineNumbers;
        // Resolve the decoder and snapshot any configured preamble once before renting pooled arrays
        // so constructor failures never leak pooled buffers and fragmented reads avoid per-chunk allocations.
        activeEncoding = encoding;
        decoder = encoding.GetDecoder();
        var preambleSpan = encoding.Preamble;
        configuredPreamble = preambleSpan.IsEmpty ? [] : preambleSpan.ToArray();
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
        configuredPreambleSettled = configuredPreamble.Length == 0;
        detectEncoding = true;
        streamEof = false;
        decoderFlushed = false;
        preambleMatched = 0;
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

        int scanned = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int available = length - offset;
            if (available == 0 && endOfStream)
            {
                initialRowsSkipped = (long)options.SkipRows + 1;
                return null;
            }

            int lineEnd = -1;
            if (scanned < available)
            {
                int relativeEnd = new FixedWidthLineScanner().FindLineEnd(buffer.AsSpan(offset + scanned, available - scanned));
                if (relativeEnd >= 0)
                {
                    lineEnd = scanned + relativeEnd;
                }
            }

            if (lineEnd == -1)
            {
                if (!endOfStream)
                {
                    scanned = available;
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }
            else if (!endOfStream && lineEnd == available - 1 && buffer[offset + lineEnd] == '\r')
            {
                scanned = lineEnd;
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var span = buffer.AsSpan(offset, available);
            ReadOnlySpan<char> lineSpan;
            int consumed;
            if (lineEnd == -1)
            {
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
            scanned = 0;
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

        int scanned = 0;
        while (initialRowsSkipped < rowsToSkip)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int available = length - offset;
            int lineEnd = -1;
            if (scanned < available)
            {
                int relativeEnd = new FixedWidthLineScanner().FindLineEnd(buffer.AsSpan(offset + scanned, available - scanned));
                if (relativeEnd >= 0)
                {
                    lineEnd = scanned + relativeEnd;
                }
            }

            if (lineEnd == -1)
            {
                if (endOfStream)
                {
                    offset = length;
                    return;
                }

                scanned = available;
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            // A split CRLF is one terminator, not a CR record followed by an empty LF record.
            if (!endOfStream && lineEnd == available - 1 && buffer[offset + lineEnd] == '\r')
            {
                scanned = lineEnd;
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            int consumed = lineEnd + 1;
            if (lineEnd < available - 1 && buffer[offset + lineEnd] == '\r' && buffer[offset + lineEnd + 1] == '\n')
            {
                consumed++;
            }

            offset += consumed;
            scanned = 0;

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
        int scanned = 0;
        while (true)
        {
            int available = length - offset;
            if (available == 0 && endOfStream)
            {
                return false;
            }

            int lineEnd = -1;
            if (scanned < available)
            {
                int relativeEnd = new FixedWidthLineScanner().FindLineEnd(buffer.AsSpan(offset + scanned, available - scanned));
                if (relativeEnd >= 0)
                {
                    lineEnd = scanned + relativeEnd;
                }
            }

            if (lineEnd == -1)
            {
                if (!endOfStream)
                {
                    scanned = available;
                    await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }
            else if (!endOfStream && lineEnd == available - 1 && buffer[offset + lineEnd] == '\r')
            {
                // Back up one character so the trailing CR is paired with any incoming LF.
                scanned = lineEnd;
                await FillBufferAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var span = buffer.AsSpan(offset, available);
            ReadOnlySpan<char> line;
            int consumed;

            if (lineEnd == -1)
            {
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
            scanned = 0;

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

        if (length == buffer.Length)
        {
            GrowCharBuffer();
        }

        while (true)
        {
            if (!configuredPreambleSettled)
            {
                if (byteOffset == byteLength && !streamEof)
                {
                    byteOffset = 0;
                    byteLength = 0;
                    int firstRead = await countingStream.ReadAsync(byteBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (firstRead == 0)
                    {
                        streamEof = true;
                        configuredPreambleSettled = true;
                        detectEncoding = false;
                        continue;
                    }

                    byteLength = firstRead;
                }

                bool prefixMatches = MatchConfiguredPreambleIncrementally();
                while (prefixMatches && preambleMatched < configuredPreamble.Length && !streamEof)
                {
                    if (byteOffset > 0)
                    {
                        var unread = byteBuffer.AsSpan(byteOffset, byteLength - byteOffset);
                        unread.CopyTo(byteBuffer);
                        byteLength = unread.Length;
                        byteOffset = 0;
                    }

                    if (byteLength == byteBuffer.Length)
                    {
                        GrowByteBuffer();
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
                    prefixMatches = MatchConfiguredPreambleIncrementally();
                }

                configuredPreambleSettled = true;
                if (prefixMatches && preambleMatched == configuredPreamble.Length)
                {
                    byteOffset += configuredPreamble.Length;
                    detectEncoding = false;
                }
                else if (prefixMatches)
                {
                    // EOF arrived mid-preamble; keep the configured decoder so EOF flushing runs its fallback.
                    detectEncoding = false;
                }
                else
                {
                    DetectStandardBom();
                }
            }

            if (byteOffset < byteLength)
            {
                int availableBytes = byteLength - byteOffset;
                int availableChars = buffer.Length - length;
                if (availableChars == 0)
                {
                    GrowCharBuffer();
                    continue;
                }

                int bytesToDecode = availableBytes;

                // Prefer fitting activeEncoding.GetMaxCharCount(bytesToDecode) inside availableChars so
                // DecoderNLS never allocates a lazy 72 B fallback state. When already at ABSOLUTE_MAX_BUFFER_SIZE,
                // fall back to Decoder.Convert so the remaining char slots can still be filled.
                if (activeEncoding.GetMaxCharCount(bytesToDecode) > availableChars)
                {
                    int safeBytes = availableChars >= 8 ? Math.Min(bytesToDecode, availableChars - 2) : 0;
                    while (safeBytes > 1 && activeEncoding.GetMaxCharCount(safeBytes) > availableChars)
                    {
                        safeBytes >>= 1;
                    }

                    if (safeBytes >= 1 && activeEncoding.GetMaxCharCount(safeBytes) <= availableChars)
                    {
                        bytesToDecode = safeBytes;
                    }
                    else if (buffer.Length < ABSOLUTE_MAX_BUFFER_SIZE)
                    {
                        GrowCharBuffer();
                        continue;
                    }
                    else
                    {
                        bool isFinalSliceAtCap = streamEof;
                        decoder.Convert(
                            byteBuffer.AsSpan(byteOffset, availableBytes),
                            buffer.AsSpan(length),
                            flush: isFinalSliceAtCap,
                            out int bytesUsed,
                            out int convertedChars,
                            out bool convertCompleted);

                        byteOffset += bytesUsed;
                        length += convertedChars;
                        if (isFinalSliceAtCap && byteOffset == byteLength && convertCompleted)
                        {
                            decoderFlushed = true;
                        }

                        if (convertedChars > 0)
                        {
                            return;
                        }

                        if (!convertCompleted && bytesUsed == 0)
                        {
                            GrowCharBuffer();
                        }

                        continue;
                    }
                }

                bool isFinalSlice = streamEof && bytesToDecode == availableBytes;
                int charsUsed = decoder.GetChars(byteBuffer, byteOffset, bytesToDecode, buffer, length, flush: isFinalSlice);
                byteOffset += bytesToDecode;
                length += charsUsed;
                if (isFinalSlice)
                {
                    decoderFlushed = true;
                }

                if (charsUsed > 0)
                {
                    return;
                }

                continue;
            }

            if (streamEof)
            {
                if (decoderFlushed)
                {
                    endOfStream = true;
                    return;
                }

                // Avoid GetCharCount(..., flush: true) + GetChars(..., flush: true) so custom DecoderFallbacks
                // execute only once at EOF; reserve up to GetMaxCharCount(0) and flush once directly.
                int maxFlushChars = activeEncoding.GetMaxCharCount(0);
                while (buffer.Length - length < maxFlushChars)
                {
                    GrowCharBuffer();
                }

                int flushedChars = decoder.GetChars(byteBuffer, 0, 0, buffer, length, flush: true);
                length += flushedChars;
                decoderFlushed = true;
                if (flushedChars == 0)
                {
                    endOfStream = true;
                }

                return;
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
            if (detectEncoding)
            {
                DetectStandardBom();
            }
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

        int nextSize = (int)Math.Min((long)buffer.Length * 2, ABSOLUTE_MAX_BUFFER_SIZE);
        var newBuffer = RentBuffer(nextSize);
        buffer.AsSpan(0, length).CopyTo(newBuffer);
        ReturnBuffer(buffer);
        buffer = newBuffer;
    }

    private bool MatchConfiguredPreambleIncrementally()
    {
        int available = byteLength - byteOffset;
        int remainingToCompare = Math.Min(available, configuredPreamble.Length) - preambleMatched;
        if (remainingToCompare <= 0)
        {
            return true;
        }

        ReadOnlySpan<byte> bufferedSlice = byteBuffer.AsSpan(byteOffset + preambleMatched, remainingToCompare);
        ReadOnlySpan<byte> expectedSlice = configuredPreamble.AsSpan(preambleMatched, remainingToCompare);
        if (!bufferedSlice.SequenceEqual(expectedSlice))
        {
            return false;
        }

        preambleMatched += remainingToCompare;
        return true;
    }

    private void DetectStandardBom()
    {
        int count = byteLength - byteOffset;
        if (count < 2)
        {
            // Like StreamReader.DetectEncoding(), keep detection armed across a 1-byte read without blocking.
            return;
        }

        var available = byteBuffer.AsSpan(byteOffset, count);

        if (available[0] == 0xFE && available[1] == 0xFF)
        {
            SwitchEncoding(Encoding.BigEndianUnicode);
            byteOffset += 2;
            detectEncoding = false;
            return;
        }

        if (available[0] == 0xFF && available[1] == 0xFE)
        {
            if (count >= 4 && available[2] == 0x00 && available[3] == 0x00)
            {
                SwitchEncoding(Encoding.UTF32);
                byteOffset += 4;
            }
            else
            {
                SwitchEncoding(Encoding.Unicode);
                byteOffset += 2;
            }

            detectEncoding = false;
            return;
        }

        if (count >= 3 && available[0] == 0xEF && available[1] == 0xBB && available[2] == 0xBF)
        {
            SwitchEncoding(Encoding.UTF8);
            byteOffset += 3;
            detectEncoding = false;
            return;
        }

        if (count >= 4 && available[0] == 0x00 && available[1] == 0x00 && available[2] == 0xFE && available[3] == 0xFF)
        {
            SwitchEncoding(new UTF32Encoding(bigEndian: true, byteOrderMark: true));
            byteOffset += 4;
            detectEncoding = false;
            return;
        }

        if (count == 2)
        {
            // Match StreamReader.DetectEncoding(): decode unrecognized 2-byte chunks immediately
            // while keeping detection armed on the following read.
            return;
        }

        detectEncoding = false;
    }

    private void GrowByteBuffer()
    {
        if (byteBuffer.Length >= ABSOLUTE_MAX_BUFFER_SIZE)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.ParseError,
                string.Create(CultureInfo.InvariantCulture, $"Record exceeds maximum size of {ABSOLUTE_MAX_BUFFER_SIZE:N0} characters. ") +
                "Ensure records have proper line endings.");
        }

        int nextSize = (int)Math.Min((long)byteBuffer.Length * 2, ABSOLUTE_MAX_BUFFER_SIZE);
        var newBuffer = bytePool.Rent(nextSize);
        byteBuffer.AsSpan(0, byteLength).CopyTo(newBuffer);
        bytePool.Return(byteBuffer, clearArray: true);
        byteBuffer = newBuffer;
    }

    private void SwitchEncoding(Encoding detected)
    {
        // Always adopt the auto-detected BOM encoding and its decoder/fallback behavior
        // when the configured encoding's own preamble did not match (e.g., UTF8Encoding(false, true)).
        activeEncoding = detected;
        decoder = detected.GetDecoder();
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
