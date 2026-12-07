using System.Data;
using HeroParser.Conversion;

namespace HeroParser.FixedWidths.Writing;

/// <summary>
/// Plans sequential forward-only reads and resolves column ordinals across potentially reordered or duplicated fixed-width column mappings.
/// </summary>
internal readonly struct FixedWidthDataReaderReadPlan
{
    internal bool NeedsBufferedRead { get; }
    internal int[] UniqueOrdinals { get; }
    internal int[] LayoutToSlot { get; }

    private FixedWidthDataReaderReadPlan(bool needsBufferedRead, int[] uniqueOrdinals, int[] layoutToSlot)
    {
        NeedsBufferedRead = needsBufferedRead;
        UniqueOrdinals = uniqueOrdinals;
        LayoutToSlot = layoutToSlot;
    }

    internal static FixedWidthDataReaderReadPlan Create(int[] ordinals)
    {
        bool strictlyIncreasing = true;
        int lastOrdinal = -1;
        for (int i = 0; i < ordinals.Length; i++)
        {
            int ordinal = ordinals[i];
            if (ordinal < 0)
                continue;

            if (ordinal <= lastOrdinal)
            {
                strictlyIncreasing = false;
                break;
            }
            lastOrdinal = ordinal;
        }

        if (strictlyIncreasing)
            return new FixedWidthDataReaderReadPlan(false, [], []);

        var uniqueList = new List<int>(ordinals.Length);
        for (int i = 0; i < ordinals.Length; i++)
        {
            int ordinal = ordinals[i];
            if (ordinal >= 0 && !uniqueList.Contains(ordinal))
                uniqueList.Add(ordinal);
        }
        uniqueList.Sort();
        int[] uniqueOrdinals = [.. uniqueList];

        var layoutToSlot = new int[ordinals.Length];
        for (int i = 0; i < ordinals.Length; i++)
            layoutToSlot[i] = ordinals[i] < 0 ? -1 : Array.BinarySearch(uniqueOrdinals, ordinals[i]);

        return new FixedWidthDataReaderReadPlan(true, uniqueOrdinals, layoutToSlot);
    }

    internal static void ValidateColumns(IReadOnlyList<FixedWidthFieldDefinition> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
            throw new ArgumentException("At least one column definition is required.", nameof(columns));
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i] is null)
                throw new ArgumentException($"Column definition at index {i} cannot be null.", nameof(columns));
        }
    }

    internal static int[] ResolveColumnOrdinals(IDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns)
    {
        int fieldCount = reader.FieldCount;
        var ordinals = new int[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            string targetName = columns[i].Name;
            int found = -1;
            for (int j = 0; j < fieldCount; j++)
            {
                if (string.Equals(reader.GetName(j), targetName, StringComparison.Ordinal))
                {
                    found = j;
                    break;
                }
            }

            if (found < 0)
            {
                int caseInsensitiveMatches = 0;
                for (int j = 0; j < fieldCount; j++)
                {
                    if (string.Equals(reader.GetName(j), targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (caseInsensitiveMatches == 0)
                            found = j;
                        caseInsensitiveMatches++;
                    }
                }

                if (caseInsensitiveMatches > 1)
                    throw new InvalidOperationException(
                        $"Column '{targetName}' matches multiple DataReader columns case-insensitively. Specify the exact column name.");
            }

            ordinals[i] = found;
        }
        return ordinals;
    }
}
