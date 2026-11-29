using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed class FixedWidthPipeSequenceReader : IAsyncDisposable, IPipePendingReadHost
{
    private readonly PipeReader reader;
    private readonly FixedWidthReadOptions options;
    private readonly Encoding? encoding;
    private readonly byte[]? commentPrefix;
    private readonly bool decodeCommentFallback;
    private readonly bool trackSourceLineNumbers;
    private readonly byte[]? nonUtf8Bom;
    private PipePendingRead<FixedWidthPipeSequenceReader>? pendingRead;
    private PipePendingRead<FixedWidthPipeSequenceReader>? abandonedPendingRead;

    private bool disposed;
    private bool completed;
    private bool hasDeferredResult;
    private bool deferredResult;
    private bool lastMoveNextAbortedForRetry;
    private bool bomProcessed;
    private bool nonUtf8BomChecked;
    private int nonUtf8BomMatched;
    private SequencePosition nonUtf8BomStartPosition;
    private SequencePosition nonUtf8BomResumePosition;

    internal bool Utf8BomDetected { get; private set; }
    internal long NonUtf8BomSegmentsVisited { get; private set; }
    private bool hasCurrent;
    private bool hasBufferedRead;
    private bool bufferedIsTrustedMemory;
    private bool bufferedIsCompleted;
    private SequencePosition bufferedExamined;
    private ReadOnlySequence<byte> bufferedData;
    private ReadOnlySequence<byte> currentRowData;
    private long remainingSkipRows;
    private bool pendingHeaderRow;
    private bool captureHeaderRow;
    private int recordCount;
    private int sourceLineNumber;
    private bool previousRecordEndedWithCr;
    private long totalBytesRead;
    private long previousUnreadBytes;
    private int currentRecordNumber;
    private int currentSourceLineNumber;

    internal FixedWidthPipeSequenceReader(PipeReader reader, FixedWidthReadOptions options, Encoding? encoding = null)
    {
        this.reader = reader;
        this.options = options;
        this.encoding = encoding;
        trackSourceLineNumbers = options.TrackSourceLineNumbers;
        remainingSkipRows = options.SkipRows;
        pendingHeaderRow = options.HasHeaderRow;
        sourceLineNumber = trackSourceLineNumbers ? 1 : 0;
        previousRecordEndedWithCr = false;
        bool isUtf8 = encoding is null || Utf8SpanParser.IsUtf8Encoding(encoding);
        nonUtf8Bom = isUtf8 ? null : ResolveNonUtf8Bom(encoding!);
        commentPrefix = !options.RecordLength.HasValue && options.CommentCharacter is { } commentChar && commentChar > 0x7F && !isUtf8
            ? ResolveCommentPrefix(encoding!, commentChar, out decodeCommentFallback)
            : null;
    }

    private static byte[] ResolveCommentPrefix(Encoding encoding, char commentChar, out bool decodeFallback)
    {
        decodeFallback = false;
        if (char.IsSurrogate(commentChar))
        {
            return [];
        }

        int maxByteCount;
        try
        {
            maxByteCount = encoding.GetMaxByteCount(1);
        }
        catch (NotSupportedException)
        {
            decodeFallback = true;
            return [];
        }

        byte[]? rentedBytes = maxByteCount > 64 ? ArrayPool<byte>.Shared.Rent(maxByteCount) : null;
        try
        {
            Span<byte> encoded = rentedBytes is not null ? rentedBytes.AsSpan() : stackalloc byte[64];
            Span<char> source = [commentChar];
            int byteCount;
            try
            {
                byteCount = encoding.GetBytes(source, encoded);
            }
            catch (EncoderFallbackException)
            {
                return [];
            }
            catch (NotSupportedException)
            {
                decodeFallback = true;
                return [];
            }

            if (byteCount == 0)
            {
                return [];
            }

            ReadOnlySpan<byte> candidate = encoded[..byteCount];
            int maxCharCount = encoding.GetMaxCharCount(byteCount);
            char[]? rentedChars = maxCharCount > 64 ? ArrayPool<char>.Shared.Rent(maxCharCount) : null;
            try
            {
                Span<char> decoded = rentedChars is not null ? rentedChars.AsSpan() : stackalloc char[64];
                int charCount;
                try
                {
                    charCount = encoding.GetChars(candidate, decoded);
                }
                catch (DecoderFallbackException)
                {
                    return [];
                }

                // Unencodable comment markers may fall back to '?' or replacement chars; require an exact round-trip.
                if (charCount == 1 && decoded[0] == commentChar)
                {
                    return candidate.ToArray();
                }

                if (commentChar == '\uFFFD')
                {
                    decodeFallback = true;
                }

                return [];
            }
            finally
            {
                if (rentedChars is not null)
                {
                    ArrayPool<char>.Shared.Return(rentedChars);
                }
            }
        }
        finally
        {
            if (rentedBytes is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedBytes);
            }
        }
    }

    private static byte[]? ResolveNonUtf8Bom(Encoding encoding)
    {
        byte[] preamble = encoding.GetPreamble();
        if (preamble.Length > 0)
        {
            return preamble;
        }

        return encoding.CodePage switch
        {
            1200 => [0xFF, 0xFE],
            1201 => [0xFE, 0xFF],
            12000 => [0xFF, 0xFE, 0x00, 0x00],
            12001 => [0x00, 0x00, 0xFE, 0xFF],
            _ => null
        };
    }

    private static bool TryProcessNonUtf8Bom(
        ref ReadOnlySequence<byte> buffer,
        bool isCompleted,
        byte[] bom,
        ref int bomMatched,
        ref SequencePosition bomStartPos,
        ref SequencePosition bomResumePos,
        ref bool preambleChecked,
        out bool preambleMatched,
        ref long segmentsVisited)
    {
        if (preambleChecked)
        {
            preambleMatched = false;
            return true;
        }

        SequenceReader<byte> probe;
        int startIndex;
        if (bom.Length > 16 && TryGetValidatedResumeSequence(
            buffer,
            bomMatched,
            bomStartPos,
            bomResumePos,
            out ReadOnlySequence<byte> resumedSlice,
            out long tailSegmentsWalked))
        {
            probe = new SequenceReader<byte>(resumedSlice);
            startIndex = bomMatched;
            segmentsVisited += tailSegmentsWalked;
        }
        else
        {
            probe = new SequenceReader<byte>(buffer);
            long advance = Math.Min(bomMatched, buffer.Length);
            if (advance > 0)
            {
                probe.Advance(advance);
            }

            startIndex = (int)advance;
            if (!buffer.IsSingleSegment)
            {
                foreach (var _ in buffer.Slice(buffer.Start, probe.Position))
                {
                    segmentsVisited++;
                }
            }
            else if (!buffer.IsEmpty)
            {
                segmentsVisited++;
            }
        }

        for (int i = startIndex; i < bom.Length; i++)
        {
            if (!probe.TryRead(out byte b))
            {
                if (!isCompleted)
                {
                    bomMatched = i;
                    bomStartPos = buffer.Start;
                    bomResumePos = probe.Position;
                    preambleMatched = false;
                    return false;
                }

                bomStartPos = default;
                bomResumePos = default;
                preambleChecked = true;
                preambleMatched = false;
                return true;
            }

            if (b != bom[i])
            {
                bomStartPos = default;
                bomResumePos = default;
                preambleChecked = true;
                preambleMatched = false;
                return true;
            }
        }

        buffer = buffer.Slice(probe.Position);
        bomStartPos = default;
        bomResumePos = default;
        preambleChecked = true;
        preambleMatched = true;
        return true;
    }

    private static bool TryGetValidatedResumeSequence(
        ReadOnlySequence<byte> buffer,
        int bomMatched,
        SequencePosition bomStartPos,
        SequencePosition bomResumePos,
        out ReadOnlySequence<byte> resumedSlice,
        out long tailSegmentsWalked)
    {
        resumedSlice = default;
        tailSegmentsWalked = 0;
        if (bomMatched <= 0
            || buffer.IsSingleSegment
            || !buffer.Start.Equals(bomStartPos)
            || bomResumePos.GetObject() is not ReadOnlySequenceSegment<byte> resumeSeg
            || buffer.End.GetObject() is not ReadOnlySequenceSegment<byte> endSeg)
        {
            return false;
        }

        int resumeIdx = bomResumePos.GetInteger();
        int endIdx = buffer.End.GetInteger();
        if ((uint)resumeIdx > (uint)resumeSeg.Memory.Length || (uint)endIdx > (uint)endSeg.Memory.Length)
        {
            return false;
        }

        long expectedTailBytes = buffer.Length - bomMatched;
        long tailBytes = 0;
        long segmentsWalked = 0;
        ReadOnlySequenceSegment<byte>? current = resumeSeg;
        while (current is not null)
        {
            segmentsWalked++;
            int segStart = ReferenceEquals(current, resumeSeg) ? resumeIdx : 0;
            int segEnd = ReferenceEquals(current, endSeg) ? endIdx : current.Memory.Length;
            if (segEnd < segStart)
            {
                return false;
            }

            tailBytes += segEnd - segStart;
            if (tailBytes > expectedTailBytes)
            {
                return false;
            }

            if (ReferenceEquals(current, endSeg))
            {
                if (tailBytes != expectedTailBytes)
                {
                    return false;
                }

                resumedSlice = buffer.Slice(bomResumePos);
                tailSegmentsWalked = segmentsWalked;
                return true;
            }

            current = current.Next;
        }

        return false;
    }

    internal FixedWidthPipeSequenceRow Current
    {
        get
        {
            ThrowIfDisposed();
            if (!hasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            return new FixedWidthPipeSequenceRow(
                currentRowData,
                currentRecordNumber,
                currentSourceLineNumber,
                options);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, false);
        if (disposed)
        {
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader)));
        }

        // Current is invalid after any MoveNextAsync attempt, even one canceled
        // before a new PipeReader read. Buffered bytes remain available to retry.
        hasCurrent = false;
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        if (hasDeferredResult)
        {
            hasDeferredResult = false;
            if (deferredResult)
            {
                hasCurrent = true;
                return ValueTask.FromResult(true);
            }

            completed = true;
            return ValueTask.FromResult(false);
        }

        if (completed)
        {
            return ValueTask.FromResult(false);
        }

        bool releaseBufferedFirst = false;
        if (hasBufferedRead && bufferedIsTrustedMemory)
        {
            try
            {
                if (TryAdvanceBuffered(cancellationToken, allowRelease: false, out bool hasMore))
                {
                    return ValueTask.FromResult(hasMore);
                }

                releaseBufferedFirst = true;
            }
            catch (OperationCanceledException oce)
            {
                return FromCanceledException(oce);
            }
            catch (FixedWidthException ex)
            {
                return ValueTask.FromException<bool>(ex);
            }
        }

        return MoveNextSlow(cancellationToken, releaseBufferedFirst);
    }

    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken, bool releaseBufferedFirst = false)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken, releaseBufferedFirst);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken, bool releaseBufferedFirst)
    {
        try
        {
            if (releaseBufferedFirst && hasBufferedRead)
            {
                bool wasCompleted = bufferedIsCompleted;
                ReleaseBufferedRead(bufferedData.Start, bufferedData.Length);
                if (wasCompleted)
                {
                    completed = true;
                    return ValueTask.FromResult(false);
                }
            }

            while (true)
            {
                if (!hasBufferedRead)
                {
                    DrainAbandonedPendingReadIfCompleted();
                    ValueTask<ReadResult> readTask = reader.ReadAsync(cancellationToken);
                    if (!readTask.IsCompleted)
                    {
                        return (pendingRead ??= new PipePendingRead<FixedWidthPipeSequenceReader>(this)).Start(
                            readTask.ConfigureAwait(false).GetAwaiter(),
                            cancellationToken);
                    }

                    ProcessReadResult(readTask.Result, cancellationToken);
                    if (!hasBufferedRead)
                    {
                        continue;
                    }
                }

                if (TryAdvanceBuffered(cancellationToken, allowRelease: true, out bool hasMore))
                {
                    return ValueTask.FromResult(hasMore);
                }
            }
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }
    }

    private struct MoveNextSlowScope(
        FixedWidthPipeSequenceReader owner,
        CancellationToken cancellationToken,
        bool releaseBufferedFirst) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSlowCore(cancellationToken, releaseBufferedFirst);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
    {
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.SetException(oce);
        return builder.Task;
    }

    private void ProcessReadResult(ReadResult result, CancellationToken cancellationToken)
    {
        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel a read without canceling the caller's token.
            // Keep any buffered data unconsumed and unexamined so a retry can resume.
            reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var originalBuffer = result.Buffer;
        var newBytes = originalBuffer.Length - previousUnreadBytes;
        if (newBytes > 0)
        {
            totalBytesRead += newBytes;
            if (options.MaxInputSize.HasValue && totalBytesRead > options.MaxInputSize.Value)
            {
                reader.AdvanceTo(originalBuffer.Start, originalBuffer.Start);
            }

            options.ValidateInputSize(totalBytesRead);
        }

        var buffer = originalBuffer;
        if (nonUtf8Bom is not null && !nonUtf8BomChecked)
        {
            long segmentsVisited = NonUtf8BomSegmentsVisited;
            bool finishedCustomCheck = TryProcessNonUtf8Bom(
                ref buffer,
                result.IsCompleted,
                nonUtf8Bom,
                ref nonUtf8BomMatched,
                ref nonUtf8BomStartPosition,
                ref nonUtf8BomResumePosition,
                ref nonUtf8BomChecked,
                out bool customBomMatched,
                ref segmentsVisited);
            NonUtf8BomSegmentsVisited = segmentsVisited;
            if (!finishedCustomCheck)
            {
                reader.AdvanceTo(buffer.Start, buffer.End);
                previousUnreadBytes = buffer.Length;
                return;
            }

            if (customBomMatched)
            {
                bomProcessed = true;
            }
        }

        if (!bomProcessed)
        {
            if (!FixedWidth.TryProcessUtf8Bom(ref buffer, result.IsCompleted, ref bomProcessed, out bool bomDetected))
            {
                reader.AdvanceTo(buffer.Start, buffer.End);
                previousUnreadBytes = buffer.Length;
                return;
            }

            if (bomDetected)
            {
                Utf8BomDetected = true;
            }
        }

        bufferedData = buffer;
        bufferedExamined = buffer.End;
        bufferedIsCompleted = result.IsCompleted;
        bufferedIsTrustedMemory = IsTrustedSingleSegment(buffer);
        hasBufferedRead = true;
    }

    private static bool IsTrustedSingleSegment(ReadOnlySequence<byte> buffer)
    {
        if (!buffer.IsSingleSegment)
        {
            return false;
        }

        if (!MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(buffer.First, out var manager))
        {
            return true;
        }

        var assembly = manager.GetType().Assembly;
        return assembly == typeof(Pipe).Assembly
            || assembly == typeof(MemoryPool<byte>).Assembly
            || assembly == typeof(byte[]).Assembly;
    }

    PipeReader IPipePendingReadHost.PipeReader => reader;
    bool IPipePendingReadHost.HasCompletedPipeReader => Volatile.Read(ref disposed);

    void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        abandonedPendingRead = keepForDeferredDrain ? pendingRead : null;
        pendingRead = null;
    }

    internal bool ConsumeLastMoveNextWasRetryable()
    {
        bool retryable = Volatile.Read(ref lastMoveNextAbortedForRetry);
        if (retryable)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, false);
        }

        return retryable;
    }

    private void DrainAbandonedPendingReadIfCompleted()
    {
        if (abandonedPendingRead is { } abandoned && abandoned.TryDrainCompleted())
        {
            abandonedPendingRead = null;
        }
    }

    void IPipePendingReadHost.OnPendingReadAborted(bool preserveRowResult, bool pendingResult)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        if (preserveRowResult)
        {
            hasDeferredResult = true;
            deferredResult = pendingResult;
            if (!pendingResult)
            {
                currentRowData = default;
            }
        }
        else
        {
            hasDeferredResult = false;
            deferredResult = false;
            currentRowData = default;
        }

        hasCurrent = false;
    }

    void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken)
        => ProcessReadResult(result, cancellationToken);

    bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow)
    {
        if (hasBufferedRead)
        {
            return TryAdvanceBuffered(cancellationToken, allowRelease: true, out hasRow);
        }

        hasRow = false;
        return false;
    }

    private bool TryAdvanceBuffered(CancellationToken cancellationToken, bool allowRelease, out bool hasMore)
    {
        var unreadBuffer = bufferedData;
        if (options.RecordLength is { } recordLength)
        {
            while (FixedWidth.TryReadPipeFixedLengthRecord(ref unreadBuffer, recordLength, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (remainingSkipRows > 0 || pendingHeaderRow)
                {
                    int rowStartLine = trackSourceLineNumbers ? sourceLineNumber : 0;
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref previousRecordEndedWithCr);
                    }

                    if (remainingSkipRows > 0)
                    {
                        remainingSkipRows--;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    pendingHeaderRow = false;
                    if (captureHeaderRow)
                    {
                        currentRowData = rowData;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = rowStartLine;
                        hasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                recordCount++;
                FixedWidth.EnsureRecordCount(recordCount, options.MaxRecordCount);

                int recordStartLine = trackSourceLineNumbers ? sourceLineNumber : 0;
                if (trackSourceLineNumbers)
                {
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref previousRecordEndedWithCr);
                }

                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = recordStartLine;
                hasCurrent = true;
                bufferedData = unreadBuffer;
                hasMore = true;
                return true;
            }

            if (bufferedIsCompleted && unreadBuffer.Length > 0 && remainingSkipRows <= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (pendingHeaderRow)
                {
                    pendingHeaderRow = false;
                    ReadOnlySequence<byte> partialHeader = unreadBuffer;
                    unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                    if (captureHeaderRow)
                    {
                        currentRowData = partialHeader;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = trackSourceLineNumbers ? sourceLineNumber : 0;
                        hasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }

                    bufferedData = unreadBuffer;
                }
                else
                {
                    FixedWidth.EnsureRecordCount(recordCount + 1, options.MaxRecordCount);
                    FixedWidth.ThrowInvalidPipeRecordLength(
                        recordLength,
                        unreadBuffer.Length,
                        recordCount + 1,
                        sourceLineNumber,
                        trackSourceLineNumbers);
                }
            }
        }
        else
        {
            while (FixedWidth.TryReadPipeLineRecord(ref unreadBuffer, bufferedIsCompleted, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rowStartLine = trackSourceLineNumbers ? sourceLineNumber : 0;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (pendingHeaderRow)
                {
                    pendingHeaderRow = false;
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    if (captureHeaderRow)
                    {
                        currentRowData = rowData;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = rowStartLine;
                        hasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (rowData.Length == 0 && options.SkipEmptyLines)
                {
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (options.CommentCharacter is { } commentChar &&
                    StartsWithComment(rowData, commentChar))
                {
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                recordCount++;
                FixedWidth.EnsureRecordCount(recordCount, options.MaxRecordCount);
                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = rowStartLine;
                hasCurrent = true;
                bufferedData = unreadBuffer;

                if (trackSourceLineNumbers)
                {
                    sourceLineNumber++;
                }

                hasMore = true;
                return true;
            }
        }

        if (!allowRelease)
        {
            bufferedData = unreadBuffer;
            hasMore = false;
            return false;
        }

        if (!bufferedIsCompleted)
        {
            ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length);
            hasMore = false;
            return false;
        }

        ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length);
        completed = true;
        hasMore = false;
        return true;
    }

    internal FixedWidthPipeRow CreateBorrowedCurrentRow(ref byte[]? rentedBuffer)
    {
        if (bufferedIsTrustedMemory)
        {
            return CreateBorrowedCurrentRowCore(ref rentedBuffer);
        }

        var scope = new CreateRowScope(this, rentedBuffer);
        var builder = AsyncValueTaskMethodBuilder.Create();
        try
        {
            builder.Start(ref scope);
            return scope.Result;
        }
        finally
        {
            rentedBuffer = scope.RentedBuffer;
        }
    }

    private bool StartsWithComment(ReadOnlySequence<byte> rowData, char commentChar)
    {
        if (commentPrefix is null || Utf8BomDetected)
        {
            return new FixedWidthLineScanner().StartsWithComment(rowData, commentChar);
        }

        if (commentPrefix.Length == 0)
        {
            if (!decodeCommentFallback || encoding is null || rowData.IsEmpty)
            {
                return false;
            }

            int sampleLength = (int)Math.Min(rowData.Length, 16);
            Span<byte> sample = stackalloc byte[sampleLength];
            rowData.Slice(0, sampleLength).CopyTo(sample);
            int maxChars = encoding.GetMaxCharCount(sampleLength);
            char[]? rentedChars = maxChars > 64 ? ArrayPool<char>.Shared.Rent(maxChars) : null;
            try
            {
                Span<char> decoded = rentedChars is not null ? rentedChars.AsSpan() : stackalloc char[64];
                int charCount = encoding.GetChars(sample, decoded);
                return charCount > 0 && decoded[0] == commentChar;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            finally
            {
                if (rentedChars is not null)
                {
                    ArrayPool<char>.Shared.Return(rentedChars);
                }
            }
        }

        if (rowData.Length < commentPrefix.Length)
        {
            return false;
        }

        int prefixLength = commentPrefix.Length;
        byte[]? rentedPrefix = prefixLength > 64 ? ArrayPool<byte>.Shared.Rent(prefixLength) : null;
        try
        {
            Span<byte> head = rentedPrefix is not null
                ? rentedPrefix.AsSpan(0, prefixLength)
                : stackalloc byte[prefixLength];
            rowData.Slice(0, prefixLength).CopyTo(head);
            return head.SequenceEqual(commentPrefix);
        }
        finally
        {
            if (rentedPrefix is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedPrefix);
            }
        }
    }

    internal async ValueTask<bool> TryReadHeaderRowAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!options.HasHeaderRow)
        {
            return false;
        }

        captureHeaderRow = true;
        try
        {
            return await MoveNextAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            captureHeaderRow = false;
        }
    }

    internal ReadOnlySequence<byte> ConsumeCapturedHeaderRow()
    {
        ReadOnlySequence<byte> header = currentRowData;
        hasCurrent = false;
        currentRowData = default;
        return header;
    }

    private FixedWidthPipeRow CreateBorrowedCurrentRowCore(ref byte[]? rentedBuffer)
    {
        if (currentRowData.IsEmpty)
        {
            return new FixedWidthPipeRow(ReadOnlyMemory<byte>.Empty, currentRecordNumber, currentSourceLineNumber, options);
        }

        if (currentRowData.IsSingleSegment)
        {
            return new FixedWidthPipeRow(currentRowData.First, currentRecordNumber, currentSourceLineNumber, options);
        }

        int rowLength = checked((int)currentRowData.Length);
        byte[] buffer = rentedBuffer is { Length: var currentLen } && currentLen >= rowLength
            ? rentedBuffer
            : GrowRentedBuffer(ref rentedBuffer, rowLength);
        currentRowData.CopyTo(buffer.AsSpan(0, rowLength));
        return new FixedWidthPipeRow(buffer.AsMemory(0, rowLength), currentRecordNumber, currentSourceLineNumber, options);
    }

    private struct CreateRowScope(FixedWidthPipeSequenceReader owner, byte[]? rentedBuffer) : IAsyncStateMachine
    {
        public byte[]? RentedBuffer = rentedBuffer;
        public FixedWidthPipeRow Result;

        public void MoveNext() => Result = owner.CreateBorrowedCurrentRowCore(ref RentedBuffer);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] GrowRentedBuffer(ref byte[]? rentedBuffer, int requiredLength)
    {
        byte[] replacement = ArrayPool<byte>.Shared.Rent(Math.Max(requiredLength, 256));
        if (rentedBuffer is { } previous)
        {
            rentedBuffer = null;
            ArrayPool<byte>.Shared.Return(previous, clearArray: false);
        }

        rentedBuffer = replacement;
        return replacement;
    }

    public ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref disposed))
        {
            return default;
        }

        if (pendingRead is { IsInFlight: true })
        {
            return ValueTask.FromException(
                new NotSupportedException($"Cannot dispose {nameof(FixedWidthPipeSequenceReader)} while MoveNextAsync is still in progress."));
        }

        Volatile.Write(ref disposed, true);
        completed = true;
        hasDeferredResult = false;
        deferredResult = false;
        var scope = new DisposeScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeCore()
    {
        try
        {
            abandonedPendingRead = null;
            nonUtf8BomStartPosition = default;
            nonUtf8BomResumePosition = default;
            ExceptionDispatchInfo? releaseFailure = null;
            if (hasBufferedRead)
            {
                try
                {
                    ReleaseBufferedRead(bufferedData.Start, bufferedData.Length);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    releaseFailure = ExceptionDispatchInfo.Capture(ex);
                }
            }

            ValueTask completeTask = reader.CompleteAsync();
            if (completeTask.IsCompleted)
            {
                completeTask.GetAwaiter().GetResult();
                releaseFailure?.Throw();
                return default;
            }

            return DisposeSlowAsync(completeTask, releaseFailure);
        }
        catch (OperationCanceledException oce)
        {
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.SetException(oce);
            return builder.Task;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException(ex);
        }
    }

    private static async ValueTask DisposeSlowAsync(ValueTask completeTask, ExceptionDispatchInfo? releaseFailure)
    {
        await completeTask.ConfigureAwait(false);
        releaseFailure?.Throw();
    }

    private struct DisposeScope(FixedWidthPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private void ReleaseBufferedRead(SequencePosition consumed, long unreadBytes)
    {
        if (!hasBufferedRead)
        {
            return;
        }

        SequencePosition examined = bufferedExamined;
        previousUnreadBytes = unreadBytes;
        hasBufferedRead = false;
        bufferedIsTrustedMemory = false;
        bufferedIsCompleted = false;
        bufferedData = default;
        bufferedExamined = default;
        reader.AdvanceTo(consumed, examined);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader));
        }
    }
}

