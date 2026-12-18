using System.Runtime.CompilerServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser;

public sealed partial class CsvPipeSequenceReader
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
    /// <see cref="CsvPipeRowBatch.MoveNext"/> call, and the whole batch becomes invalid on the next
    /// <see cref="MoveNextAsync"/> call or disposal. Cancellation is observed at asynchronous advances;
    /// a batch already returned is consumed synchronously. A batch value is single-use; enumerate it
    /// once and call <see cref="MoveNextAsync"/> after exhaustion to continue.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    /// No current row is available. Call <see cref="MoveNextAsync"/> first.
    /// </exception>
    public CsvPipeRowBatch CurrentBatch
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ThrowIfDisposed();
            if (!HasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            return new CsvPipeRowBatch(this);
        }
    }

    /// <summary>
    /// Takes the next pending row from the current scan-ahead batch, applying the same row-size,
    /// row-count and skip bookkeeping as <see cref="MoveNextAsync"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryTakePendingBatchRow()
    {
        ThrowIfDisposed();
        if (cursor is null || !CurrentFromBatch)
            return false;

        if (!cursor.TryTake(out var batchRow))
            return false;

        if ((options.MaxRowSize is { } maxRowSize && batchRow.Length > maxRowSize) ||
            rowNumber >= options.MaxRowCount)
        {
            _ = HandleBatchRowLimit(batchRow);
            return false;
        }

        rowNumber++;
        if (remainingSkipRows > 0)
        {
            remainingSkipRows--;
            return TakePendingBatchRowSlow();
        }

        CurrentFromBatch = true;
        currentBatchRow = batchRow;
        currentRowNumber = rowNumber;
        currentSourceLineNumber = TrackLineNumbers ? batchRow.SourceLine : rowNumber;
        HasCurrent = true;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TakePendingBatchRowSlow()
    {
        while (cursor!.TryTake(out var batchRow))
        {
            if ((options.MaxRowSize is { } maxRowSize && batchRow.Length > maxRowSize) ||
                rowNumber >= options.MaxRowCount)
            {
                _ = HandleBatchRowLimit(batchRow);
                return false;
            }

            if (EmitBatchRowFast(batchRow))
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool HandleBatchRowLimit(CsvBatchRow batchRow)
    {
        HasCurrent = false;
        try
        {
            return EmitBatchRow(batchRow);
        }
        catch (CsvException)
        {
            SuppressCleanupFailure = true;
            throw;
        }
    }
}
