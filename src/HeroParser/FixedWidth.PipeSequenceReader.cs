using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed class FixedWidthPipeSequenceReader : IAsyncDisposable, IPipePendingReadHost
{
    private const byte FLAG_UTF8_BOM_DETECTED = 1 << 0;
    private const byte FLAG_CONFIGURED_HAS_UTF8_PREAMBLE = 1 << 1;
    private const byte FLAG_PENDING_HEADER_ROW = 1 << 2;
    private const byte FLAG_CAPTURE_HEADER_ROW = 1 << 3;

    private sealed class AuxState
    {
        public Encoding? Encoding;
        public byte[]? CommentPrefix;
        public bool DecodeCommentFallback;
        public byte[]? Bom;
        public bool BomChecked;
        public int BomMatched;
        public SequencePosition BomStartPosition;
        public SequencePosition BomResumePosition;
        public long BomSegmentsVisited;
        public PipePendingRead<FixedWidthPipeSequenceReader>? AbandonedPendingRead;
        public bool HasDeferredResult;
        public bool DeferredResult;
    }

    private readonly PipeReader reader;
    private readonly FixedWidthReadOptions options;
    private readonly bool trackSourceLineNumbers;
    private PipePendingRead<FixedWidthPipeSequenceReader>? pendingRead;
    private AuxState? auxState;

    private bool disposed;
    private bool completed;
    private bool lastMoveNextAbortedForRetry;
    private bool bomProcessed;
    private byte headerFlags;

    internal bool Utf8BomDetected
    {
        get => (headerFlags & FLAG_UTF8_BOM_DETECTED) != 0;
        private set => SetHeaderFlag(FLAG_UTF8_BOM_DETECTED, value);
    }

    internal bool ConfiguredHasUtf8Preamble => (headerFlags & FLAG_CONFIGURED_HAS_UTF8_PREAMBLE) != 0;

    private bool PendingHeaderRow
    {
        get => (headerFlags & FLAG_PENDING_HEADER_ROW) != 0;
        set => SetHeaderFlag(FLAG_PENDING_HEADER_ROW, value);
    }

    private bool CaptureHeaderRow
    {
        get => (headerFlags & FLAG_CAPTURE_HEADER_ROW) != 0;
        set => SetHeaderFlag(FLAG_CAPTURE_HEADER_ROW, value);
    }

    internal long NonUtf8BomSegmentsVisited => auxState?.BomSegmentsVisited ?? 0;
    private bool hasCurrent;
    private bool hasBufferedRead;
    private bool bufferedIsTrustedMemory;
    private bool bufferedIsCompleted;
    private SequencePosition bufferedExamined;
    private ReadOnlySequence<byte> bufferedData;
    private ReadOnlySequence<byte> currentRowData;
    private int remainingSkipRows;
    private int recordCount;
    private int sourceLineNumber;
    private bool previousRecordEndedWithCr;
    private long totalBytesRead;
    private long previousUnreadBytes;
    private int currentRecordNumber;
    private int currentSourceLineNumber;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetHeaderFlag(byte flag, bool value)
    {
        if (value)
        {
            headerFlags |= flag;
        }
        else
        {
            headerFlags &= (byte)~flag;
        }
    }

    internal FixedWidthPipeSequenceReader(PipeReader reader, FixedWidthReadOptions options, Encoding? encoding = null)
    {
        this.reader = reader;
        this.options = options;
        trackSourceLineNumbers = options.TrackSourceLineNumbers;
        remainingSkipRows = options.SkipRows;
        if (options.HasHeaderRow)
        {
            headerFlags |= FLAG_PENDING_HEADER_ROW;
        }
        sourceLineNumber = trackSourceLineNumbers ? 1 : 0;
        previousRecordEndedWithCr = false;
        bool isUtf8 = encoding is null || Utf8SpanParser.IsUtf8Encoding(encoding);
        byte[]? bom;
        if (encoding is null || ReferenceEquals(encoding, Encoding.UTF8))
        {
            headerFlags |= FLAG_CONFIGURED_HAS_UTF8_PREAMBLE;
            bom = null;
        }
        else
        {
            bom = ResolveConfiguredBom(encoding, isUtf8, out bool hasUtf8Preamble);
            if (hasUtf8Preamble)
            {
                headerFlags |= FLAG_CONFIGURED_HAS_UTF8_PREAMBLE;
            }
        }

        bool decodeFallback = false;
        byte[]? commentPrefix = !options.RecordLength.HasValue && options.CommentCharacter is { } commentChar && commentChar > 0x7F && !isUtf8
            ? ResolveCommentPrefix(encoding!, commentChar, out decodeFallback)
            : null;
        if (bom is not null || commentPrefix is not null)
        {
            auxState = new AuxState
            {
                Encoding = encoding,
                Bom = bom,
                CommentPrefix = commentPrefix,
                DecodeCommentFallback = decodeFallback
            };
        }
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

    private static byte[]? ResolveConfiguredBom(Encoding encoding, bool isUtf8, out bool hasUtf8Preamble)
    {
        ReadOnlySpan<byte> preamble = encoding.Preamble;
        ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
        if (preamble.SequenceEqual(utf8Bom))
        {
            hasUtf8Preamble = true;
            return null;
        }

        hasUtf8Preamble = false;
        if (preamble.Length > 0)
        {
            return preamble.ToArray();
        }

        if (isUtf8)
        {
            return null;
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
        if (lastMoveNextAbortedForRetry)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, false);
        }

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

        if (auxState is { HasDeferredResult: true } cold)
        {
            cold.HasDeferredResult = false;
            if (cold.DeferredResult)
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
        long newBytes = originalBuffer.Length - previousUnreadBytes;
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
        if (auxState is { Bom: { } configuredBom, BomChecked: false } state)
        {
            long segmentsVisited = state.BomSegmentsVisited;
            bool finishedCustomCheck = TryProcessNonUtf8Bom(
                ref buffer,
                result.IsCompleted,
                configuredBom,
                ref state.BomMatched,
                ref state.BomStartPosition,
                ref state.BomResumePosition,
                ref state.BomChecked,
                out bool customBomMatched,
                ref segmentsVisited);
            state.BomSegmentsVisited = segmentsVisited;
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
        bufferedIsTrustedMemory = PipeMemoryTrust.IsTrusted(buffer);
        hasBufferedRead = true;
    }

    PipeReader IPipePendingReadHost.PipeReader => reader;
    bool IPipePendingReadHost.HasCompletedPipeReader => Volatile.Read(ref disposed);

    void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        if (keepForDeferredDrain)
        {
            (auxState ??= new AuxState()).AbandonedPendingRead = pendingRead;
        }
        else
        {
            auxState?.AbandonedPendingRead = null;
        }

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
        if (auxState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
        {
            cold.AbandonedPendingRead = null;
        }
    }

    void IPipePendingReadHost.OnPendingReadAborted(bool preserveRowResult, bool pendingResult)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        if (preserveRowResult)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.HasDeferredResult = true;
            cold.DeferredResult = pendingResult;
            if (!pendingResult)
            {
                currentRowData = default;
            }
        }
        else
        {
            if (auxState is not null)
            {
                auxState.HasDeferredResult = false;
                auxState.DeferredResult = false;
            }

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

                if (remainingSkipRows > 0 || PendingHeaderRow)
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

                    PendingHeaderRow = false;
                    if (CaptureHeaderRow)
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

                if (PendingHeaderRow)
                {
                    PendingHeaderRow = false;
                    ReadOnlySequence<byte> partialHeader = unreadBuffer;
                    unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                    if (CaptureHeaderRow)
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

                if (PendingHeaderRow)
                {
                    PendingHeaderRow = false;
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    if (CaptureHeaderRow)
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
        if (auxState is not { CommentPrefix: { } prefix } state || Utf8BomDetected)
        {
            return new FixedWidthLineScanner().StartsWithComment(rowData, commentChar);
        }

        if (prefix.Length == 0)
        {
            if (!state.DecodeCommentFallback || state.Encoding is null || rowData.IsEmpty)
            {
                return false;
            }

            int sampleLength = (int)Math.Min(rowData.Length, 16);
            Span<byte> sample = stackalloc byte[sampleLength];
            rowData.Slice(0, sampleLength).CopyTo(sample);
            int maxChars = state.Encoding.GetMaxCharCount(sampleLength);
            char[]? rentedChars = maxChars > 64 ? ArrayPool<char>.Shared.Rent(maxChars) : null;
            try
            {
                Span<char> decoded = rentedChars is not null ? rentedChars.AsSpan() : stackalloc char[64];
                int charCount = state.Encoding.GetChars(sample, decoded);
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

        if (rowData.Length < prefix.Length)
        {
            return false;
        }

        int prefixLength = prefix.Length;
        byte[]? rentedPrefix = prefixLength > 64 ? ArrayPool<byte>.Shared.Rent(prefixLength) : null;
        try
        {
            Span<byte> head = rentedPrefix is not null
                ? rentedPrefix.AsSpan(0, prefixLength)
                : stackalloc byte[prefixLength];
            rowData.Slice(0, prefixLength).CopyTo(head);
            return head.SequenceEqual(prefix);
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

        CaptureHeaderRow = true;
        try
        {
            return await MoveNextAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CaptureHeaderRow = false;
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
        if (auxState is not null)
        {
            auxState.HasDeferredResult = false;
            auxState.DeferredResult = false;
        }
        var scope = new DisposeScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeCore()
    {
        try
        {
            if (auxState is not null)
            {
                auxState.AbandonedPendingRead = null;
                auxState.BomStartPosition = default;
                auxState.BomResumePosition = default;
            }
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
