using System.Runtime.InteropServices;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvRecordWriter<T>
{
    // After a record that the generated writer leaves to the general way, more like it may follow. Trying each of them
    // first would cost time, so the number of records without a try doubles up to this limit.
    private const int MAX_RECORDS_WITHOUT_TRY = 32;

    /// <summary>Gets the records of an array or a list, which can be written without an enumerator.</summary>
    private static bool TryGetSpan(IEnumerable<T> records, out ReadOnlySpan<T> span)
    {
        if (records is T[] array)
        {
            span = new ReadOnlySpan<T>(array);
            return true;
        }

        // Not for a class derived from List<T>, which can enumerate something else.
        if (records.GetType() == typeof(List<T>))
        {
            span = CollectionsMarshal.AsSpan((List<T>)records);
            return true;
        }

        span = default;
        return false;
    }

    private void WriteRecordsFromSpan(CsvStreamWriter writer, ReadOnlySpan<T> records, int firstRowNumber)
    {
        var tries = new BatchTries();
        int written = 0;
        while (written < records.Length)
        {
            written += WriteBatch(writer, records[written..], written, firstRowNumber, ref tries);
            ReportProgress(written, writer.CharsWritten);
        }
    }

    // The span is taken again for each batch, because an async method can't keep it.
    private async ValueTask<int> WriteRecordsFromSpanAsync(CsvAsyncStreamWriter writer, IEnumerable<T> records, int firstRowNumber, CancellationToken cancellationToken)
    {
        var tries = new BatchTries();
        int written = 0;
        while (TryGetSpan(records, out var span) && written < span.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rowWriter = writer.LendBuffer();
            try
            {
                written += WriteBatch(rowWriter, span[written..], written, firstRowNumber, ref tries);
            }
            finally
            {
                writer.TakeBufferBack(rowWriter);
            }

            await writer.FlushNearlyFullBufferAsync(cancellationToken).ConfigureAwait(false);
            ReportProgress(written, writer.CharsWritten);
        }

        return written;
    }

    /// <summary>
    /// Writes at least one record, and more in one step when the generated writer can. Stops where progress has to be
    /// reported, and returns the number of records.
    /// </summary>
    private int WriteBatch(CsvStreamWriter writer, ReadOnlySpan<T> records, int writtenBefore, int firstRowNumber, ref BatchTries tries)
    {
        if (writerOptions.MaxRowCount is { } maxRows)
        {
            if (writtenBefore >= maxRows)
                throw CreateTooManyRowsException(maxRows);
            records = records[..Math.Min(records.Length, maxRows - writtenBefore)];
        }

        if (writerOptions.WriteProgress is not null)
        {
            int interval = writerOptions.WriteProgressIntervalRows;
            records = records[..Math.Min(records.Length, interval - (writtenBefore % interval))];
        }

        if (plainRowWriter is not null && !hasOtherRules && tries.IsDue())
        {
            int count = TryWritePlain(plainRowWriter, writer, records);
            tries.Add(count);
            if (count > 0)
                return count;
        }

        WriteRecordInternal(writer, records[0], firstRowNumber + writtenBefore);
        return 1;
    }

    /// <summary>Lets the generated writer write records up to the first one that needs the general way, and returns their number.</summary>
    private int TryWritePlain(ICsvPlainRowWriter<T> generated, CsvStreamWriter writer, ReadOnlySpan<T> records)
    {
        long before = writer.PlainRowsWritten;
        try
        {
            generated.WritePlainRecords(writer, records);
        }
        catch (Exception ex) when (ex is not CsvException)
        {
            // A getter failed. It fails again in the general way, which reports it.
        }

        int written = (int)(writer.PlainRowsWritten - before);
        if (written > 0)
            writer.FlushAfterPlainRows(accessors.Length);
        return written;
    }

    private void ReportProgress(int written, long charsWritten)
    {
        if (writerOptions.WriteProgress is { } progress && written % writerOptions.WriteProgressIntervalRows == 0)
            progress.Report(new CsvWriteProgress { RowsWritten = written, BytesWritten = charsWritten });
    }

    private static CsvException CreateTooManyRowsException(int maxRows)
        => new(CsvErrorCode.TooManyRows, $"Exceeded maximum row count of {maxRows}");

    /// <summary>Decides when the generated writer gets the next try after records that it could not write.</summary>
    private struct BatchTries
    {
        private int remaining;
        private int pause;

        internal bool IsDue() => remaining == 0 || --remaining == 0;

        internal void Add(int written)
        {
            pause = written > 0 ? 0 : Math.Clamp(pause * 2, 1, MAX_RECORDS_WITHOUT_TRY);
            remaining = pause;
        }
    }
}
