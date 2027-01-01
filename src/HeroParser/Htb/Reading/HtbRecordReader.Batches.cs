using System.Diagnostics.CodeAnalysis;

namespace HeroParser.Htbs.Reading;

public sealed partial class HtbRecordReader<T>
{
    // Size of every record while records can be read together; 0 when each has to be read by itself.
    private int batchedRecordSize;

    /// <summary>Reads the header if necessary and gets whether <see cref="ReadBatch"/> is worth a call.</summary>
    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    internal bool MayReadBatch()
    {
        if (!recordHeaderParsed)
            ParseRecordHeader();
        return batchedRecordSize > 0;
    }

    /// <summary>
    /// Reads records that are completely in the buffer with one call to the binder. Returns 0 when the next record has
    /// to be read with <see cref="Advance"/>, which also reports whatever is wrong with it.
    /// </summary>
    /// <remarks>
    /// Never reads from the stream. The position and record count move past the whole batch, so only callers that keep
    /// the reader to themselves may use it.
    /// </remarks>
    internal int ReadBatch(Span<T> records)
    {
        if (batchedRecordSize == 0)
            return 0;

        var source = BufferedBytes;
        long most = Math.Min(Math.Min(records.Length, source.Length / batchedRecordSize), options.MaxRowCount - RecordsRead);
        if (most <= 0)
            return 0;

        int count;
        try
        {
            count = binder!.ReadFixedSizeRecords(source[..((int)most * batchedRecordSize)], records[..(int)most]);
        }
        catch (Exception)
        {
            // A constructor or property of the record type threw. Nothing is consumed yet, so reading the same records
            // one by one returns those before the failure and handles the failure as usual.
            count = 0;
        }

        if (count == 0)
        {
            // Unsupported by the binder, or the next record needs the usual path. Trying again for each record would
            // cost more than it saves.
            batchedRecordSize = 0;
            return 0;
        }

        SkipBufferedRecords(count, batchedRecordSize);
        return count;
    }

    /// <summary>Counts the records that are completely in the buffer, while records can be read together.</summary>
    private int CountBufferedRecords() => BufferedBytes.Length / batchedRecordSize;

    // Progress reports and skipped rows are handled record by record.
    private int GetBatchedRecordSize()
        => reflectionBinder is null && options.Progress is null && options.SkipRows == 0 ? GetFixedRecordSize(columnTypes) : 0;
}
