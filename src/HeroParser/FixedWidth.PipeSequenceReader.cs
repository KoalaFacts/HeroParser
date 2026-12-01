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
    private const int STATE_IDLE = 0;
    private const int STATE_ACTIVE = 1;
    private const int STATE_PENDING = 2;
    private const int STATE_DISPOSED = 3;
    private const int STATE_AWAITING_GET_RESULT = 4;

    private const ushort FLAG_UTF8_BOM_DETECTED = 1 << 0;
    private const ushort FLAG_CONFIGURED_HAS_UTF8_PREAMBLE = 1 << 1;
    private const ushort FLAG_PENDING_HEADER_ROW = 1 << 2;
    private const ushort FLAG_CAPTURE_HEADER_ROW = 1 << 3;
    private const ushort FLAG_TRACK_SOURCE_LINE_NUMBERS = 1 << 4;
    private const ushort FLAG_COMPLETED = 1 << 5;
    private const ushort FLAG_BOM_PROCESSED = 1 << 6;
    private const ushort FLAG_HAS_CURRENT = 1 << 7;
    private const ushort FLAG_HAS_BUFFERED_READ = 1 << 8;
    private const ushort FLAG_BUFFERED_IS_TRUSTED_MEMORY = 1 << 9;
    private const ushort FLAG_BUFFERED_IS_COMPLETED = 1 << 10;
    private const ushort FLAG_PREVIOUS_RECORD_ENDED_WITH_CR = 1 << 11;
    private const ushort FLAG_RETAINED_TRUSTED_TAIL = 1 << 12;
    private const ushort FLAG_PIPE_COMPLETED = 1 << 13;
    private const ushort FLAG_UTF8_REPLACEMENT_FALLBACK = 1 << 14;
    private const ushort FLAG_SUPPRESS_CLEANUP_FAILURE = 1 << 15;

    private sealed class AuxState : IPipeUnadvancedReadState
    {
        public Encoding? Encoding;
        public Decoder? CommentDecoder;
        public int CommentMaxCharsPerChunk;
        public byte[]? CommentPrefix;
        public bool DecodeCommentFallback;
        public bool ValidateDiscardedRows;
        public byte[]? Bom;
        public bool BomChecked;
        public int BomMatched;
        public SequencePosition BomStartPosition;
        public SequencePosition BomResumePosition;
        public long BomSegmentsVisited;
        public PipePendingRead<FixedWidthPipeSequenceReader>? PendingRead;
        public PipePendingRead<FixedWidthPipeSequenceReader>? AbandonedPendingRead;
        public SequencePosition UnadvancedConsumed;
        public SequencePosition UnadvancedExamined;
        public bool HasUnadvancedRead;
        public bool UnadvancedWasCompleted;
        public bool HasDeferredResult;
        public bool DeferredResult;

        public void RestoreUnadvancedRead(SequencePosition consumed, SequencePosition examined, bool wasCompleted)
        {
            HasUnadvancedRead = true;
            UnadvancedConsumed = consumed;
            UnadvancedExamined = examined;
            UnadvancedWasCompleted = wasCompleted;
        }
    }

    private readonly PipeReader reader;
    private readonly FixedWidthReadOptions options;
    private AuxState? auxState;

    private ReadOnlySequence<byte> bufferedData;
    private ReadOnlySequence<byte> currentRowData;
    private long totalBytesRead;
    private long previousUnreadBytes;

    private int lifecycleState;
    private int remainingSkipRows;
    private int recordCount;
    private int sourceLineNumber;
    private int currentRecordNumber;
    private int currentSourceLineNumber;
    private ushort stateFlags;
    private bool lastMoveNextAbortedForRetry;

    internal bool Utf8BomDetected
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_UTF8_BOM_DETECTED) != 0;
        private set => SetStateFlag(FLAG_UTF8_BOM_DETECTED, value);
    }

    internal bool ConfiguredHasUtf8Preamble
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_CONFIGURED_HAS_UTF8_PREAMBLE) != 0;
    }

    private bool PendingHeaderRow
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_PENDING_HEADER_ROW) != 0;
        set => SetStateFlag(FLAG_PENDING_HEADER_ROW, value);
    }

    private bool CaptureHeaderRow
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_CAPTURE_HEADER_ROW) != 0;
        set => SetStateFlag(FLAG_CAPTURE_HEADER_ROW, value);
    }

    private bool TrackSourceLineNumbers
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_TRACK_SOURCE_LINE_NUMBERS) != 0;
    }

    private bool Completed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_COMPLETED) != 0;
        set => SetStateFlag(FLAG_COMPLETED, value);
    }

    private bool BomProcessed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_BOM_PROCESSED) != 0;
        set => SetStateFlag(FLAG_BOM_PROCESSED, value);
    }

    private bool HasCurrent
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_HAS_CURRENT) != 0;
        set => SetStateFlag(FLAG_HAS_CURRENT, value);
    }

    private bool HasBufferedRead
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_HAS_BUFFERED_READ) != 0;
        set => SetStateFlag(FLAG_HAS_BUFFERED_READ, value);
    }

    private bool BufferedIsTrustedMemory
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_BUFFERED_IS_TRUSTED_MEMORY) != 0;
        set => SetStateFlag(FLAG_BUFFERED_IS_TRUSTED_MEMORY, value);
    }

    private bool BufferedIsCompleted
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_BUFFERED_IS_COMPLETED) != 0;
        set => SetStateFlag(FLAG_BUFFERED_IS_COMPLETED, value);
    }

    private bool PreviousRecordEndedWithCr
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_PREVIOUS_RECORD_ENDED_WITH_CR) != 0;
        set => SetStateFlag(FLAG_PREVIOUS_RECORD_ENDED_WITH_CR, value);
    }

    private bool RetainedTrustedTail
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_RETAINED_TRUSTED_TAIL) != 0;
        set => SetStateFlag(FLAG_RETAINED_TRUSTED_TAIL, value);
    }

    private bool PipeCompleted
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_PIPE_COMPLETED) != 0;
        set => SetStateFlag(FLAG_PIPE_COMPLETED, value);
    }

    private bool SuppressCleanupFailure
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_SUPPRESS_CLEANUP_FAILURE) != 0;
        set => SetStateFlag(FLAG_SUPPRESS_CLEANUP_FAILURE, value);
    }

    internal void SuppressCleanupFailureOnDispose() => SuppressCleanupFailure = true;

    internal long NonUtf8BomSegmentsVisited => auxState?.BomSegmentsVisited ?? 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetStateFlag(ushort flag, bool value)
    {
        if (value)
        {
            stateFlags |= flag;
        }
        else
        {
            stateFlags &= (ushort)~flag;
        }
    }

    internal FixedWidthPipeSequenceReader(PipeReader reader, FixedWidthReadOptions options, Encoding? encoding = null)
    {
        this.reader = reader;
        this.options = options;
        if (options.TrackSourceLineNumbers)
        {
            stateFlags |= FLAG_TRACK_SOURCE_LINE_NUMBERS;
        }

        remainingSkipRows = options.SkipRows;
        if (options.HasHeaderRow)
        {
            stateFlags |= FLAG_PENDING_HEADER_ROW;
        }

        sourceLineNumber = options.TrackSourceLineNumbers ? 1 : 0;
        bool isUtf8 = encoding is null || Utf8SpanParser.IsUtf8Encoding(encoding);
        byte[]? bom;
        if (encoding is null)
        {
            stateFlags |= FLAG_CONFIGURED_HAS_UTF8_PREAMBLE;
            bom = null;
        }
        else if (ReferenceEquals(encoding, Encoding.UTF8))
        {
            stateFlags |= FLAG_CONFIGURED_HAS_UTF8_PREAMBLE | FLAG_UTF8_REPLACEMENT_FALLBACK;
            bom = null;
        }
        else
        {
            bom = ResolveConfiguredBom(encoding, isUtf8, out bool hasUtf8Preamble);
            if (hasUtf8Preamble)
            {
                stateFlags |= FLAG_CONFIGURED_HAS_UTF8_PREAMBLE;
            }
        }

        bool decodeFallback = false;
        byte[]? commentPrefix = !options.RecordLength.HasValue
            && options.CommentCharacter is { } commentChar
            && ((commentChar > 0x7F && !isUtf8)
                || (encoding is not null
                    && (stateFlags & FLAG_UTF8_REPLACEMENT_FALLBACK) == 0
                    && CanDecoderFallbackProduceComment(encoding, commentChar)))
            ? ResolveCommentPrefix(encoding!, commentChar, out decodeFallback)
            : null;
        bool validateDiscardedRows = encoding is not null
            && (options.SkipRows > 0 || options.HasHeaderRow || (!options.RecordLength.HasValue && options.CommentCharacter.HasValue))
            && !CanSkipDiscardedRowValidation(encoding);
        if (bom is not null || commentPrefix is not null || validateDiscardedRows)
        {
            auxState = new AuxState
            {
                Encoding = encoding,
                Bom = bom,
                CommentPrefix = commentPrefix,
                DecodeCommentFallback = decodeFallback,
                ValidateDiscardedRows = validateDiscardedRows
            };
        }
    }

    private static bool CanDecoderFallbackProduceComment(Encoding encoding, char commentChar)
        => encoding.DecoderFallback switch
        {
            DecoderExceptionFallback => false,
            DecoderReplacementFallback { DefaultString: { Length: > 0 } replacement } => replacement[0] == commentChar,
            _ => true
        };

    private static byte[] ResolveCommentPrefix(Encoding encoding, char commentChar, out bool decodeFallback)
    {
        decodeFallback = CanDecoderFallbackProduceComment(encoding, commentChar);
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
        ReadOnlySpan<byte> preamble;
        try
        {
            preamble = encoding.Preamble;
        }
        catch (NotSupportedException)
        {
            hasUtf8Preamble = false;
            preamble = default;
        }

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
        AuxState state,
        out bool preambleMatched)
    {
        if (state.BomChecked)
        {
            preambleMatched = false;
            return true;
        }

        byte[] bom = state.Bom!;
        int bomMatched = state.BomMatched;
        SequencePosition bomStartPos = state.BomStartPosition;
        SequencePosition bomResumePos = state.BomResumePosition;
        long segmentsVisited = state.BomSegmentsVisited;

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
                    state.BomMatched = i;
                    state.BomStartPosition = buffer.Start;
                    state.BomResumePosition = probe.Position;
                    state.BomSegmentsVisited = segmentsVisited;
                    preambleMatched = false;
                    return false;
                }

                state.BomStartPosition = default;
                state.BomResumePosition = default;
                state.BomChecked = true;
                state.BomSegmentsVisited = segmentsVisited;
                preambleMatched = false;
                return true;
            }

            if (b != bom[i])
            {
                state.BomStartPosition = default;
                state.BomResumePosition = default;
                state.BomChecked = true;
                state.BomSegmentsVisited = segmentsVisited;
                preambleMatched = false;
                return true;
            }
        }

        buffer = buffer.Slice(probe.Position);
        state.BomStartPosition = default;
        state.BomResumePosition = default;
        state.BomChecked = true;
        state.BomSegmentsVisited = segmentsVisited;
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
            if (!HasCurrent)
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

        int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
        if (prevLifecycle == STATE_DISPOSED)
        {
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader)));
        }

        if (prevLifecycle != STATE_IDLE)
        {
            return ValueTask.FromException<bool>(
                new NotSupportedException($"Concurrent MoveNextAsync calls on {nameof(FixedWidthPipeSequenceReader)} are not supported."));
        }

        bool handedOffToSlow = false;
        try
        {
            // Current is invalid after any MoveNextAsync attempt, even one canceled
            // before a new PipeReader read. Buffered bytes remain available to retry.
            HasCurrent = false;
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<bool>(cancellationToken);
            }

            if (!Completed && SuppressCleanupFailure)
            {
                SuppressCleanupFailure = false;
            }

            if (auxState is { HasDeferredResult: true } cold)
            {
                cold.HasDeferredResult = false;
                if (cold.DeferredResult)
                {
                    HasCurrent = true;
                    return ValueTask.FromResult(true);
                }

                Completed = true;
                return ValueTask.FromResult(false);
            }

            if (Completed)
            {
                return ValueTask.FromResult(false);
            }

            bool releaseBufferedFirst = false;
            if (CanUseBufferedFastPath())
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
                    SuppressCleanupFailure = true;
                    return ValueTask.FromException<bool>(ex);
                }
            }

            handedOffToSlow = true;
            return MoveNextSlow(cancellationToken, releaseBufferedFirst);
        }
        finally
        {
            if (!handedOffToSlow)
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }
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
        bool handedOffToPending = false;
        try
        {
            if (releaseBufferedFirst && HasBufferedRead)
            {
                bool wasCompleted = BufferedIsCompleted;
                ReleaseBufferedRead(bufferedData.Start, bufferedData.Length, markCompleted: wasCompleted);
                if (wasCompleted)
                {
                    Completed = true;
                    return ValueTask.FromResult(false);
                }
            }

            while (true)
            {
                if (!HasBufferedRead)
                {
                    if (auxState is { AbandonedPendingRead: { } abandoned } cold)
                    {
                        if (abandoned.TryDrainOrGetActiveDrainTask(out Task? activeDrainTask))
                        {
                            cold.AbandonedPendingRead = null;
                        }
                        else if (activeDrainTask is not null)
                        {
                            Volatile.Write(ref lifecycleState, STATE_PENDING);
                            handedOffToPending = true;
                            return WaitForAbandonedDrainAndMoveNextAsync(activeDrainTask, cancellationToken);
                        }
                        else
                        {
                            Volatile.Write(ref lastMoveNextAbortedForRetry, true);
                            throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                        }
                    }

                    if (!PipeAbandonedReadRegistry.TryDrainOrGetActiveDrainTask(reader, out Task? sharedDrainTask))
                    {
                        if (sharedDrainTask is not null)
                        {
                            Volatile.Write(ref lifecycleState, STATE_PENDING);
                            handedOffToPending = true;
                            return WaitForAbandonedDrainAndMoveNextAsync(sharedDrainTask, cancellationToken);
                        }

                        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
                        throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                    }

                    ValueTask<ReadResult> readTask = ReplayUnadvancedOrReadAsync(cancellationToken, out bool completedWithoutRead);
                    if (completedWithoutRead)
                    {
                        Completed = true;
                        return ValueTask.FromResult(false);
                    }
                    if (!readTask.IsCompleted)
                    {
                        AuxState state = auxState ??= new AuxState();
                        PipePendingRead<FixedWidthPipeSequenceReader> pending = state.PendingRead is { CanReuse: true } reusable
                            ? reusable
                            : (state.PendingRead = new PipePendingRead<FixedWidthPipeSequenceReader>(this));
                        Volatile.Write(ref lifecycleState, STATE_PENDING);
                        handedOffToPending = true;
                        try
                        {
                            return pending.Start(
                                readTask.ConfigureAwait(false).GetAwaiter(),
                                cancellationToken);
                        }
                        catch
                        {
                            Volatile.Write(ref lifecycleState, STATE_IDLE);
                            throw;
                        }
                    }

                    ProcessReadResult(readTask.Result, cancellationToken);
                    if (!HasBufferedRead)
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
            if (ex is FixedWidthException or IOException)
            {
                SuppressCleanupFailure = true;
            }

            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            if (!handedOffToPending)
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }
    }

    private async ValueTask<bool> WaitForAbandonedDrainAndMoveNextAsync(Task activeDrainTask, CancellationToken cancellationToken)
    {
        try
        {
            await activeDrainTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (auxState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
            {
                cold.AbandonedPendingRead = null;
            }
        }
        catch
        {
            Volatile.Write(ref lifecycleState, STATE_IDLE);
            throw;
        }

        Volatile.Write(ref lifecycleState, STATE_ACTIVE);
        return await MoveNextSlow(cancellationToken).ConfigureAwait(false);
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
        ReadOnlySequence<byte> prevTrusted = RetainedTrustedTail ? bufferedData : default;
        RetainedTrustedTail = false;
        bufferedData = default;

        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel a read without canceling the caller's token.
            // Keep any buffered data unconsumed and unexamined so a retry can resume.
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var originalBuffer = result.Buffer;
        long newBytes = originalBuffer.Length - previousUnreadBytes;
        if (newBytes > 0)
        {
            totalBytesRead += newBytes;
            if (options.MaxInputSize.HasValue && totalBytesRead > options.MaxInputSize.Value)
            {
                ReleaseOrRetainUnadvancedRead(originalBuffer.Start);
            }

            options.ValidateInputSize(totalBytesRead);
        }

        var buffer = originalBuffer;
        if (auxState is { Bom: not null, BomChecked: false } state)
        {
            bool finishedCustomCheck = TryProcessNonUtf8Bom(
                ref buffer,
                result.IsCompleted,
                state,
                out bool customBomMatched);
            if (!finishedCustomCheck)
            {
                previousUnreadBytes = buffer.Length;
                AdvanceOrRetainUnadvancedRead(buffer.Start, buffer.End);
                return;
            }

            if (customBomMatched)
            {
                BomProcessed = true;
            }
        }

        if (!BomProcessed)
        {
            bool bomHandled = BomProcessed;
            bool processResult = FixedWidth.TryProcessUtf8Bom(ref buffer, result.IsCompleted, ref bomHandled, out bool bomDetected);
            BomProcessed = bomHandled;
            if (!processResult)
            {
                previousUnreadBytes = buffer.Length;
                AdvanceOrRetainUnadvancedRead(buffer.Start, buffer.End);
                return;
            }

            if (bomDetected)
            {
                Utf8BomDetected = true;
            }
        }

        bufferedData = buffer;
        BufferedIsCompleted = result.IsCompleted;
        BufferedIsTrustedMemory = new PipeBufferWindow(buffer).IsTrustedMemory(prevTrusted);
        HasBufferedRead = true;
    }

    PipeReader IPipePendingReadHost.PipeReader => reader;
    bool IPipePendingReadHost.HasCompletedPipeReader => PipeCompleted;
    void IPipePendingReadHost.OnPendingReadAwaitingGetResult() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
    void IPipePendingReadHost.OnPendingReadCompleted() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_IDLE, STATE_AWAITING_GET_RESULT);
    void IPipePendingReadHost.OnPendingReadFaulted(Exception exception)
    {
        if (exception is FixedWidthException or IOException)
        {
            SuppressCleanupFailure = true;
        }
    }

    void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
    {
        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        if (keepForDeferredDrain)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.AbandonedPendingRead = cold.PendingRead ?? cold.AbandonedPendingRead;
            cold.PendingRead = null;
        }
        else if (auxState is not null)
        {
            auxState.AbandonedPendingRead = null;
            auxState.PendingRead = null;
        }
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

        PipeAbandonedReadRegistry.DrainCompleted(reader, auxState?.AbandonedPendingRead);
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

        HasCurrent = false;
    }

    void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken)
        => ProcessReadResult(result, cancellationToken);

    bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow)
    {
        if (HasBufferedRead)
        {
            return TryAdvanceBuffered(cancellationToken, allowRelease: true, out hasRow);
        }

        hasRow = false;
        return false;
    }

    private static bool CanSkipDiscardedRowValidation(Encoding encoding)
        => ReferenceEquals(encoding.DecoderFallback, DecoderFallback.ReplacementFallback)
            || Utf8SpanParser.SupportsDirectUtf8Bytes(encoding);

    private void ValidateDiscardedRowIfNeeded(ReadOnlySequence<byte> rowData)
    {
        if (auxState is not { ValidateDiscardedRows: true, Encoding: { } configuredEncoding } || rowData.IsEmpty)
        {
            return;
        }

        Encoding effective = !Utf8BomDetected || ConfiguredHasUtf8Preamble
            ? configuredEncoding
            : Encoding.UTF8;
        if (CanSkipDiscardedRowValidation(effective))
        {
            return;
        }

        if (Utf8SpanParser.IsUtf8Encoding(effective) &&
            rowData.IsSingleSegment &&
            System.Text.Unicode.Utf8.IsValid(rowData.FirstSpan))
        {
            return;
        }

        if (rowData.IsSingleSegment)
        {
            _ = effective.GetCharCount(rowData.FirstSpan);
            return;
        }

        int byteCount = checked((int)rowData.Length);
        byte[]? rented = byteCount > 256 ? ArrayPool<byte>.Shared.Rent(byteCount) : null;
        try
        {
            Span<byte> scratch = rented is not null ? rented.AsSpan(0, byteCount) : stackalloc byte[byteCount];
            rowData.CopyTo(scratch);
            _ = effective.GetCharCount(scratch);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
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
                    if (remainingSkipRows > 0)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        if (TrackSourceLineNumbers)
                        {
                            bool endedWithCr = PreviousRecordEndedWithCr;
                            sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                            PreviousRecordEndedWithCr = endedWithCr;
                        }

                        remainingSkipRows--;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        if (TrackSourceLineNumbers)
                        {
                            bool endedWithCr = PreviousRecordEndedWithCr;
                            sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                            PreviousRecordEndedWithCr = endedWithCr;
                        }

                        PendingHeaderRow = false;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    int rowStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;
                    if (TrackSourceLineNumbers)
                    {
                        bool endedWithCr = PreviousRecordEndedWithCr;
                        sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                        PreviousRecordEndedWithCr = endedWithCr;
                    }

                    PendingHeaderRow = false;
                    currentRowData = rowData;
                    currentRecordNumber = 0;
                    currentSourceLineNumber = rowStartLine;
                    HasCurrent = true;
                    bufferedData = unreadBuffer;
                    hasMore = true;
                    return true;
                }

                FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                recordCount++;

                int recordStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;
                if (TrackSourceLineNumbers)
                {
                    bool endedWithCr = PreviousRecordEndedWithCr;
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                    PreviousRecordEndedWithCr = endedWithCr;
                }

                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = recordStartLine;
                HasCurrent = true;
                bufferedData = unreadBuffer;
                hasMore = true;
                return true;
            }

            if (BufferedIsCompleted && unreadBuffer.Length > 0 && remainingSkipRows <= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (PendingHeaderRow)
                {
                    ReadOnlySequence<byte> partialHeader = unreadBuffer;
                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(partialHeader);
                        PendingHeaderRow = false;
                        unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                        bufferedData = unreadBuffer;
                    }
                    else
                    {
                        PendingHeaderRow = false;
                        unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                        currentRowData = partialHeader;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = TrackSourceLineNumbers ? sourceLineNumber : 0;
                        HasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }
                }
                else
                {
                    FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                    FixedWidth.ThrowInvalidPipeRecordLength(
                        recordLength,
                        unreadBuffer.Length,
                        recordCount < int.MaxValue ? recordCount + 1 : int.MaxValue,
                        sourceLineNumber,
                        TrackSourceLineNumbers);
                }
            }
        }
        else
        {
            while (FixedWidth.TryReadPipeLineRecord(ref unreadBuffer, BufferedIsCompleted, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rowStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;

                if (remainingSkipRows > 0)
                {
                    ValidateDiscardedRowIfNeeded(rowData);
                    remainingSkipRows--;
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (PendingHeaderRow)
                {
                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        PendingHeaderRow = false;
                        if (TrackSourceLineNumbers)
                        {
                            sourceLineNumber++;
                        }

                        bufferedData = unreadBuffer;
                        continue;
                    }

                    PendingHeaderRow = false;
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    currentRowData = rowData;
                    currentRecordNumber = 0;
                    currentSourceLineNumber = rowStartLine;
                    HasCurrent = true;
                    bufferedData = unreadBuffer;
                    hasMore = true;
                    return true;
                }

                if (rowData.Length == 0 && options.SkipEmptyLines)
                {
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (options.CommentCharacter is { } commentChar &&
                    StartsWithComment(rowData, commentChar))
                {
                    ValidateDiscardedRowIfNeeded(rowData);
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                recordCount++;
                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = rowStartLine;
                HasCurrent = true;
                bufferedData = unreadBuffer;

                if (TrackSourceLineNumbers)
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

        if (!BufferedIsCompleted)
        {
            ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length);
            hasMore = false;
            return false;
        }

        ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length, markCompleted: true);
        Completed = true;
        hasMore = false;
        return true;
    }

    internal FixedWidthPipeRow CreateBorrowedCurrentRow(ref byte[]? rentedBuffer)
    {
        if (BufferedIsTrustedMemory)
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
        bool switchedToUtf8Bom = Utf8BomDetected && !ConfiguredHasUtf8Preamble;
        if (switchedToUtf8Bom)
        {
            return commentChar == '\uFFFD'
                ? StartsWithUtf8ReplacementChar(rowData)
                : new FixedWidthLineScanner().StartsWithComment(rowData, commentChar);
        }

        if (auxState is not { CommentPrefix: { } prefix } state)
        {
            return (stateFlags & FLAG_UTF8_REPLACEMENT_FALLBACK) != 0 && commentChar == '\uFFFD'
                ? StartsWithUtf8ReplacementChar(rowData)
                : new FixedWidthLineScanner().StartsWithComment(rowData, commentChar);
        }

        if (prefix.Length > 0 && rowData.Length >= prefix.Length)
        {
            int prefixLength = prefix.Length;
            byte[]? rentedPrefix = prefixLength > 64 ? ArrayPool<byte>.Shared.Rent(prefixLength) : null;
            try
            {
                Span<byte> head = rentedPrefix is not null
                    ? rentedPrefix.AsSpan(0, prefixLength)
                    : stackalloc byte[prefixLength];
                rowData.Slice(0, prefixLength).CopyTo(head);
                if (head.SequenceEqual(prefix))
                {
                    return true;
                }
            }
            finally
            {
                if (rentedPrefix is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedPrefix);
                }
            }
        }

        if (!state.DecodeCommentFallback || state.Encoding is null || rowData.IsEmpty)
        {
            return false;
        }

        Decoder decoder = state.CommentDecoder ??= state.Encoding.GetDecoder();
        int maxChars = state.CommentMaxCharsPerChunk;
        if (maxChars <= 0)
        {
            maxChars = state.Encoding.GetMaxCharCount(16);
            state.CommentMaxCharsPerChunk = maxChars;
        }

        decoder.Reset();
        return DecodeStartsWithComment(rowData, decoder, maxChars, commentChar);
    }

    private static bool StartsWithUtf8ReplacementChar(ReadOnlySequence<byte> rowData)
    {
        if (rowData.IsEmpty)
        {
            return false;
        }

        ReadOnlySpan<byte> first = rowData.FirstSpan;
        if (!first.IsEmpty && first[0] < 0x80)
        {
            return false;
        }

        int headLength = (int)Math.Min(rowData.Length, 4);
        Span<byte> head = stackalloc byte[4];
        rowData.Slice(0, headLength).CopyTo(head);
        OperationStatus status = Rune.DecodeFromUtf8(head[..headLength], out Rune rune, out _);
        return status != OperationStatus.Done || rune.Value == '\uFFFD';
    }

    private static bool DecodeStartsWithComment(ReadOnlySequence<byte> rowData, Decoder decoder, int maxChars, char commentChar)
    {
        char[]? rentedChars = maxChars > 64 ? ArrayPool<char>.Shared.Rent(maxChars) : null;
        try
        {
            Span<char> decoded = rentedChars is not null ? rentedChars.AsSpan() : stackalloc char[64];
            Span<byte> chunk = stackalloc byte[16];
            long remaining = rowData.Length;
            SequencePosition position = rowData.Start;

            while (remaining > 0)
            {
                int sliceLength = (int)Math.Min(remaining, 16);
                rowData.Slice(position, sliceLength).CopyTo(chunk);
                position = rowData.GetPosition(sliceLength, position);
                remaining -= sliceLength;

                int charCount = decoder.GetChars(chunk[..sliceLength], decoded, flush: remaining == 0);
                if (charCount > 0)
                {
                    return decoded[0] == commentChar;
                }
            }

            return false;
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
        HasCurrent = false;
        currentRowData = default;
        return header;
    }

    private FixedWidthPipeRow CreateBorrowedCurrentRowCore(ref byte[]? rentedBuffer)
    {
        if (currentRowData.IsEmpty)
        {
            return new FixedWidthPipeRow(ReadOnlyMemory<byte>.Empty, currentRecordNumber, currentSourceLineNumber, options);
        }

        if (BufferedIsTrustedMemory && currentRowData.IsSingleSegment)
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

    private void AcquireActiveLifecycleOrThrow()
    {
        int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
        if (prevLifecycle == STATE_DISPOSED)
        {
            throw new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader));
        }

        if (prevLifecycle != STATE_IDLE)
        {
            throw new NotSupportedException($"Cannot access {nameof(FixedWidthPipeSequenceReader)} while another operation is in progress.");
        }
    }

    private struct CreateRowScope(FixedWidthPipeSequenceReader owner, byte[]? rentedBuffer) : IAsyncStateMachine
    {
        public byte[]? RentedBuffer = rentedBuffer;
        public FixedWidthPipeRow Result;

        public void MoveNext()
        {
            owner.AcquireActiveLifecycleOrThrow();
            try
            {
                Result = owner.CreateBorrowedCurrentRowCore(ref RentedBuffer);
            }
            finally
            {
                Volatile.Write(ref owner.lifecycleState, STATE_IDLE);
            }
        }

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
        int prevLifecycle = TryTransitionToDisposed(ref lifecycleState);
        if (prevLifecycle == STATE_DISPOSED)
        {
            if (auxState is { AbandonedPendingRead: not null } or { HasUnadvancedRead: true } || PipeAbandonedReadRegistry.HasActiveReads(reader))
            {
                var redrainScope = new RedrainDisposedScope(this);
                var redrainBuilder = AsyncValueTaskMethodBuilder.Create();
                redrainBuilder.Start(ref redrainScope);
                return redrainScope.Result;
            }

            return default;
        }

        if (prevLifecycle is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
        {
            return ValueTask.FromException(
                new NotSupportedException($"Cannot dispose {nameof(FixedWidthPipeSequenceReader)} while MoveNextAsync is still in progress."));
        }

        Completed = true;
        RetainedTrustedTail = false;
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

    private static int TryTransitionToDisposed(ref int lifecycleState)
    {
        while (true)
        {
            int state = Volatile.Read(ref lifecycleState);
            if (state is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
            {
                return state;
            }

            if (Interlocked.CompareExchange(ref lifecycleState, STATE_DISPOSED, state) == state)
            {
                return state;
            }
        }
    }

    private ValueTask DisposeCore()
    {
        try
        {
            DrainAbandonedPendingReadIfCompleted();
            if (auxState is not null)
            {
                auxState.BomStartPosition = default;
                auxState.BomResumePosition = default;
            }
            ExceptionDispatchInfo? releaseFailure = null;
            Task? pendingUnadvancedRelease = null;
            if (HasBufferedRead)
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
            else if (auxState is { HasUnadvancedRead: true } unadvanced)
            {
                SequencePosition consumed = unadvanced.UnadvancedConsumed;
                bool wasCompleted = unadvanced.UnadvancedWasCompleted;
                unadvanced.HasUnadvancedRead = false;
                unadvanced.UnadvancedConsumed = default;
                unadvanced.UnadvancedExamined = default;
                unadvanced.UnadvancedWasCompleted = false;
                if (!PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted, out Exception? releaseError, unadvanced, out pendingUnadvancedRelease))
                {
                    unadvanced.RestoreUnadvancedRead(consumed, consumed, wasCompleted);
                    if (!SuppressCleanupFailure && releaseError is not null)
                    {
                        releaseFailure = ExceptionDispatchInfo.Capture(releaseError);
                    }
                }
            }

            RetainedTrustedTail = false;
            bufferedData = default;

            _ = PipeAbandonedReadRegistry.TryPrepareForDispose(reader, auxState?.AbandonedPendingRead, out Task? activeDrainTask);
            if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, activeDrainTask) is { } combinedDrainTask)
            {
                return DisposeAfterActiveDrainAsync(this, combinedDrainTask, releaseFailure);
            }

            PipeCompleted = true;
            ValueTask completeTask;
            try
            {
                completeTask = reader.CompleteAsync();
            }
            catch (Exception completeEx) when (completeEx is not StackOverflowException)
            {
                DrainAbandonedPendingReadIfCompleted();
                ExceptionDispatchInfo? failureToRethrow = SuppressCleanupFailure
                    ? null
                    : ExceptionDispatchInfo.Capture(completeEx);
                if (!PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, auxState?.AbandonedPendingRead, out Task? faultedDrainTask))
                {
                    return WaitPostCompleteDrainAndRethrowAsync(
                        this,
                        faultedDrainTask!,
                        failureToRethrow);
                }

                if (SuppressCleanupFailure)
                {
                    return default;
                }

                throw;
            }

            if (completeTask.IsCompletedSuccessfully)
            {
                try
                {
                    completeTask.GetAwaiter().GetResult();
                }
                finally
                {
                    DrainAbandonedPendingReadIfCompleted();
                }

                ExceptionDispatchInfo? releaseFailureToThrow = SuppressCleanupFailure ? null : releaseFailure;
                if (!PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, auxState?.AbandonedPendingRead, out Task? syncDrainTask))
                {
                    return WaitPostCompleteDrainAndRethrowAsync(this, syncDrainTask!, releaseFailureToThrow);
                }

                releaseFailureToThrow?.Throw();
                return default;
            }

            return DisposeSlowAsync(this, completeTask, releaseFailure);
        }
        catch (OperationCanceledException oce)
        {
            if (SuppressCleanupFailure)
            {
                return default;
            }

            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.SetException(oce);
            return builder.Task;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (SuppressCleanupFailure)
            {
                return default;
            }

            return ValueTask.FromException(ex);
        }
        finally
        {
            RetainedTrustedTail = false;
            bufferedData = default;
        }
    }

    private static async ValueTask DisposeAfterActiveDrainAsync(
        FixedWidthPipeSequenceReader owner,
        Task activeDrainTask,
        ExceptionDispatchInfo? releaseFailure)
    {
        try
        {
            Task? pendingDrain = activeDrainTask;
            while (pendingDrain is not null)
            {
                await pendingDrain.ConfigureAwait(false);
                if (PipeAbandonedReadRegistry.TryPrepareForDispose(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
        {
            _ = ex;
        }
        finally
        {
            _ = PipeAbandonedReadRegistry.TryPrepareForDispose(owner.reader, owner.auxState?.AbandonedPendingRead, out _);
            owner.PipeCompleted = true;
            try
            {
                await owner.reader.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
            {
                // Preserve the primary read or setup failure when cleanup also faults.
            }
            finally
            {
                await WaitForPostCompleteAbandonedDrainAsync(owner).ConfigureAwait(false);
            }
        }

        if (!owner.SuppressCleanupFailure)
        {
            releaseFailure?.Throw();
        }
    }

    private static async ValueTask DisposeSlowAsync(
        FixedWidthPipeSequenceReader owner,
        ValueTask completeTask,
        ExceptionDispatchInfo? releaseFailure)
    {
        try
        {
            await completeTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
        {
            // Preserve the primary read or setup failure when cleanup also faults.
        }
        finally
        {
            await WaitForPostCompleteAbandonedDrainAsync(owner).ConfigureAwait(false);
        }

        if (!owner.SuppressCleanupFailure)
        {
            releaseFailure?.Throw();
        }
    }

    private static async ValueTask WaitForPostCompleteAbandonedDrainAsync(FixedWidthPipeSequenceReader owner)
    {
        try
        {
            owner.DrainAbandonedPendingReadIfCompleted();
            if (!PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.auxState?.AbandonedPendingRead, out Task? pendingDrain))
            {
                while (pendingDrain is not null)
                {
                    await pendingDrain.ConfigureAwait(false);
                    if (PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            owner.DrainAbandonedPendingReadIfCompleted();
        }
    }

    private static async ValueTask WaitPostCompleteDrainAndRethrowAsync(
        FixedWidthPipeSequenceReader owner,
        Task activeDrainTask,
        ExceptionDispatchInfo? capturedFailure)
    {
        try
        {
            Task? pendingDrain = activeDrainTask;
            while (pendingDrain is not null)
            {
                await pendingDrain.ConfigureAwait(false);
                if (PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
                {
                    break;
                }
            }
        }
        finally
        {
            owner.DrainAbandonedPendingReadIfCompleted();
        }

        capturedFailure?.Throw();
    }

    private ValueTask RedrainOnRepeatDisposeCore()
    {
        DrainAbandonedPendingReadIfCompleted();
        ExceptionDispatchInfo? releaseFailure = null;
        Task? pendingUnadvancedRelease = null;
        if (!PipeCompleted && auxState is { HasUnadvancedRead: true } repeatUnadvanced)
        {
            SequencePosition consumed = repeatUnadvanced.UnadvancedConsumed;
            bool wasCompleted = repeatUnadvanced.UnadvancedWasCompleted;
            repeatUnadvanced.HasUnadvancedRead = false;
            repeatUnadvanced.UnadvancedConsumed = default;
            repeatUnadvanced.UnadvancedExamined = default;
            repeatUnadvanced.UnadvancedWasCompleted = false;
            if (!PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted, out Exception? releaseError, repeatUnadvanced, out pendingUnadvancedRelease))
            {
                repeatUnadvanced.RestoreUnadvancedRead(consumed, consumed, wasCompleted);
                if (!SuppressCleanupFailure && releaseError is not null)
                {
                    releaseFailure = ExceptionDispatchInfo.Capture(releaseError);
                }
            }
        }

        _ = PipeAbandonedReadRegistry.TryPrepareForDispose(reader, auxState?.AbandonedPendingRead, out Task? activeDrainTask);
        if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, activeDrainTask) is { } combinedDrainTask)
        {
            return WaitForActiveDrainAsync(this, combinedDrainTask, releaseFailure);
        }

        if (releaseFailure is not null)
        {
            if (releaseFailure.SourceException is OperationCanceledException oce)
            {
                var cancelBuilder = AsyncValueTaskMethodBuilder.Create();
                cancelBuilder.SetException(oce);
                return cancelBuilder.Task;
            }

            return ValueTask.FromException(releaseFailure.SourceException);
        }

        return default;
    }

    private static async ValueTask WaitForActiveDrainAsync(
        FixedWidthPipeSequenceReader owner,
        Task activeDrainTask,
        ExceptionDispatchInfo? releaseFailure = null)
    {
        try
        {
            Task? pendingDrain = activeDrainTask;
            while (pendingDrain is not null)
            {
                await pendingDrain.ConfigureAwait(false);
                if (PipeAbandonedReadRegistry.TryPrepareForDispose(owner.reader, owner.auxState?.AbandonedPendingRead, out pendingDrain))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
        {
            _ = ex;
        }

        if (!owner.SuppressCleanupFailure)
        {
            releaseFailure?.Throw();
        }
    }

    private struct DisposeScope(FixedWidthPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private struct RedrainDisposedScope(FixedWidthPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.RedrainOnRepeatDisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private ValueTask<ReadResult> ReplayUnadvancedOrReadAsync(CancellationToken cancellationToken, out bool completedWithoutRead)
    {
        if (auxState is not { HasUnadvancedRead: true } unadvanced)
        {
            completedWithoutRead = false;
            return reader.ReadAsync(cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, true);
        }

        try
        {
            return PipeAbandonedReadRegistry.ReplayUnadvancedOrReadAsync(
                reader,
                ref unadvanced.HasUnadvancedRead,
                ref unadvanced.UnadvancedConsumed,
                ref unadvanced.UnadvancedExamined,
                ref unadvanced.UnadvancedWasCompleted,
                cancellationToken,
                out completedWithoutRead,
                unadvanced);
        }
        catch
        {
            if (unadvanced.HasUnadvancedRead)
            {
                Volatile.Write(ref lastMoveNextAbortedForRetry, true);
            }

            throw;
        }
    }

    private void AdvanceOrRetainUnadvancedRead(SequencePosition consumed, SequencePosition examined)
    {
        try
        {
            reader.AdvanceTo(consumed, examined);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            Volatile.Write(ref lastMoveNextAbortedForRetry, true);
            if (PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(consumed)
                || PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(examined))
            {
                throw;
            }

            AuxState state = auxState ??= new AuxState();
            state.HasUnadvancedRead = true;
            state.UnadvancedConsumed = consumed;
            state.UnadvancedExamined = examined;
            state.UnadvancedWasCompleted = false;
            throw;
        }
    }

    private void ReleaseOrRetainUnadvancedRead(SequencePosition position)
    {
        try
        {
            reader.AdvanceTo(position, position);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            AuxState state = auxState ??= new AuxState();
            state.HasUnadvancedRead = true;
            state.UnadvancedConsumed = position;
            state.UnadvancedExamined = position;
            state.UnadvancedWasCompleted = false;
        }
    }

    private void ReleaseBufferedRead(SequencePosition consumed, long unreadBytes, bool markCompleted = false)
    {
        if (!HasBufferedRead)
        {
            return;
        }

        SequencePosition examined = bufferedData.End;
        ReadOnlySequence<byte> nextRetained = !consumed.Equals(examined)
            && BufferedIsTrustedMemory
            && consumed.GetObject() is ReadOnlySequenceSegment<byte> consumedSeg
            && examined.GetObject() is ReadOnlySequenceSegment<byte> examinedSeg
            ? new ReadOnlySequence<byte>(consumedSeg, consumed.GetInteger(), examinedSeg, examined.GetInteger())
            : default;
        bool retainTrusted = nextRetained.Start.GetObject() is not null;

        previousUnreadBytes = unreadBytes;
        HasBufferedRead = false;
        BufferedIsTrustedMemory = false;
        BufferedIsCompleted = false;
        RetainedTrustedTail = retainTrusted;
        bufferedData = nextRetained;
        try
        {
            reader.AdvanceTo(consumed, examined);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            RetainedTrustedTail = false;
            bufferedData = default;
            Volatile.Write(ref lastMoveNextAbortedForRetry, true);
            if (!markCompleted
                && (PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(consumed)
                    || PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(examined)))
            {
                throw;
            }

            AuxState state = auxState ??= new AuxState();
            state.HasUnadvancedRead = true;
            state.UnadvancedConsumed = consumed;
            state.UnadvancedExamined = examined;
            state.UnadvancedWasCompleted = markCompleted;
            throw;
        }
    }

    private bool CanUseBufferedFastPath()
    {
        if (!HasBufferedRead || !BufferedIsTrustedMemory)
        {
            return false;
        }

        bool switchedToUtf8Bom = Utf8BomDetected && !ConfiguredHasUtf8Preamble;
        if (auxState is { DecodeCommentFallback: true } && !switchedToUtf8Bom)
        {
            return false;
        }

        if (auxState is not { ValidateDiscardedRows: true })
        {
            return true;
        }

        return remainingSkipRows == 0 && (!PendingHeaderRow || CaptureHeaderRow);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref lifecycleState) == STATE_DISPOSED)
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
