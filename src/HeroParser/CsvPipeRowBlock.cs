namespace HeroParser;

/// <summary>
/// A borrowed block of <see cref="CsvPipeRow"/> rows read from a <see cref="System.IO.Pipelines.PipeReader"/>.
/// </summary>
/// <remarks>
/// <para>
/// Yielded by <see cref="Csv.ReadFromPipeReaderBlocksAsync(System.IO.Pipelines.PipeReader, SeparatedValues.Core.CsvReadOptions?, CancellationToken)"/>.
/// Rows borrow the active pipe/pooled buffer and are only valid until the next asynchronous enumeration step
/// or enumerator disposal. Copy anything you need to keep (for example with <see cref="CsvPipeRow.Clone"/>).
/// </para>
/// <para>
/// The underlying block array is reused by the enumerator; do not store a block beyond the current iteration.
/// </para>
/// </remarks>
public readonly struct CsvPipeRowBlock
{
    private readonly CsvPipeRow[]? rows;
    private readonly int count;

    internal CsvPipeRowBlock(CsvPipeRow[] rows, int count)
    {
        this.rows = rows;
        this.count = count;
    }

    /// <summary>Gets the number of rows in this block.</summary>
    public int Count => count;

    /// <summary>Gets whether this block contains no rows.</summary>
    public bool IsEmpty => count == 0;

    /// <summary>Gets the borrowed rows in this block.</summary>
    public ReadOnlySpan<CsvPipeRow> Span
        => rows is null ? default : rows.AsSpan(0, count);

    /// <summary>Gets the borrowed rows in this block as a memory view.</summary>
    public ReadOnlyMemory<CsvPipeRow> Rows
        => rows is null ? default : rows.AsMemory(0, count);

    /// <summary>Gets the row at the specified index.</summary>
    public CsvPipeRow this[int index] => Span[index];
}
