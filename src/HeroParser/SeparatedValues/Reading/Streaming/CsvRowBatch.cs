using System.Runtime.CompilerServices;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.SeparatedValues.Reading.Streaming;

/// <summary>
/// Synchronously enumerates the current row and any additional rows already buffered by a
/// <see cref="CsvAsyncStreamReader"/>.
/// </summary>
/// <remarks>
/// <para>
/// Obtain this from <see cref="CsvAsyncStreamReader.CurrentBatch"/> after
/// <see cref="CsvAsyncStreamReader.MoveNextAsync"/> returns <see langword="true"/>. The first row is the
/// reader's current row; the remaining rows come from the same scanned batch without another
/// asynchronous call or per-row lifecycle check.
/// </para>
/// <para>
/// Rows are borrowed from the reader's pooled buffer. Each row is valid only until the next call to
/// <see cref="MoveNext"/> on this batch, and the whole batch becomes invalid on the next
/// <see cref="CsvAsyncStreamReader.MoveNextAsync"/> call or disposal. This ref struct cannot be stored
/// in a heap object, captured by an async or iterator method, or used across threads.
/// </para>
/// <para>
/// A batch value is single-use: <see cref="GetEnumerator"/> returns a copy that advances the shared
/// reader, so enumerating the same value again or re-reading
/// <see cref="CsvAsyncStreamReader.CurrentBatch"/> after exhaustion starts from the reader's current
/// row rather than replaying the original batch.
/// </para>
/// </remarks>
public ref struct CsvRowBatch
{
    private readonly CsvAsyncStreamReader? reader;
    private bool firstPending;
    private bool finished;

    internal CsvRowBatch(CsvAsyncStreamReader reader)
    {
        this.reader = reader;
        firstPending = true;
    }

    /// <summary>Gets the current row in the batch.</summary>
    /// <remarks>The value is only valid after <see cref="MoveNext"/> returns <see langword="true"/>.</remarks>
    public readonly CsvRow<byte> Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => reader is null ? default : reader.Current;
    }

    /// <summary>Returns this instance so it can be consumed by <c>foreach</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly CsvRowBatch GetEnumerator() => this;

    /// <summary>
    /// Advances to the next row in this batch, without asynchronous I/O or a reader lifecycle transition.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a row was produced; <see langword="false"/> when this buffered batch
    /// is exhausted. Call <see cref="CsvAsyncStreamReader.MoveNextAsync"/> to continue with the next batch.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (firstPending)
        {
            firstPending = false;
            return true;
        }

        if (finished || reader is null)
            return false;

        if (reader.TryTakePendingBatchRow())
            return true;

        finished = true;
        return false;
    }
}
