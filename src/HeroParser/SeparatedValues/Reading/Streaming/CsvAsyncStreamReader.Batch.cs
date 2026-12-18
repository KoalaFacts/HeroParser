using System.Runtime.CompilerServices;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Streaming;

public sealed partial class CsvAsyncStreamReader
{
    /// <summary>
    /// Gets a synchronous enumerable over the current row and any additional rows already buffered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call this after <see cref="MoveNextAsync"/> returns <see langword="true"/>. The batch starts with
    /// the current row and then yields the remaining scanned rows in the same buffered window without
    /// another asynchronous call or per-row lifecycle check. Call <see cref="MoveNextAsync"/> again after
    /// the batch is exhausted to refill the buffer and continue.
    /// </para>
    /// <para>
    /// The rows are borrowed views over the reader's buffer: each row is valid only until the next
    /// <see cref="CsvRowBatch.MoveNext"/> call, and the whole batch becomes invalid on the next
    /// <see cref="MoveNextAsync"/> call or disposal. Cancellation is observed at asynchronous advances;
    /// a batch already returned is consumed synchronously. A batch value is single-use; enumerate it
    /// once and call <see cref="MoveNextAsync"/> after exhaustion to continue.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    /// No current row is available. Call <see cref="MoveNextAsync"/> first.
    /// </exception>
    public CsvRowBatch CurrentBatch
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ThrowIfDisposed();
            if (!HasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            return new CsvRowBatch(this);
        }
    }

    /// <summary>
    /// Takes the next pending row from the current scan-ahead batch, applying the same row-size,
    /// row-count and skip bookkeeping as <see cref="MoveNextAsync"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryTakePendingBatchRow()
    {
        if (cursor is null || !CurrentFromBatch)
            return false;

        if ((Volatile.Read(ref leaseState) & LEASE_DISPOSED_BIT) != 0)
            throw new ObjectDisposedException(nameof(CsvAsyncStreamReader));

        if (!cursor.TryTake(out var pendingRow))
            return false;

        if (pendingRow.Length > maxRowSize || rowCount >= options.MaxRowCount)
        {
            _ = HandlePendingBatchRowLimit(pendingRow);
            return false;
        }

        rowCount++;
        if (remainingSkipRows > 0)
        {
            remainingSkipRows--;
            return TakePendingBatchRowSlow();
        }

        byte[] currentBuffer = buffer ?? throw new ObjectDisposedException(nameof(CsvAsyncStreamReader));

        CurrentFromBatch = true;
        currentBatchRow = pendingRow;
        currentRowNumber = rowCount;
        currentSourceLineNumber = TrackLineNumbers ? pendingRow.SourceLine : rowCount;
        int rowEnd = cursor.WindowBase + pendingRow.RowEnd;
        CurrentHadLineEnding = rowEnd < length && currentBuffer[rowEnd] is ((byte)'\r' or (byte)'\n');
        HasCurrent = true;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TakePendingBatchRowSlow()
    {
        while (cursor!.TryTake(out var pendingRow))
        {
            if (pendingRow.Length > maxRowSize || rowCount >= options.MaxRowCount)
            {
                _ = HandlePendingBatchRowLimit(pendingRow);
                return false;
            }

            rowCount++;
            if (remainingSkipRows > 0)
            {
                remainingSkipRows--;
                continue;
            }

            byte[] currentBuffer = buffer ?? throw new ObjectDisposedException(nameof(CsvAsyncStreamReader));

            CurrentFromBatch = true;
            currentBatchRow = pendingRow;
            currentRowNumber = rowCount;
            currentSourceLineNumber = TrackLineNumbers ? pendingRow.SourceLine : rowCount;
            int rowEnd = cursor.WindowBase + pendingRow.RowEnd;
            CurrentHadLineEnding = rowEnd < length && currentBuffer[rowEnd] is ((byte)'\r' or (byte)'\n');
            HasCurrent = true;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool HandlePendingBatchRowLimit(CsvBatchRow pendingRow)
    {
        HasCurrent = false;
        // EmitBatchRow throws the same limit exception as the per-row path.
        return EmitBatchRow(pendingRow);
    }
}
