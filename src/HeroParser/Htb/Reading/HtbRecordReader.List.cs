using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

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
        while (true)
        {
            int count = records.Count;
            if (count < records.Capacity && MayReadBatch() && CountBufferedRecords() is > 0 and var buffered)
            {
                // Fills the list directly. Slots that stay empty are cut off again, which clears them, so take only
                // as many as there are records in the buffer.
                CollectionsMarshal.SetCount(records, Math.Min(records.Capacity, count + buffered));
                int read = ReadBatch(CollectionsMarshal.AsSpan(records)[count..]);
                CollectionsMarshal.SetCount(records, count + read);
                if (read > 0)
                    continue;
            }

            if (!Advance())
                break;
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
