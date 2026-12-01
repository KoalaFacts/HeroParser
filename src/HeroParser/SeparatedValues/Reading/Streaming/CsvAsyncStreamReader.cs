using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Streaming;

/// <summary>
/// Async CSV reader that streams from a <see cref="Stream"/> without loading the entire payload into memory.
/// </summary>
public sealed class CsvAsyncStreamReader : IAsyncDisposable
{
    // Absolute maximum buffer size (128 MB) to prevent unbounded memory growth.
    internal const int ABSOLUTE_MAX_BUFFER_SIZE = 128 * 1024 * 1024;
    private const int MAX_LINE_ENDING_LENGTH = 2;
    private const int LEASE_DISPOSED_BIT = 0x4000_0000;
    private const int LEASE_DEFERRED_BIT = 0x2000_0000;
    private const int LEASE_AWAITING_GET_RESULT_BIT = 0x1000_0000;
    private const int LEASE_ACTIVE_MASK = 0x0FFF_FFFF;

    private const byte FLAG_LEAVE_OPEN = 1 << 0;
    private const byte FLAG_TRACK_LINE_NUMBERS = 1 << 1;
    private const byte FLAG_END_OF_STREAM = 1 << 2;
    private const byte FLAG_BOM_PROCESSED = 1 << 3;
    private const byte FLAG_HAS_CURRENT = 1 << 4;
    private const byte FLAG_DEFERRED_RESULT = 1 << 5;
    private const byte FLAG_CURRENT_FROM_BATCH = 1 << 6;
    private const byte FLAG_CURRENT_HAD_LINE_ENDING = 1 << 7;

    private readonly Stream stream;
    private readonly CsvReadOptions options;
    private readonly int maxRowSize;
    private int[] columnEndsBuffer;

    private byte[] buffer;
    private int offset;
    private int length;
    private int rowCount;
    private int remainingSkipRows;
    private int sourceLineNumber;
    private int leaseState;

    private int currentRowStart;
    private int currentRowLength;
    private int currentColumnCount;
    private int currentRowNumber;
    private int currentSourceLineNumber;
    private byte stateFlags;

    // Shared scan-ahead cursor (null when the options keep this reader on the per-row parser).
    // It drives the batch / refill / fallback protocol over the buffered window; see CsvRowBatchCursor.
    private readonly CsvRowBatchCursor? cursor;
    private AsyncRefillDriver? refillDriver;
    private CsvBatchRow currentBatchRow;

