using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser;

public static partial class Csv
{
    /// <summary>
    /// Creates a borrowed CSV reader over a <see cref="PipeReader"/> without copying each row.
    /// </summary>
    /// <param name="reader">The pipe reader to read from.</param>
    /// <param name="options">Optional parser options.</param>
    /// <returns>
    /// A reader whose <see cref="CsvPipeSequenceReader.Current"/> row is backed by the underlying
    /// <see cref="ReadOnlySequence{T}"/> and is only valid until the next <c>MoveNextAsync</c> call.
    /// </returns>
    public static CsvPipeSequenceReader CreatePipeSequenceReader(
        PipeReader reader,
        CsvReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= CsvReadOptions.Default;
        options.Validate();
        return new CsvPipeSequenceReader(reader, options);
    }

    internal static bool TryProcessUtf8Bom(ref ReadOnlySequence<byte> buffer, bool isCompleted, ref bool bomProcessed)
    {
        if (bomProcessed)
        {
            return true;
        }

        if (buffer.Length < 3)
        {
            // A live pipe need not wait for three bytes if the available prefix
            // already rules out a BOM. Only EF and EF BB remain ambiguous.
            if (!buffer.IsEmpty)
            {
                var probe = new SequenceReader<byte>(buffer);
                if (probe.TryRead(out byte firstByte) &&
                    (firstByte != 0xEF || (probe.TryPeek(out byte secondByte) && secondByte != 0xBB)))
                {
                    bomProcessed = true;
                    return true;
                }
            }

            if (!isCompleted)
            {
                return false;
            }

            bomProcessed = true;
            return true;
        }

        Span<byte> prefix = stackalloc byte[3];
        buffer.Slice(0, 3).CopyTo(prefix);
        if (prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF)
        {
            buffer = buffer.Slice(3);
        }

        bomProcessed = true;
        return true;
    }

    internal static int CountNewlines(ReadOnlySequence<byte> sequence)
    {
        int count = 0;
        bool previousWasCr = false;

        foreach (var segment in sequence)
        {
            var span = segment.Span;
            if (span.IsEmpty)
            {
                // Empty sequence segments must not break a CRLF pair between non-empty segments.
                continue;
            }

            int start = 0;

            if (previousWasCr)
            {
                if (!span.IsEmpty && span[0] == (byte)'\n')
                {
                    start = 1;
                }

                previousWasCr = false;
            }

            for (int i = start; i < span.Length; i++)
            {
                if (span[i] == (byte)'\n')
                {
                    count++;
                }
                else if (span[i] == (byte)'\r')
                {
                    count++;
                    if (i + 1 < span.Length && span[i + 1] == (byte)'\n')
                    {
                        i++;
                    }
                    else if (i + 1 == span.Length)
                    {
                        previousWasCr = true;
                    }
                }
            }
        }

        return count;
    }

    internal static bool IsLineTerminated(ReadOnlySpan<byte> span, int consumed)
    {
        if ((uint)(consumed - 1) >= (uint)span.Length)
        {
            return false;
        }

        byte last = span[consumed - 1];
        return last is (byte)'\n' or (byte)'\r';
    }

    internal static int ParsePipeSequenceRow(
        ReadOnlySequence<byte> rowData,
        CsvReadOptions options,
        int rowNumber,
        byte quote,
        byte? escape,
        Span<int> columnEnds)
    {
        if (rowData.IsEmpty)
        {
            return 0;
        }

        if (rowData.IsSingleSegment)
        {
            var parseResult = new CsvRowParser(options).ParseRow<byte, NoTrackLineNumbers>(
                rowData.FirstSpan,
                columnEnds);

            return parseResult.ColumnCount;
        }

        const byte space = (byte)' ';
        const byte tab = (byte)'\t';
        byte delimiter = (byte)options.Delimiter;
        bool enableQuotes = options.EnableQuotedFields;

        if (options.CommentCharacter is { } commentChar)
        {
            var commentReader = new SequenceReader<byte>(rowData);
            while (commentReader.TryRead(out byte value))
            {
                if (value == (byte)commentChar)
                {
                    return 0;
                }

                if (value != space && value != tab)
                {
                    break;
                }
            }
        }

        columnEnds[0] = -1;

        var reader = new SequenceReader<byte>(rowData);
        int columnCount = 0;
        int currentStart = 0;
        bool inQuotes = false;
        int quoteStartPosition = -1;

        while (reader.TryRead(out byte current))
        {
            int index = checked((int)(reader.Consumed - 1));

            if (escape.HasValue && current == escape.Value && reader.Remaining > 0)
            {
                reader.Advance(1);
                continue;
            }

            if (enableQuotes && current == quote)
            {
                if (inQuotes && reader.TryPeek(out byte next) && next == quote)
                {
                    reader.Advance(1);
                    continue;
                }

                if (!inQuotes)
                {
                    quoteStartPosition = index;
                }

                inQuotes = !inQuotes;
                continue;
            }

            if (enableQuotes && inQuotes && !options.AllowNewlinesInsideQuotes &&
                (current == (byte)'\r' || current == (byte)'\n'))
            {
                throw new CsvException(
                    CsvErrorCode.ParseError,
                    "Newlines inside quoted fields are disabled. Enable AllowNewlinesInsideQuotes to parse them.");
            }

            if (enableQuotes && inQuotes)
            {
                continue;
            }

            if (current == delimiter)
            {
                AppendPipeColumn(index, ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
            }
        }

        if (enableQuotes && inQuotes)
        {
            throw CsvException.UnterminatedQuote(
                "Unterminated quoted field detected while parsing CSV data.",
                rowNumber,
                quoteStartPosition);
        }

        AppendFinalPipeColumn(checked((int)rowData.Length), ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
        return columnCount;
    }

    private static void AppendPipeColumn(
        int delimiterIndex,
        ref int columnCount,
        ref int currentStart,
        Span<int> columnEnds,
        int maxColumns,
        int? maxFieldLength)
    {
        if (columnCount + 1 > maxColumns)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumns,
                $"Row has more than {maxColumns} columns");
        }

        int fieldLength = delimiterIndex - currentStart;
        if (maxFieldLength.HasValue && fieldLength > maxFieldLength.Value)
        {
            throw new CsvException(
                CsvErrorCode.ParseError,
                $"Field length {fieldLength} exceeds maximum allowed length of {maxFieldLength.Value}");
        }

        columnEnds[columnCount + 1] = delimiterIndex;
        columnCount++;
        currentStart = delimiterIndex + 1;
    }

