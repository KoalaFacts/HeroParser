using System.Runtime.CompilerServices;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Streaming;

public sealed partial class CsvAsyncStreamReader
{
    /// <summary>
    /// Advances to a row that is already scanned. When it returns <see langword="false"/>, nothing has changed and
    /// <see cref="MoveNextAsync"/> has to be called. Only for an owner that never lets two calls overlap, dispose
    /// included: unlike <see cref="MoveNextAsync"/>, this method does not check for it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMoveNextScanned(CancellationToken cancellationToken)
    {
        if (cursor is null || remainingSkipRows > 0 || leaseState != 0 || cancellationToken.IsCancellationRequested ||
            !cursor.TryTake(out CsvBatchRow row))
        {
            return false;
        }

        if (row.Length > maxRowSize || rowCount >= options.MaxRowCount)
            return EmitBatchRow(row); // throws

        rowCount++;
        currentBatchRow = row;
        currentRowNumber = rowCount;
        currentSourceLineNumber = TrackLineNumbers ? row.SourceLine : rowCount;
        stateFlags |= FLAG_CURRENT_FROM_BATCH | FLAG_HAS_CURRENT;
        return true;
    }

    /// <summary>Gets the fields of the current row for a binder that needs nothing else, if the row allows it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetPlainFields(out CsvPlainFields fields, out int columnCount, out int quote)
    {
        if (CurrentFromBatch)
        {
            columnCount = currentBatchRow.ColumnCount;
            return cursor!.TryGetPlainFields(buffer, currentBatchRow.RowStart, currentBatchRow.EndsStart, out fields, out quote);
        }

        fields = default;
        columnCount = 0;
        quote = -1;
        return false;
    }
}