    private int MaxBufferSize
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => CalculateMaxBufferSize(maxRowSize);
    }

    private bool LeaveOpen => (stateFlags & FLAG_LEAVE_OPEN) != 0;
    private bool TrackLineNumbers => (stateFlags & FLAG_TRACK_LINE_NUMBERS) != 0;

    private bool EndOfStream
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_END_OF_STREAM) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => SetStateFlag(FLAG_END_OF_STREAM, value);
    }

    private bool BomProcessed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_BOM_PROCESSED) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => SetStateFlag(FLAG_BOM_PROCESSED, value);
    }

    private bool HasCurrent
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_HAS_CURRENT) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => SetStateFlag(FLAG_HAS_CURRENT, value);
    }

    private bool DeferredResult
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_DEFERRED_RESULT) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => SetStateFlag(FLAG_DEFERRED_RESULT, value);
    }

    private bool CurrentFromBatch
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_CURRENT_FROM_BATCH) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => SetStateFlag(FLAG_CURRENT_FROM_BATCH, value);
    }

    // Inference uses this to distinguish a complete CR boundary from a truncated final row.
    internal bool CurrentHadLineEnding
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (stateFlags & FLAG_CURRENT_HAD_LINE_ENDING) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private set => SetStateFlag(FLAG_CURRENT_HAD_LINE_ENDING, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetStateFlag(byte flag, bool value)
    {
        if (value)
        {
            stateFlags |= flag;
        }
        else
        {
            stateFlags &= (byte)~flag;
        }
    }

    /// <summary>The current row; valid until the next <see cref="MoveNextAsync"/> call.</summary>
    public CsvRow<byte> Current
    {
        get
        {
            ThrowIfDisposed();
            if (!HasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            if (CurrentFromBatch)
            {
                return cursor!.CreateRow(buffer, currentBatchRow, currentRowNumber, currentSourceLineNumber);
            }

            return new CsvRow<byte>(
                buffer.AsSpan(currentRowStart, currentRowLength),
                columnEndsBuffer,
                currentColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                parserOptions: options);
        }
    }

    /// <summary>Gets the approximate number of bytes read from the underlying stream.</summary>
    public long BytesRead { get; private set; }

    internal int NextSourceLineNumber => sourceLineNumber;

    internal CsvAsyncStreamReader(Stream stream, CsvReadOptions options, bool leaveOpen, int initialBufferSize, int skipRows = 0)
    {
        this.stream = stream;
        this.options = options;
        if (leaveOpen)
            stateFlags |= FLAG_LEAVE_OPEN;
        if (options.TrackSourceLineNumbers)
            stateFlags |= FLAG_TRACK_LINE_NUMBERS;
        maxRowSize = options.MaxRowSize ?? ABSOLUTE_MAX_BUFFER_SIZE;
        remainingSkipRows = skipRows;

        buffer = RentBuffer(Math.Max(initialBufferSize, 4096));
        cursor = CsvRowBatchCursor.TryCreate(options);
        columnEndsBuffer = cursor is not null
            ? cursor.ScratchEnds
            : ArrayPool<int>.Shared.Rent(CsvRowBatchScanner.MinEndsCapacity(options.MaxColumnCount));

        offset = 0;
        length = 0;
        rowCount = 0;
        sourceLineNumber = 1;
        leaseState = 0;
        BytesRead = 0;

        currentRowStart = 0;
        currentRowLength = 0;
        currentColumnCount = 0;
        currentRowNumber = 0;
        currentSourceLineNumber = 1;
    }

    /// <summary>
    /// Advances to the next row, reading from the underlying stream asynchronously as needed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when another row was parsed; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref leaseState, 1, 0) != 0)
            return MoveNextSlow(cancellationToken, leaseAcquired: false);

        // Current borrows pooled buffers; it expires on every advance attempt,
        // including a pre-canceled read that leaves buffered rows available to retry.
        HasCurrent = false;

        if (cancellationToken.IsCancellationRequested || (options.MaxInputSize is not null && BytesRead > options.MaxInputSize.Value))
            return MoveNextFastCanceledOrSized(cancellationToken);

        if (cursor is not null)
        {
            while (cursor.TryTake(out var pendingRow))
            {
                if (pendingRow.Length > maxRowSize || rowCount >= options.MaxRowCount)
                    return MoveNextFastBatchLimitExceeded(pendingRow);

                rowCount++;
                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    continue;
                }

                CurrentFromBatch = true;
                currentBatchRow = pendingRow;
                currentRowNumber = rowCount;
                currentSourceLineNumber = TrackLineNumbers ? pendingRow.SourceLine : rowCount;
                byte[]? currentBuffer = buffer;
                if (currentBuffer is null || (Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
                    return MoveNextFastDisposed();

                int rowEnd = cursor.WindowBase + pendingRow.RowEnd;
                CurrentHadLineEnding = rowEnd < length && currentBuffer[rowEnd] is ((byte)'\r' or (byte)'\n');
                HasCurrent = true;

                if (Interlocked.CompareExchange(ref leaseState, 0, 1) != 1)
                    return MoveNextFastCompleteConcurrentDispose();

                return ValueTask.FromResult(true);
            }
        }

        return MoveNextSlow(cancellationToken, leaseAcquired: true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> MoveNextFastCanceledOrSized(CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled<bool>(cancellationToken);

            options.ValidateInputSize(BytesRead);
            return ValueTask.FromResult(false);
        }
        catch (CsvException ex)
        {
            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            ExitActiveOperation();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> MoveNextFastBatchLimitExceeded(CsvBatchRow pendingRow)
    {
        try
        {
            _ = EmitBatchRow(pendingRow);
            return ValueTask.FromResult(false);
        }
        catch (Exception ex) when (ex is CsvException or ObjectDisposedException)
        {
            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            ExitActiveOperation();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> MoveNextFastDisposed()
    {
        HasCurrent = false;
        ExitActiveOperation();
        return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(CsvAsyncStreamReader)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> MoveNextFastCompleteConcurrentDispose()
    {
        ExitActiveOperation();
        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
        {
            HasCurrent = false;
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(CsvAsyncStreamReader)));
        }

        return ValueTask.FromResult(true);
    }

    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken, bool leaseAcquired)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken, leaseAcquired);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken, bool leaseAcquired)
    {
        if (!leaseAcquired)
        {
            try
            {
                EnterActiveOperation();
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                return ValueTask.FromException<bool>(ex);
            }
        }

        bool handedOff = false;
        try
        {
            if (leaseAcquired)
            {
                Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
            }

            HasCurrent = false;
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled<bool>(cancellationToken);

            ThrowIfDisposed();
            if (options.MaxInputSize is not null)
                options.ValidateInputSize(BytesRead);

            if ((Volatile.Read(ref leaseState) & LEASE_DEFERRED_BIT) != 0)
            {
                _ = Interlocked.And(ref leaseState, ~LEASE_DEFERRED_BIT);
                ThrowIfDisposed();
                if (DeferredResult)
                {
                    HasCurrent = true;
                    return ValueTask.FromResult(true);
                }

                return ValueTask.FromResult(false);
            }

            if (cursor is not null)
            {
                while (cursor.TryTake(out var pendingRow))
                {
                    if (EmitBatchRow(pendingRow))
                        return ValueTask.FromResult(true);
                }
            }

            while (true)
            {
                if (TryMoveNextOrStartRead(cancellationToken, out bool hasRow, out ValueTask<int> pendingRead))
                {
                    return ValueTask.FromResult(hasRow);
                }

                if (pendingRead.IsCompleted)
                {
                    int completedRead = pendingRead.GetAwaiter().GetResult();
                    ThrowIfDisposed();
                    CompleteStreamRead(completedRead);
                    continue;
                }

                AsyncRefillDriver driver;
                if (Volatile.Read(ref refillDriver) is { CanReuse: true } reusable)
                {
                    driver = reusable;
                }
                else
                {
                    driver = new AsyncRefillDriver(this);
                    Volatile.Write(ref refillDriver, driver);
                }
                handedOff = true;
                return driver.Start(pendingRead, cancellationToken);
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
        finally
        {
            if (!handedOff)
                ExitActiveOperation();
        }
    }

    private struct MoveNextSlowScope(CsvAsyncStreamReader owner, CancellationToken cancellationToken, bool leaseAcquired) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSlowCore(cancellationToken, leaseAcquired);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
    {
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.SetException(oce);
        return builder.Task;
    }

    private bool TryMoveNextOrStartRead(CancellationToken cancellationToken, out bool hasRow, out ValueTask<int> pendingRead)
    {
        while (true)
        {
            // Per-row hot path: rows already scanned are handed out before the buffer is touched again
            // (a refill compacts the buffer, and pending batch rows point into the current window).
            if (cursor is not null && cursor.TryTake(out var pendingRow))
            {
                if (EmitBatchRow(pendingRow))
                {
                    hasRow = true;
                    pendingRead = default;
                    return true;
                }
                continue;
            }

            if (!EndOfStream && offset >= length)
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            if (!BomProcessed && !TryProcessBom() && !EndOfStream)
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            // A short read can contain only the BOM; it is not the end of the stream.
            if (offset >= length && !EndOfStream)
                continue;

            if (cursor is not null)
            {
                switch (cursor.Advance<byte>(buffer, ref offset, length, EndOfStream, ref sourceLineNumber))
                {
                    case CsvBatchStep.Continue:
                        continue;

                    case CsvBatchStep.RefillNeeded:
                        if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                        {
                            hasRow = false;
                            return false;
                        }

                        continue;

                    case CsvBatchStep.EndOfInput:
                        ThrowIfDisposed();
                        hasRow = false;
                        pendingRead = default;
                        return true;

                    case CsvBatchStep.ParsePerRow:
                    default:
                        break; // fall through to the per-row parser at the current offset
                }
            }

            var span = buffer.AsSpan(offset, length - offset);

            CurrentFromBatch = false;

            int rowStartOffset = offset;
            int rowStartLine = TrackLineNumbers ? sourceLineNumber : 0;

            CsvRowParseResult result;
            try
            {
                var rowParser = new CsvRowParser(options);
                result = TrackLineNumbers
                    ? rowParser.ParseRow<byte, TrackLineNumbers>(span, columnEndsBuffer)
                    : rowParser.ParseRow<byte, NoTrackLineNumbers>(span, columnEndsBuffer);
            }
            catch (CsvException ex) when (!EndOfStream &&
                (ex.QuoteStartPosition.HasValue || (options.AllowNewlinesInsideQuotes
                    ? !HasUnquotedLineEnding(span)
                    : span.IndexOfAny((byte)'\n', (byte)'\r') < 0)))
            {
                // An open quote, or a row with no permitted line ending in the buffered data yet, is a
                // partial row: a limit it seems to break (field length, column count) must be judged on
                // the complete row, so read more first.
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }
            catch (CsvException ex) when (ex.QuoteStartPosition.HasValue && span.Length > maxRowSize)
            {
                throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
            }

            if (result.CharsConsumed == 0)
            {
                ThrowIfDisposed();
                hasRow = false;
                pendingRead = default;
                return true;
            }

            if (result.RowLength > maxRowSize)
            {
                throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
            }

            if (result.RowLength == span.Length && !EndOfStream)
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            // The row closed on a CR that is the buffer's last byte: its LF may arrive with the next
            // read, and closing now would turn that LF into a phantom blank line. Refill first.
            if (!EndOfStream && result.CharsConsumed == span.Length && result.CharsConsumed > result.RowLength && span[^1] == (byte)'\r')
            {
                if (!TryFillBufferSyncOrStartRead(cancellationToken, out pendingRead))
                {
                    hasRow = false;
                    return false;
                }

                continue;
            }

            offset = rowStartOffset + result.CharsConsumed;
            if (TrackLineNumbers)
                sourceLineNumber += result.NewlineCount;

            if (result.RowLength == 0)
                continue;

            if (rowCount >= options.MaxRowCount)
            {
                throw new CsvException(
                    CsvErrorCode.TooManyRows,
                    $"CSV exceeds maximum row limit of {options.MaxRowCount}");
            }

            rowCount++;

            if (remainingSkipRows > 0)
            {
                remainingSkipRows--;
                continue;
            }

            currentRowStart = rowStartOffset;
            currentRowLength = result.RowLength;
            currentColumnCount = result.ColumnCount;
            currentRowNumber = rowCount;
            currentSourceLineNumber = TrackLineNumbers ? rowStartLine : rowCount;
            CurrentHadLineEnding = result.CharsConsumed > result.RowLength;
            ThrowIfDisposed();
            HasCurrent = true;
            hasRow = true;
            pendingRead = default;
            return true;
        }
    }

    private bool HasUnquotedLineEnding(ReadOnlySpan<byte> row)
    {
        bool inQuotes = false;
        byte quote = (byte)options.Quote;
        byte? escape = options.EscapeCharacter is char escapeCharacter ? (byte)escapeCharacter : null;
        for (int i = 0; i < row.Length; i++)
        {
            if (escape.HasValue && row[i] == escape && i + 1 < row.Length)
            {
                i++;
            }
            else if (options.EnableQuotedFields && row[i] == quote)
            {
                if (inQuotes && i + 1 < row.Length && row[i + 1] == quote)
                    i++;
                else
                    inQuotes = !inQuotes;
            }
            else if (!inQuotes && (row[i] == (byte)'\r' || row[i] == (byte)'\n'))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Applies the per-row bookkeeping (size limit, row count, skip rows) to a scanned row and makes it
    /// current. Returns false when the row is skipped.
    /// </summary>
    private bool EmitBatchRow(CsvBatchRow row)
    {
        if (row.Length > maxRowSize)
        {
            throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
        }

        if (rowCount >= options.MaxRowCount)
        {
            throw new CsvException(
                CsvErrorCode.TooManyRows,
                $"CSV exceeds maximum row limit of {options.MaxRowCount}");
        }

        rowCount++;

        if (remainingSkipRows > 0)
        {
            remainingSkipRows--;
            return false;
        }

        CurrentFromBatch = true;
        currentBatchRow = row;
        currentRowNumber = rowCount;
        currentSourceLineNumber = TrackLineNumbers ? row.SourceLine : rowCount;
        int rowEnd = cursor!.WindowBase + row.RowEnd;
        CurrentHadLineEnding = rowEnd < length && buffer[rowEnd] is ((byte)'\r' or (byte)'\n');
        ThrowIfDisposed();
        HasCurrent = true;
        return true;
    }

    private bool TryProcessBom()
    {
        if (BomProcessed)
            return true;

        int available = length - offset;

        // UTF-16 BOMs are conclusive at two bytes: report unsupported encodings
        // without waiting for unrelated data from a still-open stream.
        if (available >= 2)
        {
            if (buffer[offset] == 0xFF && buffer[offset + 1] == 0xFE)
                throw new CsvException(CsvErrorCode.InvalidOptions, "UTF-16 LE encoding detected. HeroParser only supports UTF-8.");
            if (buffer[offset] == 0xFE && buffer[offset + 1] == 0xFF)
                throw new CsvException(CsvErrorCode.InvalidOptions, "UTF-16 BE encoding detected. HeroParser only supports UTF-8.");
        }

        if (available < 3 && !EndOfStream)
        {
            if (available == 0)
                return false;

            byte first = buffer[offset];
            // Only EF / EF BB can still be a UTF-8 BOM. A single FF or FE
            // also needs its second byte to rule out an unsupported UTF-16 BOM.
            if (first == 0xEF && (available == 1 || buffer[offset + 1] == 0xBB))
                return false;
            if (available == 1 && (first == 0xFF || first == 0xFE))
                return false;
        }

        if (available >= 3 && buffer[offset] == 0xEF && buffer[offset + 1] == 0xBB && buffer[offset + 2] == 0xBF)
        {
            offset += 3;
        }

        BomProcessed = true;
        return true;
    }

    private bool TryFillBufferSyncOrStartRead(CancellationToken cancellationToken, out ValueTask<int> pendingRead)
    {
        ThrowIfDisposed();

        if (offset > 0)
        {
            var remaining = buffer.AsSpan(offset, length - offset);
            remaining.CopyTo(buffer);
            length = remaining.Length;
            offset = 0;
        }

        int maxBuffer = MaxBufferSize;
        int capacity = Math.Min(buffer.Length, maxBuffer);
        if (length == capacity)
        {
            if (capacity >= maxBuffer)
            {
                throw CsvException.RowSizeLimitExceeded(maxRowSize, isUtf8: true);
            }

            int newSize = Math.Min(capacity * 2, maxBuffer);
            var newBuffer = RentBuffer(newSize);
            if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
            {
                ReturnBuffer(newBuffer);
                ThrowIfDisposed();
            }

            buffer.AsSpan(0, length).CopyTo(newBuffer);
            ReturnBuffer(buffer);
            buffer = newBuffer;
            capacity = Math.Min(buffer.Length, maxBuffer);
        }

        ThrowIfDisposed();
        ValueTask<int> readTask = stream.ReadAsync(buffer.AsMemory(length, capacity - length), cancellationToken);
        if (readTask.IsCompletedSuccessfully)
        {
            int syncRead = readTask.Result;
            ThrowIfDisposed();
            CompleteStreamRead(syncRead);
            pendingRead = default;
            return true;
        }

        if (readTask.IsCompleted)
        {
            int completedRead = readTask.GetAwaiter().GetResult();
            ThrowIfDisposed();
            CompleteStreamRead(completedRead);
            pendingRead = default;
            return true;
        }

        pendingRead = OperatingSystem.IsWindows() && stream.GetType() == typeof(FileStream)
            ? BridgePendingFileStreamReadAsync(readTask)
            : readTask;
        return false;
    }

    private static ValueTask<int> BridgePendingFileStreamReadAsync(ValueTask<int> pendingRead)
    {
        var stateMachine = new PooledReadBridgeStateMachine
        {
            State = -1,
            Builder = PoolingAsyncValueTaskMethodBuilder<int>.Create(),
            Awaiter = pendingRead.ConfigureAwait(false).GetAwaiter()
        };
        stateMachine.Builder.Start(ref stateMachine);
        return stateMachine.Builder.Task;
    }

    private struct CapturingReadAwaiter(ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter inner) : ICriticalNotifyCompletion
    {
        public readonly ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter Inner = inner;
        public Exception? Error;

        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public void UnsafeOnCompleted(Action continuation)
        {
            try
            {
                Inner.UnsafeOnCompleted(continuation);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                Error = ex;
            }
        }
    }

    private struct PooledReadBridgeStateMachine : IAsyncStateMachine
    {
        public int State;
        public PoolingAsyncValueTaskMethodBuilder<int> Builder;
        public ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter Awaiter;

        public void MoveNext()
        {
            int result;
            try
            {
                ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter;
                if (State != 0)
                {
                    awaiter = Awaiter;
                    if (!awaiter.IsCompleted)
                    {
                        State = 0;
                        var capturing = new CapturingReadAwaiter(awaiter);
                        Builder.AwaitUnsafeOnCompleted(ref capturing, ref this);
                        if (capturing.Error is { } regError && !Builder.Task.IsCompleted)
                        {
                            State = -2;
                            Awaiter = default;
                            Builder.SetException(regError);
                        }

                        return;
                    }

                    Awaiter = default;
                }
                else
                {
                    awaiter = Awaiter;
                    Awaiter = default;
                    State = -1;
                }

                result = awaiter.GetResult();
            }
            catch (Exception exception) when (exception is not StackOverflowException)
            {
                State = -2;
                Awaiter = default;
                Builder.SetException(exception);
                return;
            }

            State = -2;
            Builder.SetResult(result);
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private void CompleteStreamRead(int read)
    {
        if (read == 0)
        {
            EndOfStream = true;
            return;
        }

        BytesRead += read;
        if (options.MaxInputSize is not null)
            options.ValidateInputSize(BytesRead);
        length += read;
    }

    private enum CompletionKind : byte
    {
        None = 0,
        Result = 1,
        Exception = 2
    }

    private readonly record struct CallbackOutcome(CompletionKind Kind, bool Result, Exception? Error, bool ReleaseLease);

    private sealed class AsyncRefillDriver : IValueTaskSource<bool>
    {
        private const int HANDOFF_NONE = 0;
        private const int HANDOFF_REGISTERING = 1;
        private const int HANDOFF_CONTINUE = 2;
        private const int HANDOFF_DONE_RESULT = 3;
        private const int HANDOFF_DONE_EXCEPTION = 4;
        private const int HANDOFF_CALLBACK_ACTIVE = 5;
        private const int HANDOFF_ABORT_REQUESTED = 6;
        private const int HANDOFF_ABORT_DRAINING = 7;
        private const int HANDOFF_ABORT_DELAYED_DRAIN = 8;
        private const int HANDOFF_ABORT_DRAINING_NOTIFIED = 9;
        private const int HANDOFF_ABORTED = 10;
        private const int HANDOFF_ABORT_COMPLETING_DRAIN = 11;
        private const int HANDOFF_ABORT_PROBING = 12;
        private const int HANDOFF_ABORT_PROBING_NOTIFIED = 13;

        [ThreadStatic]
        private static CallbackOutcome threadCallbackOutcome;

        private static readonly ContextCallback registerInContext = static state =>
        {
            var self = (AsyncRefillDriver)state!;
            self.readAwaiter.UnsafeOnCompleted(self.onReadCompleted);
        };

        private static readonly ContextCallback runCallbackInContext = static state =>
        {
            ((AsyncRefillDriver)state!).OnReadCompletedCore(out CallbackOutcome outcome);
            threadCallbackOutcome = outcome;
        };

        private static readonly ConditionalWeakTable<Stream, List<object>> unsubscribedAbandonedReads = [];

        private readonly CsvAsyncStreamReader owner;
        private readonly Action onReadCompleted;
        private ManualResetValueTaskSourceCore<bool> core;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter readAwaiter;
        private CancellationToken cancellationToken;
        private ExecutionContext? pendingExecutionContext;
        private bool callerFlowSuppressed;
        private bool pendingFlowSuppressed;
        private ExecutionContext? callbackExecutionContext;
        private PipeSynchronizationContextContinuation? syncContextContinuation;
        private int registeringThreadId;
        private int handoffState;
        private bool pendingResult;
        private Exception? pendingException;
        private Exception? abortedException;
        private bool retired;
        private int awaitingLeaseRelease;
        private int fallbackPollNeeded;
        private int fallbackPollStarted;
        private int drainThreadId;
        private long publishingState;
        private int publishEpoch;

        public AsyncRefillDriver(CsvAsyncStreamReader owner)
        {
            this.owner = owner;
            onReadCompleted = OnReadCompleted;
        }

        public bool IsRetired => Volatile.Read(ref retired);
        public bool IsAwaitingGetResult => Volatile.Read(ref awaitingLeaseRelease) != 0;
        public bool CanReuse => !IsRetired && !IsAwaitingGetResult && IsPublishCompleteForCurrentThread();

        private bool IsPublishCompleteForCurrentThread()
        {
            long pub = Volatile.Read(ref publishingState);
            return pub == 0 || (int)(uint)pub == Environment.CurrentManagedThreadId;
        }

        public ValueTask<bool> Start(ValueTask<int> pendingRead, CancellationToken cancellationToken)
        {
            Volatile.Write(ref awaitingLeaseRelease, 0);
            core.Reset();
            core.RunContinuationsAsynchronously = false;
            this.cancellationToken = cancellationToken;
            readAwaiter = pendingRead.ConfigureAwait(false).GetAwaiter();
            callerFlowSuppressed = ExecutionContext.IsFlowSuppressed();
            pendingExecutionContext = null;
            pendingFlowSuppressed = false;
            callbackExecutionContext = null;
            abortedException = null;
            registeringThreadId = 0;
            fallbackPollNeeded = 0;
            fallbackPollStarted = 0;
            drainThreadId = 0;
            Volatile.Write(ref handoffState, HANDOFF_NONE);
            short token = core.Version;

            if (TryRegisterAwaiterLoop(out bool result, out Exception? exception, out bool releaseLease))
            {
                if (exception is not null)
                {
                    CompleteException(exception, releaseLease);
                }
                else
                {
                    CompleteResult(result, releaseLease);
                }
            }

            return new ValueTask<bool>(this, token);
        }

        public bool TryDrainAbandonedRead()
        {
            while (true)
            {
                int state = Volatile.Read(ref handoffState);
                if (state != HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_PROBING, HANDOFF_ABORT_DELAYED_DRAIN) != HANDOFF_ABORT_DELAYED_DRAIN)
                {
                    continue;
                }

                Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
                while (!readAwaiter.IsCompleted)
                {
                    Volatile.Write(ref drainThreadId, 0);
                    int previous = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_PROBING);
                    if (previous == HANDOFF_ABORT_PROBING)
                    {
                        return false;
                    }

                    Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
                    Volatile.Write(ref handoffState, HANDOFF_ABORT_PROBING);
                }

                DrainCompletedAwaiter();
                return true;
            }
        }

        public void DrainOrWaitCompletedAbandonedRead()
        {
            SpinWait spinner = default;
            while (true)
            {
                _ = TryDrainAbandonedRead();
                int state = Volatile.Read(ref handoffState);
                if (state is not (HANDOFF_ABORT_PROBING or HANDOFF_ABORT_PROBING_NOTIFIED or HANDOFF_ABORT_COMPLETING_DRAIN))
                {
                    return;
                }

                if (Volatile.Read(ref drainThreadId) == Environment.CurrentManagedThreadId)
                {
                    return;
                }

                spinner.SpinOnce();
            }
        }

        public void StartFallbackDrainPollIfNeeded()
        {
            if (Volatile.Read(ref fallbackPollNeeded) == 0 ||
                Volatile.Read(ref handoffState) == HANDOFF_ABORTED)
            {
                return;
            }

            if (TryDrainAbandonedRead() || Volatile.Read(ref handoffState) == HANDOFF_ABORTED)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref fallbackPollStarted, 1, 0) != 0)
            {
                return;
            }

            StartFallbackDrainPoll();
        }

        private bool TryRegisterAwaiterLoop(out bool result, out Exception? exception, out bool releaseLease)
        {
            while (true)
            {
                ExecutionContext? context = pendingExecutionContext;
                bool suppressFlow = pendingFlowSuppressed;
                pendingExecutionContext = null;
                pendingFlowSuppressed = false;
                callbackExecutionContext = context ?? (suppressFlow || ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.Capture());
                Volatile.Write(ref handoffState, HANDOFF_REGISTERING);
                Volatile.Write(ref registeringThreadId, Environment.CurrentManagedThreadId);
                try
                {
                    if (context is not null)
                    {
                        ExecutionContext.Run(context, registerInContext, this);
                    }
                    else if (suppressFlow && !ExecutionContext.IsFlowSuppressed())
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            readAwaiter.UnsafeOnCompleted(onReadCompleted);
                        }
                    }
                    else
                    {
                        readAwaiter.UnsafeOnCompleted(onReadCompleted);
                    }
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    Volatile.Write(ref retired, true);
                    Volatile.Write(ref registeringThreadId, 0);
                    int failedState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_REGISTERING);
                    if (failedState == HANDOFF_REGISTERING)
                    {
                        cancellationToken = default;
                        callbackExecutionContext = null;
                        DrainOrDeferPendingAwaiter();
                        releaseLease = false;
                        result = false;
                        exception = ex;
                        return true;
                    }

                    if (failedState == HANDOFF_CALLBACK_ACTIVE)
                    {
                        abortedException = ex;
                        int activeState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_REQUESTED, HANDOFF_CALLBACK_ACTIVE);
                        if (activeState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            releaseLease = false;
                            result = false;
                            exception = null;
                            return false;
                        }

                        abortedException = null;
                        failedState = activeState;
                    }

                    Volatile.Write(ref handoffState, HANDOFF_NONE);
                    if (failedState == HANDOFF_CONTINUE)
                    {
                        continue;
                    }

                    readAwaiter = default;
                    cancellationToken = default;
                    callbackExecutionContext = null;
                    releaseLease = true;
                    if (failedState == HANDOFF_DONE_RESULT)
                    {
                        result = pendingResult;
                        exception = null;
                        return true;
                    }

                    if (failedState == HANDOFF_DONE_EXCEPTION)
                    {
                        exception = pendingException;
                        pendingException = null;
                        result = false;
                        return true;
                    }

                    result = false;
                    exception = ex;
                    return true;
                }

                Volatile.Write(ref registeringThreadId, 0);
                int state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_REGISTERING);
                if (state == HANDOFF_REGISTERING)
                {
                    releaseLease = false;
                    result = false;
                    exception = null;
                    return false;
                }

                if (state == HANDOFF_CALLBACK_ACTIVE)
                {
                    state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_CALLBACK_ACTIVE);
                    if (state == HANDOFF_CALLBACK_ACTIVE)
                    {
                        releaseLease = false;
                        result = false;
                        exception = null;
                        return false;
                    }
                }

                Volatile.Write(ref handoffState, HANDOFF_NONE);
                if (state == HANDOFF_CONTINUE)
                {
                    continue;
                }

                releaseLease = true;
                if (state == HANDOFF_DONE_RESULT)
                {
                    result = pendingResult;
                    exception = null;
                    return true;
                }

                if (state == HANDOFF_DONE_EXCEPTION)
                {
                    exception = pendingException;
                    pendingException = null;
                    result = false;
                    return true;
                }

                releaseLease = false;
                result = false;
                exception = null;
                return false;
            }
        }

        private void OnReadCompleted()
        {
            var scope = new CallbackScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
        }

        private void OnReadCompletedCore(out CallbackOutcome outcome)
        {
            outcome = default;

            int initialState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CALLBACK_ACTIVE, HANDOFF_REGISTERING);
            while (initialState is HANDOFF_ABORT_DRAINING or HANDOFF_ABORT_PROBING or HANDOFF_ABORT_DELAYED_DRAIN)
            {
                if (initialState == HANDOFF_ABORT_DRAINING)
                {
                    int prev = Interlocked.CompareExchange(
                        ref handoffState,
                        HANDOFF_ABORT_DRAINING_NOTIFIED,
                        HANDOFF_ABORT_DRAINING);
                    if (prev == HANDOFF_ABORT_DRAINING)
                    {
                        return;
                    }

                    initialState = prev;
                }
                else if (initialState == HANDOFF_ABORT_PROBING)
                {
                    int prev = Interlocked.CompareExchange(
                        ref handoffState,
                        HANDOFF_ABORT_PROBING_NOTIFIED,
                        HANDOFF_ABORT_PROBING);
                    if (prev == HANDOFF_ABORT_PROBING)
                    {
                        return;
                    }

                    initialState = prev;
                }
                else
                {
                    _ = TryDrainAbandonedRead();
                    return;
                }
            }

            if (initialState is not (HANDOFF_REGISTERING or HANDOFF_NONE))
            {
                return;
            }

            try
            {
                int read = readAwaiter.GetResult();
                readAwaiter = default;

                while (true)
                {
                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED &&
                        Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORTED, HANDOFF_ABORT_REQUESTED) == HANDOFF_ABORT_REQUESTED)
                    {
                        if ((Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) == 0)
                        {
                            try
                            {
                                owner.CompleteStreamRead(read);
                            }
                            catch (Exception commitEx) when (commitEx is not StackOverflowException)
                            {
                                // Preserve the registration exception while keeping buffer/EOF state consistent.
                            }
                        }

                        outcome = new CallbackOutcome(CompletionKind.Exception, false, ConsumeAbortException(), ReleaseLease: true);
                        return;
                    }

                    owner.ThrowIfDisposed();
                    owner.CompleteStreamRead(read);

                    if (owner.TryMoveNextOrStartRead(cancellationToken, out bool hasRow, out ValueTask<int> nextRead))
                    {
                        owner.ThrowIfDisposed();
                        cancellationToken = default;
                        pendingResult = hasRow;
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            owner.PublishDeferredResultIfLive(hasRow);
                            Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, ConsumeAbortException(), ReleaseLease: true);
                            return;
                        }

                        outcome = new CallbackOutcome(CompletionKind.Result, hasRow, Error: null, ReleaseLease: true);
                        return;
                    }

                    if (!nextRead.IsCompleted)
                    {
                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                            cancellationToken = default;
                            callbackExecutionContext = null;
                            Exception abortFailure = ConsumeAbortException();
                            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                            DrainOrDeferPendingAwaiter();
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, abortFailure, ReleaseLease: false);
                            return;
                        }

                        readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                        pendingFlowSuppressed = callerFlowSuppressed || ExecutionContext.IsFlowSuppressed();
                        pendingExecutionContext = pendingFlowSuppressed ? null : ExecutionContext.Capture();
                        int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CONTINUE, HANDOFF_CALLBACK_ACTIVE);
                        if (previousState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            return;
                        }

                        if (previousState == HANDOFF_ABORT_REQUESTED)
                        {
                            pendingExecutionContext = null;
                            pendingFlowSuppressed = false;
                            cancellationToken = default;
                            callbackExecutionContext = null;
                            Exception abortFailure = ConsumeAbortException();
                            Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                            DrainOrDeferPendingAwaiter();
                            outcome = new CallbackOutcome(CompletionKind.Exception, false, abortFailure, ReleaseLease: false);
                            return;
                        }

                        pendingExecutionContext = null;
                        pendingFlowSuppressed = false;
                        if (TryRegisterAwaiterLoop(out bool loopResult, out Exception? loopFailure, out bool loopReleaseLease))
                        {
                            outcome = loopFailure is not null
                                ? new CallbackOutcome(CompletionKind.Exception, false, loopFailure, loopReleaseLease)
                                : new CallbackOutcome(CompletionKind.Result, loopResult, Error: null, loopReleaseLease);
                        }

                        return;
                    }

                    read = nextRead.GetAwaiter().GetResult();
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                readAwaiter = default;
                cancellationToken = default;
                pendingException = ex;
                int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_EXCEPTION, HANDOFF_CALLBACK_ACTIVE);
                if (previousState == HANDOFF_CALLBACK_ACTIVE)
                {
                    return;
                }

                pendingException = null;
                if (previousState == HANDOFF_ABORT_REQUESTED)
                {
                    Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                    outcome = new CallbackOutcome(CompletionKind.Exception, false, ConsumeAbortException(), ReleaseLease: true);
                    return;
                }

                outcome = new CallbackOutcome(CompletionKind.Exception, false, ex, ReleaseLease: true);
                return;
            }
        }

        private Exception ConsumeAbortException()
        {
            Volatile.Write(ref retired, true);
            cancellationToken = default;
            callbackExecutionContext = null;
            Exception abortEx = abortedException!;
            abortedException = null;
            return abortEx;
        }

        private void DrainCompletedAwaiter()
        {
            Volatile.Write(ref drainThreadId, Environment.CurrentManagedThreadId);
            Volatile.Write(ref handoffState, HANDOFF_ABORT_COMPLETING_DRAIN);
            var scope = new DrainScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
        }

        private readonly struct DrainScope(AsyncRefillDriver driver) : IAsyncStateMachine
        {
            public void MoveNext()
            {
                var awaiter = driver.readAwaiter;
                driver.readAwaiter = default;
                driver.callbackExecutionContext = null;
                try
                {
                    int read = awaiter.GetResult();
                    if ((Volatile.Read(ref driver.owner.leaseState) & LEASE_DISPOSED_BIT) == 0)
                    {
                        driver.owner.CompleteStreamRead(read);
                    }
                }
                catch (Exception drainEx) when (drainEx is not StackOverflowException)
                {
                    // Ignore drain failure; the registration fault was already surfaced.
                }
                finally
                {
                    driver.UntrackUnsubscribedAbandonedRead();
                    try
                    {
                        driver.owner.ExitActiveOperation();
                    }
                    finally
                    {
                        Volatile.Write(ref driver.drainThreadId, 0);
                        Volatile.Write(ref driver.handoffState, HANDOFF_ABORTED);
                    }
                }
            }

            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }

        private void DrainOrDeferPendingAwaiter()
        {
            Volatile.Write(ref retired, true);
            if (readAwaiter.IsCompleted)
            {
                DrainCompletedAwaiter();
                return;
            }

            bool bothRegistrationsFailed = false;
            try
            {
                readAwaiter.UnsafeOnCompleted(onReadCompleted);
            }
            catch (Exception reregisterEx) when (reregisterEx is not StackOverflowException)
            {
                if (!readAwaiter.IsCompleted)
                {
                    try
                    {
                        readAwaiter.OnCompleted(onReadCompleted);
                    }
                    catch (Exception fallbackEx) when (fallbackEx is not StackOverflowException)
                    {
                        bothRegistrationsFailed = true;
                    }
                }
            }

            if (readAwaiter.IsCompleted)
            {
                DrainCompletedAwaiter();
                return;
            }

            if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN, HANDOFF_ABORT_DRAINING) != HANDOFF_ABORT_DRAINING)
            {
                Volatile.Write(ref handoffState, HANDOFF_ABORT_DRAINING);
                if (readAwaiter.IsCompleted)
                {
                    DrainCompletedAwaiter();
                    return;
                }

                Volatile.Write(ref handoffState, HANDOFF_ABORT_DELAYED_DRAIN);
            }

            if (TryDrainAbandonedRead())
            {
                return;
            }

            if (bothRegistrationsFailed)
            {
                _ = Interlocked.Exchange(ref fallbackPollNeeded, 1);
                if ((Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) != 0)
                {
                    StartFallbackDrainPollIfNeeded();
                }
            }
        }

        private void TrackUnsubscribedAbandonedRead()
        {
            List<object> bucket = unsubscribedAbandonedReads.GetOrCreateValue(owner.stream);
            lock (bucket)
            {
                if (!bucket.Contains(this))
                {
                    bucket.Add(this);
                }
            }
        }

        private void UntrackUnsubscribedAbandonedRead()
        {
            if (unsubscribedAbandonedReads.TryGetValue(owner.stream, out List<object>? bucket))
            {
                lock (bucket)
                {
                    _ = bucket.Remove(this);
                }
            }
        }

        private void StartFallbackDrainPoll()
        {
            TrackUnsubscribedAbandonedRead();
            if (Volatile.Read(ref handoffState) == HANDOFF_ABORTED || TryDrainAbandonedRead())
            {
                UntrackUnsubscribedAbandonedRead();
                return;
            }

            var weakSelf = new WeakReference<AsyncRefillDriver>(this);
            ThreadPool.UnsafeQueueUserWorkItem(static state => _ = PollUnsubscribedReadAsync(state), weakSelf, preferLocal: false);
        }

        private static bool PollFallbackStep(WeakReference<AsyncRefillDriver> weakSelf)
        {
            if (!weakSelf.TryGetTarget(out AsyncRefillDriver? self))
            {
                return true;
            }

            if (Volatile.Read(ref self.handoffState) == HANDOFF_ABORTED || self.TryDrainAbandonedRead())
            {
                self.UntrackUnsubscribedAbandonedRead();
                return true;
            }

            return false;
        }

        private static async Task PollUnsubscribedReadAsync(WeakReference<AsyncRefillDriver> weakSelf)
        {
            try
            {
                for (int attempt = 0; !PollFallbackStep(weakSelf); attempt++)
                {
                    await Task.Delay(attempt < 64 ? 1 : 10).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Never fault an unawaited background poll task.
            }
        }

        private void CompleteResult(bool result, bool releaseLease)
        {
            long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
            Volatile.Write(ref publishingState, publishToken);
            try
            {
                bool disposed;
                if (releaseLease)
                {
                    Volatile.Write(ref awaitingLeaseRelease, 1);
                    if (!owner.TryCompleteActiveOperationAwaitingGetResult())
                    {
                        Volatile.Write(ref awaitingLeaseRelease, 0);
                        disposed = true;
                    }
                    else
                    {
                        disposed = false;
                    }
                }
                else
                {
                    Volatile.Write(ref awaitingLeaseRelease, 0);
                    disposed = (Volatile.Read(ref owner.leaseState) & LEASE_DISPOSED_BIT) != 0;
                }

                core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                if (disposed)
                {
                    core.SetException(new ObjectDisposedException(nameof(CsvAsyncStreamReader)));
                }
                else
                {
                    core.SetResult(result);
                }
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
            }
        }

        private void CompleteException(Exception exception, bool releaseLease)
        {
            long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
            Volatile.Write(ref publishingState, publishToken);
            try
            {
                if (releaseLease)
                {
                    Volatile.Write(ref awaitingLeaseRelease, 1);
                    if (!owner.TryCompleteActiveOperationAwaitingGetResult())
                    {
                        Volatile.Write(ref awaitingLeaseRelease, 0);
                    }
                }
                else
                {
                    Volatile.Write(ref awaitingLeaseRelease, 0);
                }

                core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                core.SetException(exception);
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
            }
        }

        public bool GetResult(short token)
        {
            bool releaseLease = token == core.Version &&
                Interlocked.CompareExchange(ref awaitingLeaseRelease, 0, 1) == 1;
            try
            {
                bool result = core.GetResult(token);
                owner.ThrowIfDisposed();
                return result;
            }
            finally
            {
                if (releaseLease)
                {
                    owner.ClearAwaitingGetResult();
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => PipeSynchronizationContextContinuation.OnCompleted(ref core, ref syncContextContinuation, continuation, state, token, flags);

        private readonly struct CallbackScope(AsyncRefillDriver owner) : IAsyncStateMachine
        {
            public void MoveNext()
            {
                ExecutionContext? context = owner.callbackExecutionContext;
                owner.callbackExecutionContext = null;
                bool isInlineOnRegisteringThread = Volatile.Read(ref owner.registeringThreadId) == Environment.CurrentManagedThreadId;
                CallbackOutcome outcome;
                if (context is not null && !isInlineOnRegisteringThread)
                {
                    CallbackOutcome previousOutcome = threadCallbackOutcome;
                    threadCallbackOutcome = default;
                    try
                    {
                        ExecutionContext.Run(context, runCallbackInContext, owner);
                        outcome = threadCallbackOutcome;
                    }
                    finally
                    {
                        threadCallbackOutcome = previousOutcome;
                    }
                }
                else
                {
                    owner.OnReadCompletedCore(out outcome);
                }

                switch (outcome.Kind)
                {
                    case CompletionKind.Result:
                        owner.CompleteResult(outcome.Result, outcome.ReleaseLease);
                        break;
                    case CompletionKind.Exception:
                        owner.CompleteException(outcome.Error!, outcome.ReleaseLease);
                        break;
                    case CompletionKind.None:
                    default:
                        break;
                }
            }

            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }
    }

    private void PublishDeferredResultIfLive(bool hasRow)
    {
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
            {
                HasCurrent = false;
                DeferredResult = false;
                return;
            }

            DeferredResult = hasRow;
            HasCurrent = false;
            if (Interlocked.CompareExchange(ref leaseState, state | LEASE_DEFERRED_BIT, state) == state)
            {
                return;
            }
        }
    }

    private void EnterActiveOperation()
    {
        Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
                throw new ObjectDisposedException(nameof(CsvAsyncStreamReader));

            if ((state & (LEASE_ACTIVE_MASK | LEASE_AWAITING_GET_RESULT_BIT)) != 0)
                throw new InvalidOperationException("Concurrent reads on CsvAsyncStreamReader are not supported.");

            if (Interlocked.CompareExchange(ref leaseState, state + 1, state) == state)
                return;
        }
    }

    private bool TryCompleteActiveOperationAwaitingGetResult()
    {
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            bool disposed = (state & LEASE_DISPOSED_BIT) != 0;
            int next = disposed
                ? state - 1
                : ((state - 1) | LEASE_AWAITING_GET_RESULT_BIT);
            if (Interlocked.CompareExchange(ref leaseState, next, state) == state)
            {
                if ((next & (LEASE_DISPOSED_BIT | LEASE_ACTIVE_MASK)) == LEASE_DISPOSED_BIT)
                {
                    HasCurrent = false;
                    DeferredResult = false;
                    ReturnOwnedBuffers();
                }

                return !disposed;
            }
        }
    }

    private void ClearAwaitingGetResult()
        => _ = Interlocked.And(ref leaseState, ~LEASE_AWAITING_GET_RESULT_BIT);

    private void ExitActiveOperation()
    {
        int remaining = Interlocked.Decrement(ref leaseState);
        if ((remaining & (LEASE_DISPOSED_BIT | LEASE_ACTIVE_MASK)) == LEASE_DISPOSED_BIT)
        {
            HasCurrent = false;
            DeferredResult = false;
            ReturnOwnedBuffers();
        }
    }

    private bool TryBeginDispose()
    {
        Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
        while (true)
        {
            int state = Volatile.Read(ref leaseState);
            if ((state & LEASE_DISPOSED_BIT) != 0)
                return false;

            if (Interlocked.CompareExchange(
                ref leaseState,
                (state & ~(LEASE_DEFERRED_BIT | LEASE_AWAITING_GET_RESULT_BIT)) | LEASE_DISPOSED_BIT,
                state) == state)
            {
                if ((state & LEASE_ACTIVE_MASK) == 0)
                {
                    HasCurrent = false;
                    DeferredResult = false;
                    ReturnOwnedBuffers();
                }

                Volatile.Read(ref refillDriver)?.StartFallbackDrainPollIfNeeded();
                return true;
            }
        }
    }

    private void ReturnOwnedBuffers()
    {
        if (cursor is null && Interlocked.Exchange(ref columnEndsBuffer!, null!) is { } rentedEnds)
        {
            ArrayPool<int>.Shared.Return(rentedEnds, clearArray: false);
        }

        cursor?.Dispose();
        if (Interlocked.Exchange(ref buffer!, null!) is { } rentedBuf)
        {
            ReturnBuffer(rentedBuf);
        }
    }

    private void ThrowIfDisposed()
    {
        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
            throw new ObjectDisposedException(nameof(CsvAsyncStreamReader));
    }

    /// <summary>
    /// Asynchronously releases resources used by the reader.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        var scope = new DisposeScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeCore()
    {
        if (!TryBeginDispose())
        {
            Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
            return ValueTask.CompletedTask;
        }

        if (!LeaveOpen)
        {
            ValueTask disposeTask;
            try
            {
                disposeTask = stream.DisposeAsync();
            }
            catch
            {
                Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
                throw;
            }

            if (disposeTask.IsCompletedSuccessfully)
            {
                try
                {
                    disposeTask.GetAwaiter().GetResult();
                }
                finally
                {
                    Volatile.Read(ref refillDriver)?.DrainOrWaitCompletedAbandonedRead();
                }

                return ValueTask.CompletedTask;
            }

            return DisposeStreamSlowAsync(this, disposeTask);
        }

        return ValueTask.CompletedTask;
    }

    private static async ValueTask DisposeStreamSlowAsync(CsvAsyncStreamReader owner, ValueTask disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        finally
        {
            Volatile.Read(ref owner.refillDriver)?.DrainOrWaitCompletedAbandonedRead();
        }
    }

    private struct DisposeScope(CsvAsyncStreamReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private byte[] RentBuffer(int minimumLength)
    {
        int bufferSize = minimumLength;
        int maxBuffer = MaxBufferSize;
        if (bufferSize > maxBuffer)
            bufferSize = maxBuffer;
        return ArrayPool<byte>.Shared.Rent(bufferSize);
    }

    private static void ReturnBuffer(byte[] toReturn)
    {
        ArrayPool<byte>.Shared.Return(toReturn, clearArray: false);
    }

    private static int CalculateMaxBufferSize(int maxRowSize)
    {
        if (maxRowSize >= int.MaxValue - MAX_LINE_ENDING_LENGTH)
            return int.MaxValue;
        return maxRowSize + MAX_LINE_ENDING_LENGTH;
    }
}

