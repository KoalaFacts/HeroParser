using System.Diagnostics.CodeAnalysis;

namespace HeroParser.Htbs.Reading;

public sealed partial class HtbRecordReader<T>
{
    // Enough records for a useful average size, few enough that a small file wastes little.
    private const int FIRST_LIST_CAPACITY = 32;

    /// <summary>Reads the remaining records into a list.</summary>
    /// <param name="streamLength">The bytes from the start of the header to the end of the stream, if known.</param>
    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    internal List<T> ReadToList(long? streamLength)
    {
        var records = new List<T>(FIRST_LIST_CAPACITY);
        while (Advance())
        {
            if (CurrentRecord is not { } record)
                continue;

            if (records.Count == records.Capacity)
                records.Capacity = EstimateCapacity(records.Count, streamLength);
            records.Add(record);
        }
        return records;
    }

    /// <summary>Estimates the final count from the average size of the records read so far, header included.</summary>
    private int EstimateCapacity(int count, long? streamLength)
    {
        long capacity = count * 2L;
        if (streamLength is { } length)
        {
            long remaining = Math.Max(0, length - BytesRead) / Math.Max(1, BytesRead / RecordsRead);

            // The margin covers records that turn out smaller. Growing by at least a quarter keeps the number of
            // copies low when the average misleads.
            capacity = Math.Max(count + remaining + remaining / 32 + 1, count + count / 4L);
        }

        long most = Math.Max(count + 1L, options.MaxRowCount - (long)options.SkipRows);
        return (int)Math.Min(Math.Min(capacity, most), Array.MaxLength);
    }
}
