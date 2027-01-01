namespace HeroParser.Comparisons;

/// <summary>One timed operation of one library.</summary>
internal sealed record Contender(string Operation, string Library, Action Run);

/// <summary>A set of libraries doing the same work on the same data.</summary>
internal abstract class Comparison : IDisposable
{
    /// <summary>Prepares the data, checks every library's result, and returns the operations to time.</summary>
    public abstract IReadOnlyList<Contender> Prepare(int rows);

    public virtual void Dispose()
    {
    }
}

/// <summary>Reads and writes one record type in one format.</summary>
internal abstract class RecordComparison<T, TShape> : Comparison
    where T : class, new()
    where TShape : struct, IRecordShape<T>
{
    // Storing each record keeps the JIT from removing its creation.
    private T? last;

    protected T[] Records { get; private set; } = [];

    /// <summary>The file that every library reads.</summary>
    protected byte[] Data { get; set; } = [];

    /// <summary>Output buffer that all writers reuse, so growing it isn't part of the measurement.</summary>
    protected MemoryStream Output { get; } = new(1 << 20);

    protected MemoryStream Input() => new(Data, writable: false);

    public sealed override IReadOnlyList<Contender> Prepare(int rows)
    {
        Records = [.. Enumerable.Range(0, rows).Select(TShape.Create)];
        return Prepare();
    }

    protected abstract IReadOnlyList<Contender> Prepare();

    protected void Consume(T record) => last = record;

    protected void Consume(IEnumerable<T> records)
    {
        foreach (var record in records)
            last = record;
    }

    protected MemoryStream ResetOutput()
    {
        Output.SetLength(0);
        return Output;
    }

    /// <summary>Runs a writer and returns what it wrote.</summary>
    protected byte[] Written(Action write)
    {
        write();
        return Output.ToArray();
    }

    protected void Check(string who, IEnumerable<T> actual, bool rounded = false)
    {
        int i = 0;
        foreach (var record in actual)
        {
            if (i >= Records.Length || !TShape.Same(Records[i], record, rounded))
                throw new InvalidOperationException($"{who}: record {i} differs from the source.");
            i++;
        }
        if (i != Records.Length)
            throw new InvalidOperationException($"{who}: {i} records instead of {Records.Length}.");
    }

    /// <summary>Checks a timed reader by the last record it produced.</summary>
    protected void CheckLast(string who, Action read, bool rounded = false)
    {
        last = null;
        read();
        if (last is null || !TShape.Same(Records[^1], last, rounded))
            throw new InvalidOperationException($"{who}: the last record differs from the source.");
    }

    /// <summary>Path of a file holding <see cref="Data"/>, for the readers that open a file.</summary>
    protected string DataFile { get; } = Path.Combine(Path.GetTempPath(), $"heroparser-comparison-{Guid.NewGuid():N}");

    protected FileStream OpenDataFile() => new(DataFile, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);

    public override void Dispose()
    {
        Output.Dispose();
        File.Delete(DataFile);
    }

    protected static IEnumerable<Range> Lines(byte[] data)
    {
        for (int start = 0; start < data.Length;)
        {
            int end = Array.IndexOf(data, (byte)'\n', start);
            yield return start..end;
            start = end + 1;
        }
    }
}
