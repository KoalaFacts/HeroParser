using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed partial class FixedWidthPipeSequenceReader : IAsyncDisposable, IPipePendingReadHost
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

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref lifecycleState) == STATE_DISPOSED)
        {
            throw new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader));
        }
    }
}
