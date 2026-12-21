using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser;

/// <summary>
/// Async CSV reader over a <see cref="PipeReader"/> that borrows row data directly from the pipe buffer.
/// </summary>
/// <remarks>
/// The <see cref="Current"/> row is only valid until the next <see cref="MoveNextAsync"/> call.
/// If you need an owning row object that remains valid after advancing, call <see cref="CsvPipeRow.Clone"/>
/// on rows yielded by <see cref="Csv.ReadFromPipeReaderAsync(PipeReader, CsvReadOptions?, CancellationToken)"/>
/// or copy the field values before advancing.
/// </remarks>
public sealed partial class CsvPipeSequenceReader : IAsyncDisposable, IPipePendingReadHost
{
    private const int STATE_IDLE = 0;
    private const int STATE_ACTIVE = 1;
    private const int STATE_PENDING = 2;
    private const int STATE_DISPOSED = 3;
    private const int STATE_AWAITING_GET_RESULT = 4;

    private const ushort FLAG_ENABLE_QUOTES = 1 << 0;
    private const ushort FLAG_TRACK_LINE_NUMBERS = 1 << 1;
    private const ushort FLAG_CURRENT_FROM_BATCH = 1 << 2;
    private const ushort FLAG_BOM_PROCESSED = 1 << 3;
    private const ushort FLAG_HAS_CURRENT = 1 << 4;
    private const ushort FLAG_HAS_BUFFERED_READ = 1 << 5;
    private const ushort FLAG_BUFFERED_IS_TRUSTED_MEMORY = 1 << 6;
    private const ushort FLAG_BUFFERED_IS_COMPLETED = 1 << 7;
    private const ushort FLAG_RETAINED_TRUSTED_TAIL = 1 << 8;
    private const ushort FLAG_PIPE_COMPLETED = 1 << 9;
    private const ushort FLAG_SUPPRESS_CLEANUP_FAILURE = 1 << 10;
    private const ushort FLAG_LAST_MOVE_NEXT_RETRYABLE = 1 << 11;
    private const ushort VALID_ROW_FLAGS_MASK = unchecked((ushort)~(FLAG_HAS_CURRENT | FLAG_CURRENT_FROM_BATCH));

    private sealed class AuxState : IPipeUnadvancedReadState
    {
        public PipePendingRead<CsvPipeSequenceReader>? PendingRead;
        public PipePendingRead<CsvPipeSequenceReader>? AbandonedPendingRead;
        public SequencePosition UnadvancedConsumed;
        public SequencePosition UnadvancedExamined;
        public byte[]? UntrustedRowBuffer;
        public bool HasUnadvancedRead;
        public bool UnadvancedWasCompleted;
        public bool HasDeferredResult;
        public bool DeferredResult;
        public bool DeferredFromBatch;

        public void RestoreUnadvancedRead(SequencePosition consumed, SequencePosition examined, bool wasCompleted)
        {
            HasUnadvancedRead = true;
            UnadvancedConsumed = consumed;
            UnadvancedExamined = examined;
            UnadvancedWasCompleted = wasCompleted;
        }
    }

    private readonly PipeReader reader;
    private readonly CsvReadOptions options;
    private int[] columnEndsBuffer;
    private readonly CsvRowBatchCursor? cursor;   // scan-ahead over a single-segment buffer; null when the options need the per-row path
    private AuxState? auxState;

    private ReadOnlyMemory<byte> bufferedFirstMemory;
    private ReadOnlySequence<byte> bufferedData;
    private ReadOnlySequence<byte> currentRowData;
    private CsvBatchRow currentBatchRow;
    private long totalBytesTracked;

    private int lifecycleState;
    private int windowConsumed;                   // offset into the buffered first segment the cursor has consumed
    private int remainingSkipRows;
    private int currentRowNumber;
    private int currentSourceLineNumber;
    private int rowNumber;
    private int sourceLineNumber;
    private ushort readerFlags;
    private readonly byte quote;
    private readonly byte? escape;

