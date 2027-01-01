using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace HeroParser.Htbs.Reading;

/// <summary>
/// The records of an HTB stream. Behaves like an iterator method: it does nothing before the first
/// <see cref="MoveNext"/>, and closes the reader at the end, on an error, and on <see cref="Dispose"/>.
/// </summary>
/// <remarks>An iterator method would copy every record into a field of its own and add a call for each record.</remarks>
[RequiresUnreferencedCode("Reflection-based HTB deserialization is not Native AOT-safe.")]
internal sealed class HtbRecordEnumerable<T>(HtbRecordReaderBuilder<T> builder, Stream stream, bool leaveOpen)
    : IEnumerable<T>, IEnumerator<T>
    where T : new()
{
    private HtbRecordReader<T>? reader;
    private int enumeratorTaken;
    private bool finished;

    // Records read together, for types with only fixed-size values. Empty for all others.
    private const int BATCH_SIZE = 64;
    private T[]? batch;
    private int batchCount;
    private int batchPosition;

    public T Current => batchCount > 0 ? batch![batchPosition] : reader is null ? default! : reader.CurrentRecord!;

    object? IEnumerator.Current => Current;

    /// <summary>The first enumeration uses this instance; later ones get their own.</summary>
    public IEnumerator<T> GetEnumerator()
        => Interlocked.Exchange(ref enumeratorTaken, 1) == 0
            ? this
            : new HtbRecordEnumerable<T>(builder, stream, leaveOpen) { enumeratorTaken = 1 };

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool MoveNext()
    {
        if (batchPosition + 1 < batchCount)
        {
            batchPosition++;
            return true;
        }

        if (finished)
            return false;

        try
        {
            reader ??= OpenReader();
            if (TryStartBatch(reader))
                return true;

            while (reader.Advance())
            {
                if (reader.CurrentRecord is not null)
                    return true;
            }
        }
        catch
        {
            Dispose();
            throw;
        }

        Dispose();
        return false;
    }

    public void Reset() => throw new NotSupportedException();

    public void Dispose()
    {
        finished = true;
        batch = null;
        batchCount = 0;
        reader?.Dispose();
        reader = null;
    }

    private bool TryStartBatch(HtbRecordReader<T> source)
    {
        batchPosition = 0;
        batchCount = source.MayReadBatch() ? source.ReadBatch(batch ??= new T[BATCH_SIZE]) : 0;
        return batchCount > 0;
    }

    private HtbRecordReader<T> OpenReader()
    {
        var options = builder.BuildOptions();

        // Construct the reader before validating so an owned stream (leaveOpen: false) is
        // disposed when validation fails.
        var opened = new HtbRecordReader<T>(stream, options, leaveOpen);
        try
        {
            options.Validate();
            return opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }
}