    private static void AppendFinalPipeColumn(
        int rowLength,
        ref int columnCount,
        ref int currentStart,
        Span<int> columnEnds,
        int maxColumns,
        int? maxFieldLength)
    {
        if (columnCount + 1 > maxColumns)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumns,
                $"Row has more than {maxColumns} columns");
        }

        int fieldLength = rowLength - currentStart;
        if (maxFieldLength.HasValue && fieldLength > maxFieldLength.Value)
        {
            throw new CsvException(
                CsvErrorCode.ParseError,
                $"Field length {fieldLength} exceeds maximum allowed length of {maxFieldLength.Value}");
        }

        columnEnds[columnCount + 1] = rowLength;
        columnCount++;
    }
}

/// <summary>
/// Async CSV reader over a <see cref="PipeReader"/> that borrows row data directly from the pipe buffer.
/// </summary>
/// <remarks>
/// The <see cref="Current"/> row is only valid until the next <see cref="MoveNextAsync"/> call.
/// If you need an owning row object that remains valid after advancing, call <see cref="CsvPipeRow.Clone"/>
/// on rows yielded by <see cref="Csv.ReadFromPipeReaderAsync(PipeReader, CsvReadOptions?, CancellationToken)"/>
/// or copy the field values before advancing.
/// </remarks>
public sealed class CsvPipeSequenceReader : IAsyncDisposable, IPipePendingReadHost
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
        this.reader = reader;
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
        columnEndsBuffer = cursor is not null
            ? cursor.ScratchEnds
            : ArrayPool<int>.Shared.Rent(CsvRowBatchScanner.MinEndsCapacity(options.MaxColumnCount));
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
                    new ReadOnlySequence<byte>(bufferedFirstMemory.Slice(cursor!.WindowBase + row.RowStart, row.Length)),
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

        // Invalidate the borrowed row at the start of every advance attempt,
        // including a call with an already-canceled token.
        HasCurrent = false;
        CurrentFromBatch = false;
        if (LastMoveNextRetryable)
        {
            LastMoveNextRetryable = false;
        }

        if (cancellationToken.IsCancellationRequested)
        {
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
                    return MoveNextFastLimitExceeded(batchRow);
                }

                if (EmitBatchRowFast(batchRow))
                {
                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                    return ValueTask.FromResult(true);
                }
            }
        }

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

        CurrentFromBatch = true;
        currentBatchRow = batchRow;
        currentRowNumber = rowNumber;
        currentSourceLineNumber = TrackLineNumbers ? batchRow.SourceLine : rowNumber;
        HasCurrent = true;
        return true;
    }

    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken)
    {
        bool handedOffToPending = false;
        try
        {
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

                        throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                    }

                    ValueTask<ReadResult> readTask = ReplayUnadvancedOrReadAsync(cancellationToken, out bool completedWithoutRead);
                    if (completedWithoutRead)
                    {
                        return ValueTask.FromResult(false);
                    }
                    if (!readTask.IsCompleted)
                    {
                        AuxState state = auxState ??= new AuxState();
                        PipePendingRead<CsvPipeSequenceReader> pending = state.PendingRead is { CanReuse: true } reusable
                            ? reusable
                            : (state.PendingRead = new PipePendingRead<CsvPipeSequenceReader>(this));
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

                if (TryProcessBuffered(out bool hasRow))
                {
                    return ValueTask.FromResult(hasRow);
                }
            }
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            if (ex is CsvException or IOException)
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

    private struct MoveNextSlowScope(CsvPipeSequenceReader owner, CancellationToken cancellationToken) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSlowCore(cancellationToken);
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
        bufferedFirstMemory = default;

        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel this read even when the caller's token is not canceled.
            // Leave buffered bytes both unconsumed and unexamined. Otherwise a caller
            // that catches cancellation cannot resume until the writer appends more data.
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        long totalSeen = 0;
        if (options.MaxInputSize is { } maxInputSize)
        {
            totalSeen = totalBytesTracked + result.Buffer.Length;
            if (totalSeen > maxInputSize)
            {
                ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
                options.ValidateInputSize(totalSeen);
            }
        }

        ReadOnlySequence<byte> readBuffer = result.Buffer;

        bool bomHandled = BomProcessed;
        if (!Csv.TryProcessUtf8Bom(ref readBuffer, result.IsCompleted, ref bomHandled))
        {
            AdvanceOrRetainUnadvancedRead(readBuffer.Start, readBuffer.End);
            return;
        }

        BomProcessed = bomHandled;
        if (options.MaxInputSize.HasValue)
        {
            totalBytesTracked = totalSeen;
        }

        bool isTrusted = new PipeBufferWindow(readBuffer).IsTrustedMemory(prevTrusted);
        BufferedIsTrustedMemory = isTrusted;
        bufferedData = readBuffer;
        bufferedFirstMemory = isTrusted && readBuffer.IsSingleSegment ? readBuffer.First : default;
        BufferedIsCompleted = result.IsCompleted;
        HasBufferedRead = true;
    }

    private bool TryProcessBuffered(out bool hasRow)
    {
        while (true)
        {
            ReadOnlySequence<byte> buffer = bufferedData;

            if (buffer.IsSingleSegment)
            {
                if (cursor is not null)
                {
                    // Scan-ahead: hand out the pending batch first, then advance the cursor over the
                    // buffered segment. The buffer is never re-sliced while batch rows are pending.
                    if (cursor.TryTake(out var batchRow))
                    {
                        if (EmitBatchRow(batchRow))
                        {
                            hasRow = true;
                            return true;
                        }

                        continue;
                    }

                    ReadOnlySpan<byte> window = buffer.FirstSpan;
                    switch (cursor.Advance(window, ref windowConsumed, window.Length, BufferedIsCompleted, ref sourceLineNumber))
                    {
                        case CsvBatchStep.Continue:
                            continue;

                        case CsvBatchStep.RefillNeeded:
                            // A partial row (or nothing) remains: give the consumed prefix back to the pipe and
                            // read more; the partial row is re-scanned from its start with the next buffer.
                            int unconsumedLength = window.Length - windowConsumed;
                            if (cursor.RewoundTrailingCr)
                            {
                                unconsumedLength--;
                            }

                            Csv.EnsureRowSize(unconsumedLength, options.MaxRowSize);
                            SequencePosition consumedPosition = buffer.GetPosition(windowConsumed);
                            windowConsumed = 0;
                            ReleaseBufferedRead(consumedPosition);
                            hasRow = false;
                            return false;

                        case CsvBatchStep.EndOfInput:
                            windowConsumed = 0;
                            ReleaseBufferedRead(buffer.End);
                            hasRow = false;
                            return true;

                        case CsvBatchStep.ParsePerRow:
                        default:
                            // The per-row parser below takes the row at the current offset.
                            buffer = buffer.Slice(windowConsumed);
                            bufferedData = buffer;
                            if (BufferedIsTrustedMemory)
                            {
                                bufferedFirstMemory = bufferedFirstMemory[windowConsumed..];
                            }

                            windowConsumed = 0;
                            break;
                    }
                }

                ReadOnlySpan<byte> span = buffer.FirstSpan;
                if (span.IsEmpty)
                {
                    bool isCompleted = BufferedIsCompleted;
                    ReleaseBufferedRead(buffer.Start);
                    if (!isCompleted)
                    {
                        hasRow = false;
                        return false;
                    }

                    hasRow = false;
                    return true;
                }

                int rowSourceLineNumber = TrackLineNumbers ? sourceLineNumber : 0;
                CsvRowParseResult parseResult;
                try
                {
                    var rowParser = new CsvRowParser(options);
                    parseResult = TrackLineNumbers
                        ? rowParser.ParseRow<byte, TrackLineNumbers>(span, columnEndsBuffer)
                        : rowParser.ParseRow<byte, NoTrackLineNumbers>(span, columnEndsBuffer);
                }
                catch (CsvException ex) when (!BufferedIsCompleted && ex.QuoteStartPosition.HasValue)
                {
                    Csv.EnsureRowSize(buffer.Length, options.MaxRowSize);
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                if (parseResult.CharsConsumed == 0)
                {
                    bool isCompleted = BufferedIsCompleted;
                    ReleaseBufferedRead(buffer.Start);
                    if (!isCompleted)
                    {
                        hasRow = false;
                        return false;
                    }

                    hasRow = false;
                    return true;
                }

                Csv.EnsureRowSize(parseResult.RowLength, options.MaxRowSize);
                if (options.CommentCharacter is not null &&
                    parseResult.RowLength == 0 &&
                    parseResult.CharsConsumed > 0 &&
                    !BufferedIsCompleted &&
                    !Csv.IsLineTerminated(span, parseResult.CharsConsumed))
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                if (parseResult.RowLength == span.Length && !BufferedIsCompleted)
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                // The row closed on a CR that is the buffer's last byte: its LF may arrive with the next
                // read, and closing now would turn that LF into a phantom blank line. Read more first.
                if (!BufferedIsCompleted && parseResult.CharsConsumed == span.Length && parseResult.CharsConsumed > parseResult.RowLength && span[^1] == (byte)'\r')
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                currentRowData = bufferedData.Slice(0, parseResult.RowLength);
                bufferedData = buffer.Slice(parseResult.CharsConsumed);
                if (BufferedIsTrustedMemory)
                {
                    bufferedFirstMemory = bufferedFirstMemory[parseResult.CharsConsumed..];
                }

                if (TrackLineNumbers)
                {
                    // Count the consumed record as a whole: the last data byte can be an
                    // escaped CR followed by its LF terminator (one physical CRLF).
                    sourceLineNumber += Csv.CountNewlines(buffer.Slice(0, parseResult.CharsConsumed));
                }

                if (parseResult.RowLength == 0)
                {
                    continue;
                }

                Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
                rowNumber++;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    continue;
                }

                currentBatchRow = new CsvBatchRow(0, 0, parseResult.ColumnCount, 0, 0);
                currentRowNumber = rowNumber;
                currentSourceLineNumber = TrackLineNumbers ? rowSourceLineNumber : rowNumber;
                HasCurrent = true;
                hasRow = true;
                return true;
            }

            bool pendingTerminalCr;
            while (true)
            {
                // Preserve the pre-scan view so line tracking can count the entire
                // consumed record, including the terminator, across segment boundaries.
                ReadOnlySequence<byte> rowStartBuffer = buffer;
                ReadOnlySequence<byte> rowData;
                int columnCount;
                int newlineCount;

                if (options.CommentCharacter is null)
                {
                    if (!Csv.TryReadRow(
                        ref buffer,
                        options,
                        quote,
                        escape,
                        EnableQuotes,
                        columnEndsBuffer,
                        BufferedIsCompleted,
                        out rowData,
                        out columnCount,
                        out newlineCount,
                        out pendingTerminalCr))
                    {
                        break;
                    }

                    if (TrackLineNumbers && escape.HasValue)
                    {
                        // TryReadRow skips escaped CR/LF while scanning. Count all consumed
                        // bytes together so an escaped CR plus terminating LF is counted once.
                        newlineCount = Csv.CountNewlines(rowStartBuffer.Slice(
                            0, rowStartBuffer.Length - buffer.Length));
                    }
                }
                else
                {
                    if (!Csv.TryReadRow(ref buffer, quote, escape, EnableQuotes,
                        (byte)options.CommentCharacter.Value, BufferedIsCompleted, out rowData, out pendingTerminalCr))
                    {
                        break;
                    }

                    columnCount = Csv.ParsePipeSequenceRow(
                        rowData,
                        options,
                        rowNumber < int.MaxValue ? rowNumber + 1 : int.MaxValue,
                        quote,
                        escape,
                        columnEndsBuffer);
                    // Comments and ordinary rows both count actual physical newlines,
                    // including any CRLF crossing from field data into the terminator.
                    newlineCount = TrackLineNumbers
                        ? Csv.CountNewlines(rowStartBuffer.Slice(0, rowStartBuffer.Length - buffer.Length))
                        : 0;
                }

                Csv.EnsureRowSize(rowData.Length, options.MaxRowSize);

                int rowSourceLineNumber = TrackLineNumbers ? sourceLineNumber : 0;
                if (TrackLineNumbers)
                {
                    sourceLineNumber += newlineCount;
                }

                if (columnCount == 0)
                {
                    continue;
                }

                Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
                rowNumber++;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    continue;
                }

                currentRowData = rowData;
                currentBatchRow = new CsvBatchRow(0, 0, columnCount, 0, 0);
                currentRowNumber = rowNumber;
                currentSourceLineNumber = TrackLineNumbers ? rowSourceLineNumber : rowNumber;
                HasCurrent = true;
                bufferedData = buffer;
                bufferedFirstMemory = BufferedIsTrustedMemory && buffer.IsSingleSegment ? buffer.First : default;
                hasRow = true;
                return true;
            }

            if (!BufferedIsCompleted)
            {
                long unconsumedRowBytes = pendingTerminalCr ? buffer.Length - 1 : buffer.Length;
                Csv.EnsureRowSize(unconsumedRowBytes, options.MaxRowSize);

                ReleaseBufferedRead(buffer.Start);
                hasRow = false;
                return false;
            }

            if (buffer.Length > 0)
            {
                Csv.EnsureRowSize(buffer.Length, options.MaxRowSize);

                int rowSourceLineNumber = TrackLineNumbers ? sourceLineNumber : 0;
                if (TrackLineNumbers)
                {
                    sourceLineNumber += Csv.CountNewlines(buffer);
                }

                int columnCount = Csv.ParsePipeSequenceRow(
                    buffer,
                    options,
                    rowNumber < int.MaxValue ? rowNumber + 1 : int.MaxValue,
                    quote,
                    escape,
                    columnEndsBuffer);
                if (columnCount == 0)
                {
                    ReleaseBufferedRead(buffer.End);
                    hasRow = false;
                    return true;
                }

                Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
                rowNumber++;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    ReleaseBufferedRead(buffer.End);
                    hasRow = false;
                    return true;
                }

                currentRowData = buffer;
                currentBatchRow = new CsvBatchRow(0, 0, columnCount, 0, 0);
                currentRowNumber = rowNumber;
                currentSourceLineNumber = TrackLineNumbers ? rowSourceLineNumber : rowNumber;
                HasCurrent = true;
                bufferedData = buffer.Slice(buffer.Length);
                bufferedFirstMemory = default;
                hasRow = true;
                return true;
            }

            ReleaseBufferedRead(buffer.Start);
            hasRow = false;
            return true;
        }
    }

    PipeReader IPipePendingReadHost.PipeReader => reader;
    bool IPipePendingReadHost.HasCompletedPipeReader => PipeCompleted;
    void IPipePendingReadHost.OnPendingReadAwaitingGetResult() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
    void IPipePendingReadHost.OnPendingReadCompleted() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_IDLE, STATE_AWAITING_GET_RESULT);
    void IPipePendingReadHost.OnPendingReadFaulted(Exception exception)
    {
        if (exception is CsvException or IOException)
        {
            SuppressCleanupFailure = true;
        }
    }

    void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
    {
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
        if (preserveRowResult)
        {
            AuxState cold = auxState ??= new AuxState();
            cold.HasDeferredResult = true;
            cold.DeferredResult = pendingResult;
            cold.DeferredFromBatch = CurrentFromBatch;
        }
        else if (auxState is not null)
        {
            auxState.HasDeferredResult = false;
            auxState.DeferredResult = false;
            auxState.DeferredFromBatch = false;
        }

        HasCurrent = false;
        CurrentFromBatch = false;
    }

    void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken)
        => ProcessReadResult(result, cancellationToken);

    bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow)
    {
        if (HasBufferedRead)
        {
            return TryProcessBuffered(out hasRow);
        }

        hasRow = false;
        return false;
    }

    /// <summary>
    /// Zero-copy fast path for <see cref="CsvPipeRowAsyncEnumerable"/>: when buffered batch rows are ready,
    /// constructs a <see cref="CsvPipeRow"/> that borrows the pipe's <see cref="ReadOnlyMemory{T}"/> and
    /// the cursor's <c>ends</c> array directly without copying bytes or packing headers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMoveNextBorrowedRowFast(out CsvPipeRow row, out CsvException? limitError)
    {
        if (Volatile.Read(ref lifecycleState) != STATE_DISPOSED &&
            BufferedIsTrustedMemory &&
            auxState is not { HasDeferredResult: true } &&
            cursor is not null)
        {
            HasCurrent = false;
            CurrentFromBatch = false;

            while (cursor.TryTake(out var batchRow))
            {
                if ((options.MaxRowSize is { } maxRowSize && batchRow.Length > maxRowSize) ||
                    rowNumber >= options.MaxRowCount)
                {
                    limitError = CreateBatchLimitError(batchRow.Length);
                    row = default;
                    return false;
                }

                rowNumber++;
                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    continue;
                }

                row = new CsvPipeRow(
                    bufferedFirstMemory.Slice(cursor.WindowBase + batchRow.RowStart, batchRow.Length),
                    cursor.ScratchEnds,
                    batchRow.EndsStart,
                    batchRow.RowStart,
                    batchRow.ColumnCount,
                    rowNumber,
                    TrackLineNumbers ? batchRow.SourceLine : rowNumber,
                    options.TrimFields,
                    EnableQuotes,
                    quote,
                    escape);
                limitError = null;
                return true;
            }
        }

        limitError = null;
        row = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CsvException CreateBatchLimitError(int rowLength)
    {
        try
        {
            Csv.EnsureRowSize(rowLength, options.MaxRowSize);
            Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
            rowNumber++;
            throw new InvalidOperationException("Unreachable: expected CSV limit validation failure.");
        }
        catch (CsvException ex)
        {
            return ex;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CsvPipeSequenceRow GetUntrustedCurrentRow()
    {
        var scope = new UntrustedCurrentRowScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return CreateCurrentRowFromUntrustedBuffer(scope.RowLength);
    }

    private CsvPipeSequenceRow CreateCurrentRowFromUntrustedBuffer(int rowLength)
    {
        ReadOnlySequence<byte> rowSequence = rowLength == 0
            ? ReadOnlySequence<byte>.Empty
            : new ReadOnlySequence<byte>(auxState!.UntrustedRowBuffer!, 0, rowLength);

        if (CurrentFromBatch)
        {
            var row = currentBatchRow;
            return new CsvPipeSequenceRow(
                rowSequence,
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
            rowSequence,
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

    private int CopyCurrentRowToUntrustedBuffer()
    {
        AuxState cold = auxState ??= new AuxState();
        if (CurrentFromBatch)
        {
            var row = currentBatchRow;
            int rowLength = row.Length;
            if (rowLength == 0)
            {
                return 0;
            }

            byte[] buffer = cold.UntrustedRowBuffer is { Length: var currentLen } && currentLen >= rowLength
                ? cold.UntrustedRowBuffer
                : GrowRentedBuffer(ref cold.UntrustedRowBuffer, rowLength);
            bufferedData.FirstSpan.Slice(cursor!.WindowBase + row.RowStart, rowLength).CopyTo(buffer.AsSpan(0, rowLength));
            return rowLength;
        }
        else
        {
            if (currentRowData.IsEmpty)
            {
                return 0;
            }

            int rowLength = checked((int)currentRowData.Length);
            byte[] buffer = cold.UntrustedRowBuffer is { Length: var currentLen } && currentLen >= rowLength
                ? cold.UntrustedRowBuffer
                : GrowRentedBuffer(ref cold.UntrustedRowBuffer, rowLength);
            currentRowData.CopyTo(buffer.AsSpan(0, rowLength));
            return rowLength;
        }
    }

    private struct UntrustedCurrentRowScope(CsvPipeSequenceReader owner) : IAsyncStateMachine
    {
        public int RowLength;

        public void MoveNext()
        {
            owner.AcquireActiveLifecycleOrThrow();
            try
            {
                RowLength = owner.CopyCurrentRowToUntrustedBuffer();
            }
            finally
            {
                Volatile.Write(ref owner.lifecycleState, STATE_IDLE);
            }
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    internal CsvPipeRow CreateBorrowedCurrentRow(ref byte[]? rentedBuffer)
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

    private CsvPipeRow CreateBorrowedCurrentRowCore(ref byte[]? rentedBuffer)
    {
        if (CurrentFromBatch)
        {
            var batchRow = currentBatchRow;
            ReadOnlyMemory<byte> rowMemory;
            if (BufferedIsTrustedMemory)
            {
                rowMemory = bufferedFirstMemory.Slice(cursor!.WindowBase + batchRow.RowStart, batchRow.Length);
            }
            else if (batchRow.Length == 0)
            {
                rowMemory = ReadOnlyMemory<byte>.Empty;
            }
            else
            {
                byte[] copyBuffer = rentedBuffer is { Length: var len } && len >= batchRow.Length
                    ? rentedBuffer
                    : GrowRentedBuffer(ref rentedBuffer, batchRow.Length);
                bufferedData.FirstSpan.Slice(cursor!.WindowBase + batchRow.RowStart, batchRow.Length).CopyTo(copyBuffer.AsSpan(0, batchRow.Length));
                rowMemory = copyBuffer.AsMemory(0, batchRow.Length);
            }

            return new CsvPipeRow(
                rowMemory,
                cursor!.ScratchEnds,
                batchRow.EndsStart,
                batchRow.RowStart,
                batchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                EnableQuotes,
                quote,
                escape);
        }

        if (currentRowData.IsEmpty)
        {
            return new CsvPipeRow(
                ReadOnlyMemory<byte>.Empty,
                columnEndsBuffer,
                endsStart: 0,
                baseOffset: 0,
                currentBatchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                EnableQuotes,
                quote,
                escape);
        }

        if (BufferedIsTrustedMemory && currentRowData.IsSingleSegment)
        {
            return new CsvPipeRow(
                currentRowData.First,
                columnEndsBuffer,
                endsStart: 0,
                baseOffset: 0,
                currentBatchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                EnableQuotes,
                quote,
                escape);
        }

        int rowLength = checked((int)currentRowData.Length);
        byte[] buffer = rentedBuffer is { Length: var currentLen } && currentLen >= rowLength
            ? rentedBuffer
            : GrowRentedBuffer(ref rentedBuffer, rowLength);
        currentRowData.CopyTo(buffer.AsSpan(0, rowLength));

        return new CsvPipeRow(
            buffer.AsMemory(0, rowLength),
            columnEndsBuffer,
            endsStart: 0,
            baseOffset: 0,
            currentBatchRow.ColumnCount,
            currentRowNumber,
            currentSourceLineNumber,
            options.TrimFields,
            EnableQuotes,
            quote,
            escape);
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

    /// <summary>
    /// Makes a row taken from the cursor's batch current, applying the row-size, row-count and skip rules
    /// the per-row path applies. Returns false when the row was skipped.
    /// </summary>
    private bool EmitBatchRow(CsvBatchRow row)
    {
        Csv.EnsureRowSize(row.Length, options.MaxRowSize);

        Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
        rowNumber++;

        if (remainingSkipRows > 0)
        {
            remainingSkipRows--;
            return false;
        }

        currentBatchRow = row;
        CurrentFromBatch = true;
        currentRowNumber = rowNumber;
        currentSourceLineNumber = TrackLineNumbers ? row.SourceLine : rowNumber;
        HasCurrent = true;
        return true;
    }

    /// <summary>
    /// Completes the underlying <see cref="PipeReader"/> and releases pooled buffers.
    /// </summary>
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
                new NotSupportedException($"Cannot dispose {nameof(CsvPipeSequenceReader)} while MoveNextAsync is still in progress."));
        }

        RetainedTrustedTail = false;
        bufferedFirstMemory = default;
        if (auxState is not null)
        {
            auxState.HasDeferredResult = false;
            auxState.DeferredResult = false;
            auxState.DeferredFromBatch = false;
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
            ExceptionDispatchInfo? releaseFailure = null;
            Task? pendingUnadvancedRelease = null;
            if (HasBufferedRead)
            {
                try
                {
                    ReleaseBufferedRead(bufferedData.Start);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    if (!SuppressCleanupFailure)
                    {
                        releaseFailure = ExceptionDispatchInfo.Capture(ex);
                    }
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

            bufferedData = default;
            bufferedFirstMemory = default;
            RetainedTrustedTail = false;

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
            bufferedFirstMemory = default;
            ReleaseOwnedBuffers();
        }
    }

    private void ReleaseOwnedBuffers()
    {
        cursor?.Dispose();
        if (cursor is null && columnEndsBuffer is { } rentedEnds)
        {
            columnEndsBuffer = null!;
            ArrayPool<int>.Shared.Return(rentedEnds, clearArray: false);
        }

        if (auxState is { UntrustedRowBuffer: { } untrustedBuffer } cold)
        {
            cold.UntrustedRowBuffer = null;
            ArrayPool<byte>.Shared.Return(untrustedBuffer, clearArray: false);
        }
    }

    private static async ValueTask DisposeAfterActiveDrainAsync(
        CsvPipeSequenceReader owner,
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
        CsvPipeSequenceReader owner,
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

    private static async ValueTask WaitForPostCompleteAbandonedDrainAsync(CsvPipeSequenceReader owner)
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
        CsvPipeSequenceReader owner,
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

    private void AcquireActiveLifecycleOrThrow()
    {
        int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
        if (prevLifecycle == STATE_DISPOSED)
        {
            throw new ObjectDisposedException(nameof(CsvPipeSequenceReader));
        }

        if (prevLifecycle != STATE_IDLE)
        {
            throw new NotSupportedException($"Cannot access {nameof(CsvPipeSequenceReader)} while another operation is in progress.");
        }
    }

    private struct CreateRowScope(CsvPipeSequenceReader owner, byte[]? rentedBuffer) : IAsyncStateMachine
    {
        public byte[]? RentedBuffer = rentedBuffer;
        public CsvPipeRow Result;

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
        CsvPipeSequenceReader owner,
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

    private struct DisposeScope(CsvPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private struct RedrainDisposedScope(CsvPipeSequenceReader owner) : IAsyncStateMachine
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
            LastMoveNextRetryable = true;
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
                LastMoveNextRetryable = true;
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
            LastMoveNextRetryable = true;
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

    private void ReleaseBufferedRead(SequencePosition consumed)
    {
        if (!HasBufferedRead)
        {
            return;
        }

        if (options.MaxInputSize.HasValue)
        {
            totalBytesTracked -= bufferedData.Slice(consumed).Length;
        }

        SequencePosition examined = bufferedData.End;
        bool wasCompleted = BufferedIsCompleted && consumed.Equals(examined);
        ReadOnlySequence<byte> nextRetained = !consumed.Equals(examined)
            && BufferedIsTrustedMemory
            && consumed.GetObject() is ReadOnlySequenceSegment<byte> consumedSeg
            && examined.GetObject() is ReadOnlySequenceSegment<byte> examinedSeg
            ? new ReadOnlySequence<byte>(consumedSeg, consumed.GetInteger(), examinedSeg, examined.GetInteger())
            : default;
        bool retainTrusted = nextRetained.Start.GetObject() is not null;

        windowConsumed = 0;
        HasBufferedRead = false;
        BufferedIsTrustedMemory = false;
        BufferedIsCompleted = false;
        RetainedTrustedTail = retainTrusted;
        bufferedFirstMemory = default;
        bufferedData = nextRetained;
        try
        {
            reader.AdvanceTo(consumed, examined);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            RetainedTrustedTail = false;
            bufferedData = default;
            LastMoveNextRetryable = true;
            if (!wasCompleted
                && (PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(consumed)
                    || PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(examined)))
            {
                throw;
            }

            AuxState state = auxState ??= new AuxState();
            state.HasUnadvancedRead = true;
            state.UnadvancedConsumed = consumed;
            state.UnadvancedExamined = examined;
            state.UnadvancedWasCompleted = wasCompleted;
            throw;
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref lifecycleState) == STATE_DISPOSED)
        {
            throw new ObjectDisposedException(nameof(CsvPipeSequenceReader));
        }
    }
}

/// <summary>
/// Represents a single borrowed CSV row from a <see cref="CsvPipeSequenceReader"/>.
/// </summary>
public readonly ref struct CsvPipeSequenceRow
{
    private readonly CsvReadOptions? parserOptions;
    private readonly ReadOnlySequence<byte> data;
    private readonly ReadOnlySpan<int> columnEnds;
    private readonly int columnCount;
    private readonly bool trimFields;
    private readonly byte quote;
    private readonly byte? escape;
    private readonly int baseOffset;   // subtracted from columnEnds to make them row-relative (batch rows share a window buffer)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPipeSequenceRow(
        ReadOnlySequence<byte> data,
        ReadOnlySpan<int> columnEnds,
        int columnCount,
        int rowNumber,
        int sourceLineNumber,
        bool trimFields,
        byte quote,
        byte? escape,
        int baseOffset,
        CsvReadOptions? parserOptions = null)
    {
        this.data = data;
        this.columnEnds = columnEnds;
        this.columnCount = columnCount;
        this.trimFields = trimFields;
        this.quote = quote;
        this.escape = escape;
        this.baseOffset = baseOffset;
        this.parserOptions = parserOptions;
        RowNumber = rowNumber;
        SourceLineNumber = sourceLineNumber;
    }

    /// <summary>Gets the 1-based logical row number.</summary>
    public int RowNumber { get; }

    /// <summary>Gets the 1-based source line number where this row starts.</summary>
    public int SourceLineNumber { get; }

    /// <summary>Gets the number of parsed columns in this row.</summary>
    public int ColumnCount => columnCount;

    /// <summary>Gets the borrowed raw row bytes.</summary>
    public ReadOnlySequence<byte> RawRecord => data;

    /// <summary>Gets the column at the specified zero-based index.</summary>
    public CsvPipeSequenceColumn this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)columnCount)
            {
                throw new IndexOutOfRangeException($"Column index {index} is out of range. Row has {columnCount} columns.");
            }

            long start = columnEnds[index] + 1L - baseOffset;
            long end = columnEnds[index + 1] - (long)baseOffset;

            if (trimFields)
            {
                (start, end) = TrimBounds(start, end);
            }

            return new CsvPipeSequenceColumn(
                data.Slice(start, end - start), quote, escape, parserOptions?.EnableQuotedFields ?? true);
        }
    }

    internal bool TryGetContiguousRow(out CsvRow<byte> row)
    {
        if (data.IsSingleSegment)
        {
            row = CreateContiguousRow(data.FirstSpan);
            return true;
        }

        row = default;
        return false;
    }

    internal CsvRow<byte> CreateContiguousRow(ReadOnlySpan<byte> contiguousData)
        => new(
            contiguousData,
            columnEnds,
            columnCount,
            RowNumber,
            SourceLineNumber,
            trimFields,
            baseOffset,
            parserOptions);

    internal CsvPipeRow ToOwnedRow()
    {
        int rowLength = checked((int)data.Length);
        byte[] dataCopy = GC.AllocateUninitializedArray<byte>(rowLength);
        if (data.IsSingleSegment)
        {
            data.FirstSpan.CopyTo(dataCopy);
        }
        else
        {
            data.CopyTo(dataCopy);
        }

        int[] endsCopy = GC.AllocateUninitializedArray<int>(columnCount + 1);
        for (int i = 0; i <= columnCount; i++)
        {
            endsCopy[i] = columnEnds[i] - baseOffset;
        }

        return new CsvPipeRow(
            dataCopy,
            endsCopy,
            endsStart: 0,
            baseOffset: 0,
            columnCount,
            RowNumber,
            SourceLineNumber,
            trimFields,
            parserOptions?.EnableQuotedFields ?? true,
            quote,
            escape);
    }

    private (long start, long end) TrimBounds(long start, long end)
    {
        const byte space = (byte)' ';
        const byte tab = (byte)'\t';

        if (end - start >= 2 &&
            CsvPipeSequenceColumn.GetByteAt(data, start) == quote &&
            CsvPipeSequenceColumn.GetByteAt(data, end - 1) == quote)
        {
            return (start, end);
        }

        while (start < end)
        {
            byte value = CsvPipeSequenceColumn.GetByteAt(data, start);
            if (value != space && value != tab)
            {
                break;
            }

            start++;
        }

        while (end > start)
        {
            byte value = CsvPipeSequenceColumn.GetByteAt(data, end - 1);
            if (value != space && value != tab)
            {
                break;
            }

            end--;
        }

        return (start, end);
    }
}

/// <summary>
/// Represents a single borrowed CSV column from a <see cref="CsvPipeSequenceRow"/>.
/// </summary>
public readonly ref struct CsvPipeSequenceColumn
{
    private readonly ReadOnlySequence<byte> data;
    private readonly byte quote;
    private readonly byte? escape;
    private readonly bool enableQuotedFields;

    internal CsvPipeSequenceColumn(ReadOnlySequence<byte> data, byte quote, byte? escape, bool enableQuotedFields = true)
    {
        this.data = data;
        this.quote = quote;
        this.escape = escape;
        this.enableQuotedFields = enableQuotedFields;
    }

    /// <summary>Gets the length of the column in bytes.</summary>
    public int Length => checked((int)data.Length);

    /// <summary>Gets the borrowed bytes for this column.</summary>
    public ReadOnlySequence<byte> Sequence => data;

    /// <summary>Gets whether the column data is stored in a single contiguous segment.</summary>
    public bool IsSingleSegment => data.IsSingleSegment;

    /// <summary>
    /// Gets the raw column bytes as a span when the column is contiguous.
    /// </summary>
    public ReadOnlySpan<byte> Span
        => data.IsSingleSegment
            ? data.FirstSpan
            : throw new InvalidOperationException("Column data spans multiple segments. Use Sequence, ToArray(), or ToUnquotedString().");

    /// <summary>Copies the column bytes into a new array.</summary>
    public byte[] ToArray() => data.ToArray();

    /// <summary>Copies the column bytes into the destination span.</summary>
    public bool TryCopyTo(Span<byte> destination)
    {
        if (destination.Length < data.Length)
        {
            return false;
        }

        data.CopyTo(destination);
        return true;
    }

    /// <summary>
    /// Decodes the column as UTF-8 text and removes CSV quoting/escaping.
    /// </summary>
    public string ToUnquotedString()
        => new CsvPipeColumnText(quote, escape, enableQuotedFields).Decode(data);

    /// <summary>Returns the decoded, unquoted column text.</summary>
    public override string ToString() => ToUnquotedString();

    internal static byte GetByteAt(ReadOnlySequence<byte> sequence, long index)
        => sequence.Slice(index, 1).FirstSpan[0];
}
