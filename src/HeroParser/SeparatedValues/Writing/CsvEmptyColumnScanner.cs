namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// Scans materialized records to determine which columns contain at least one non-empty value
/// when empty-column exclusion is enabled globally or per column.
/// </summary>
internal sealed class CsvEmptyColumnScanner(bool globalExclude, bool[] columnExcludeFlags)
{
    internal bool NeedsScan { get; } = ComputeNeedsScan(globalExclude, columnExcludeFlags);

    internal static bool IsValueEmpty(object? value)
    {
        if (value is null)
            return true;
        if (value is string s)
            return s.Length == 0;
        if (value.GetType().IsValueType)
            return false; // Boxed value types (int, DateTime, etc.) never have empty ToString()
        var str = value.ToString();
        return str is null or { Length: 0 };
    }

    internal int[] ScanForNonEmptyColumns<T>(IReadOnlyList<T> records, Func<T, int, object?> getColumnValue)
    {
        int columnCount = columnExcludeFlags.Length;
        var isCandidate = new bool[columnCount];
        int candidateCount = 0;

        for (int i = 0; i < columnCount; i++)
        {
            isCandidate[i] = globalExclude || columnExcludeFlags[i];
            if (isCandidate[i])
                candidateCount++;
        }

        if (candidateCount == 0)
            return [];

        var hasNonEmpty = new bool[columnCount];
        int resolvedCandidateCount = 0;
        bool anyRecordScanned = false;

        foreach (var record in records)
        {
            if (record is null)
                continue;

            anyRecordScanned = true;

            for (int i = 0; i < columnCount; i++)
            {
                if (!isCandidate[i] || hasNonEmpty[i])
                    continue;

                object? value;
                try
                {
                    value = getColumnValue(record, i);
                }
                catch
                {
                    // Failed getter -> treat as empty for scan purposes
                    continue;
                }

                if (!IsValueEmpty(value))
                {
                    hasNonEmpty[i] = true;
                    resolvedCandidateCount++;
                    if (resolvedCandidateCount == candidateCount)
                        return [];
                }
            }
        }

        if (!anyRecordScanned)
            return [];

        int includeCount = 0;
        for (int i = 0; i < columnCount; i++)
        {
            if (!isCandidate[i] || hasNonEmpty[i])
                includeCount++;
        }

        if (includeCount == columnCount)
            return [];

        if (includeCount == 0)
            return [-1];

        var indices = new int[includeCount];
        int idx = 0;
        for (int i = 0; i < columnCount; i++)
        {
            if (!isCandidate[i] || hasNonEmpty[i])
                indices[idx++] = i;
        }
        return indices;
    }

    private static bool ComputeNeedsScan(bool globalExclude, bool[] columnExcludeFlags)
    {
        if (globalExclude)
            return true;

        for (int i = 0; i < columnExcludeFlags.Length; i++)
        {
            if (columnExcludeFlags[i])
                return true;
        }

        return false;
    }
}