internal readonly ref struct FixedWidthPipeSequenceRow
{
    private readonly ReadOnlySequence<byte> data;
    private readonly FixedWidthReadOptions options;

    internal FixedWidthPipeSequenceRow(
        ReadOnlySequence<byte> data,
        int recordNumber,
        int sourceLineNumber,
        FixedWidthReadOptions options)
    {
        this.data = data;
        this.options = options;
        RecordNumber = recordNumber;
        SourceLineNumber = sourceLineNumber;
    }

    internal int RecordNumber { get; }

    internal int SourceLineNumber { get; }

    internal int Length => checked((int)data.Length);

    internal bool TryGetContiguousRow(out FixedWidthByteSpanRow row)
    {
        if (data.IsSingleSegment)
        {
            row = new FixedWidthByteSpanRow(data.FirstSpan, RecordNumber, SourceLineNumber, options);
            return true;
        }

        row = default;
        return false;
    }

    internal FixedWidthByteSpanRow CreateContiguousRow(ReadOnlySpan<byte> buffer)
        => new(buffer, RecordNumber, SourceLineNumber, options);

    internal void CopyTo(Span<byte> destination) => data.CopyTo(destination);

    internal FixedWidthPipeRow ToOwnedRow()
        => FixedWidth.CreatePipeRow(data, RecordNumber, SourceLineNumber, options);
}
