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

    public T Current => reader is null ? default! : reader.CurrentRecord!;

    object? IEnumerator.Current => Current;

    /// <summary>The first enumeration uses this instance; later ones get their own.</summary>
    public IEnumerator<T> GetEnumerator()
        => Interlocked.Exchange(ref enumeratorTaken, 1) == 0
            ? this
            : new HtbRecordEnumerable<T>(builder, stream, leaveOpen) { enumeratorTaken = 1 };

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool MoveNext()
    {
        if (finished)
            return false;

        try
        {
            reader ??= OpenReader();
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
        reader?.Dispose();
        reader = null;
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