    private bool EnableQuotes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_ENABLE_QUOTES) != 0;
    }

    private bool TrackLineNumbers
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_TRACK_LINE_NUMBERS) != 0;
    }

    private bool CurrentFromBatch
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_CURRENT_FROM_BATCH) != 0;
        set => SetReaderFlag(FLAG_CURRENT_FROM_BATCH, value);
    }

    private bool BomProcessed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_BOM_PROCESSED) != 0;
        set => SetReaderFlag(FLAG_BOM_PROCESSED, value);
    }

    private bool HasCurrent
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_HAS_CURRENT) != 0;
        set => SetReaderFlag(FLAG_HAS_CURRENT, value);
    }

    private bool HasBufferedRead
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_HAS_BUFFERED_READ) != 0;
        set => SetReaderFlag(FLAG_HAS_BUFFERED_READ, value);
    }

    private bool BufferedIsTrustedMemory
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_BUFFERED_IS_TRUSTED_MEMORY) != 0;
        set => SetReaderFlag(FLAG_BUFFERED_IS_TRUSTED_MEMORY, value);
    }

    private bool BufferedIsCompleted
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_BUFFERED_IS_COMPLETED) != 0;
        set => SetReaderFlag(FLAG_BUFFERED_IS_COMPLETED, value);
    }

    private bool RetainedTrustedTail
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_RETAINED_TRUSTED_TAIL) != 0;
        set => SetReaderFlag(FLAG_RETAINED_TRUSTED_TAIL, value);
    }

    private bool PipeCompleted
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_PIPE_COMPLETED) != 0;
        set => SetReaderFlag(FLAG_PIPE_COMPLETED, value);
    }

    private bool SuppressCleanupFailure
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_SUPPRESS_CLEANUP_FAILURE) != 0;
        set => SetReaderFlag(FLAG_SUPPRESS_CLEANUP_FAILURE, value);
    }

    private bool LastMoveNextRetryable
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (readerFlags & FLAG_LAST_MOVE_NEXT_RETRYABLE) != 0;
        set => SetReaderFlag(FLAG_LAST_MOVE_NEXT_RETRYABLE, value);
    }

    internal bool ConsumeLastMoveNextWasRetryable()
    {
        if (!LastMoveNextRetryable)
        {
            return false;
        }

        LastMoveNextRetryable = false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetReaderFlag(ushort flag, bool value)
    {
        if (value)
        {
            readerFlags |= flag;
        }
        else
        {
            readerFlags &= (ushort)~flag;
        }
    }

    internal CsvPipeSequenceReader(PipeReader reader, CsvReadOptions options, int skipRows = 0)
    {
        this.reader = options.MaxInputSize is null
            ? CoalescingStreamPipeReader.TryWrap(reader, 24 * 1024) ?? reader
            : reader;
        this.options = options;
        quote = (byte)options.Quote;
        escape = options.EscapeCharacter is { } escapeChar ? (byte)escapeChar : null;
        if (options.EnableQuotedFields)
        {
            readerFlags |= FLAG_ENABLE_QUOTES;
        }

        if (options.TrackSourceLineNumbers)
        {
            readerFlags |= FLAG_TRACK_LINE_NUMBERS;
        }

        remainingSkipRows = skipRows;
        sourceLineNumber = 1;
        cursor = CsvRowBatchCursor.TryCreate(options);
        columnEndsBuffer = ArrayPool<int>.Shared.Rent(CsvRowBatchScanner.MinEndsCapacity(options.MaxColumnCount));
    }

    /// <summary>The current row; valid until the next <see cref="MoveNextAsync"/> call.</summary>
    public CsvPipeSequenceRow Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ThrowIfDisposed();
            if (!HasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            if (!BufferedIsTrustedMemory)
            {
                return GetUntrustedCurrentRow();
            }

            if (CurrentFromBatch)
            {
                // Batch rows point into the cursor's ends buffer; slice lazily only when Current is accessed.
                var row = currentBatchRow;
                return new CsvPipeSequenceRow(
                    bufferedData.Slice(cursor!.WindowBase + row.RowStart, row.Length),
                    cursor!.EndsOf(row),
                    row.ColumnCount,
                    currentRowNumber,
                    currentSourceLineNumber,
                    options.TrimFields,
                    quote,
                    escape,
                    baseOffset: row.RowStart,
                    parserOptions: options);
            }

            return new CsvPipeSequenceRow(
                currentRowData,
                columnEndsBuffer.AsSpan(0, currentBatchRow.ColumnCount + 1),
                currentBatchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                quote,
                escape,
                baseOffset: 0,
                parserOptions: options);
        }
    }

    /// <summary>
    /// Advances to the next row, reading from the underlying <see cref="PipeReader"/> as needed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
        if (prevLifecycle == STATE_DISPOSED)
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(CsvPipeSequenceReader)));

        if (prevLifecycle != STATE_IDLE)
            return ValueTask.FromException<bool>(
                new NotSupportedException($"Concurrent MoveNextAsync calls on {nameof(CsvPipeSequenceReader)} are not supported."));

        if (LastMoveNextRetryable)
        {
            LastMoveNextRetryable = false;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            readerFlags &= VALID_ROW_FLAGS_MASK;
            Volatile.Write(ref lifecycleState, STATE_IDLE);
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        if (SuppressCleanupFailure)
        {
            SuppressCleanupFailure = false;
        }

        if (auxState is { HasDeferredResult: true } cold)
        {
            cold.HasDeferredResult = false;
            bool result = cold.DeferredResult;
            readerFlags &= VALID_ROW_FLAGS_MASK;
            HasCurrent = result;
            CurrentFromBatch = result && cold.DeferredFromBatch;
            cold.DeferredFromBatch = false;
            Volatile.Write(ref lifecycleState, STATE_IDLE);
            return ValueTask.FromResult(result);
        }

        if (cursor is not null)
        {
            while (cursor.TryTake(out var batchRow))
            {
                if ((options.MaxRowSize is { } maxRowSize && batchRow.Length > maxRowSize) ||
                    rowNumber >= options.MaxRowCount)
                {
                    readerFlags &= VALID_ROW_FLAGS_MASK;
                    return MoveNextFastLimitExceeded(batchRow);
                }

                if (EmitBatchRowFast(batchRow))
                {
                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                    return ValueTask.FromResult(true);
                }
            }
        }

        // No buffered row was available: invalidate the previous row before entering the slow path.
        readerFlags &= VALID_ROW_FLAGS_MASK;
        return MoveNextSlow(cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> MoveNextFastLimitExceeded(CsvBatchRow batchRow)
    {
        try
        {
            _ = EmitBatchRow(batchRow);
            return ValueTask.FromResult(false);
        }
        catch (CsvException ex)
        {
            SuppressCleanupFailure = true;
            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            Volatile.Write(ref lifecycleState, STATE_IDLE);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EmitBatchRowFast(CsvBatchRow batchRow)
    {
        rowNumber++;
        if (remainingSkipRows > 0)
        {
            remainingSkipRows--;
            return false;
        }

        currentBatchRow = batchRow;
        currentRowNumber = rowNumber;
        currentSourceLineNumber = TrackLineNumbers ? batchRow.SourceLine : rowNumber;
        readerFlags = (ushort)(readerFlags | FLAG_CURRENT_FROM_BATCH | FLAG_HAS_CURRENT);
        return true;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref lifecycleState) == STATE_DISPOSED)
        {
            throw new ObjectDisposedException(nameof(CsvPipeSequenceReader));
        }
    }
}
