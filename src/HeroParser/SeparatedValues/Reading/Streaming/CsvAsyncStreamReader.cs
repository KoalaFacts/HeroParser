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
public sealed partial class CsvAsyncStreamReader : IAsyncDisposable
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
}
