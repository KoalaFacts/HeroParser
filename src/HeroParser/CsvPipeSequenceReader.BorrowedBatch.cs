using System.Runtime.CompilerServices;
using HeroParser.SeparatedValues.Core;

namespace HeroParser;

public sealed partial class CsvPipeSequenceReader
{
    /// <summary>
    /// Fills <paramref name="destination"/> with pending trusted cursor rows as borrowed <see cref="CsvPipeRow"/> values.
    /// </summary>
    /// <returns>The number of rows written. A limit error is reported through <paramref name="limitError"/>
    /// after the rows before the offending row have been written.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int TakeBorrowedRowBatch(Span<CsvPipeRow> destination, out CsvException? limitError)
    {
        limitError = null;
        if (destination.IsEmpty)
            return 0;

        if (Volatile.Read(ref lifecycleState) == STATE_DISPOSED ||
            !BufferedIsTrustedMemory ||
            auxState is { HasDeferredResult: true } ||
            cursor is null)
        {
            return 0;
        }

        HasCurrent = false;
        CurrentFromBatch = false;

        int count = 0;
        while (count < destination.Length && cursor.TryTake(out var batchRow))
        {
            if ((options.MaxRowSize is { } maxRowSize && batchRow.Length > maxRowSize) ||
                rowNumber >= options.MaxRowCount)
            {
                limitError = CreateBatchLimitError(batchRow.Length);
                return count;
            }

            rowNumber++;
            if (remainingSkipRows > 0)
            {
                remainingSkipRows--;
                continue;
            }

            destination[count++] = new CsvPipeRow(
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
        }

        return count;
    }
}
