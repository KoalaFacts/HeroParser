using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using HeroParser.Htbs.Reading;

namespace HeroParser.Htbs.Records;

/// <summary>
/// Interface for High-Throughput Tabular Binary (HTB) binders that map binary columns directly to records.
/// </summary>
/// <typeparam name="T">The record type to bind to.</typeparam>
public interface IHtbBinder<T> where T : new()
{
    /// <summary>
    /// Checks if a column at the specified index is bound to a record property.
    /// </summary>
    bool IsColumnBound(int columnIndex);

    /// <summary>
    /// Binds a column value from the reader directly to the record property.
    /// </summary>
    void BindField(T instance, int columnIndex, HtbRecordReader<T> reader, bool isNull);

    /// <summary>
    /// Binds a column value asynchronously from the reader directly to the record property.
    /// </summary>
    ValueTask BindFieldAsync(T instance, int columnIndex, HtbRecordReader<T> reader, bool isNull);

    /// <summary>
    /// Validates a fully bound record instance after all columns of the row have been read.
    /// </summary>
    /// <param name="instance">The bound record instance to validate.</param>
    void ValidateRecord(T instance) { }

    /// <summary>
    /// Reads every column of one record in a single call. Generated binders implement this for files whose
    /// columns are exactly the record's columns in the same order.
    /// </summary>
    /// <param name="reader">The reader, positioned on the first column value of the record.</param>
    /// <param name="nullMask">The record's null bitmask, one bit per file column.</param>
    /// <param name="record">The record read, when this returns <see langword="true"/>.</param>
    /// <returns>
    /// <see langword="false"/>, with nothing consumed, when the file has to be bound column by column.
    /// The answer is the same for every record of a file.
    /// </returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    bool TryReadRecord(HtbRecordReader<T> reader, ReadOnlySpan<byte> nullMask, [MaybeNullWhen(false)] out T record)
    {
        record = default;
        return false;
    }

    /// <summary>
    /// Creates records from the bytes of consecutive records that have only fixed-size values. For source-generated
    /// binders; the default implementation reads nothing, and application code does not need to call it.
    /// </summary>
    /// <param name="source">Complete records only, each with its null bitmask first.</param>
    /// <param name="records">Receives the records.</param>
    /// <returns>
    /// The number of records created. It is smaller than the number in <paramref name="source"/> when the next one
    /// has a null or an invalid value, and 0 when the binder doesn't support reading them together.
    /// </returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    int ReadFixedSizeRecords(ReadOnlySpan<byte> source, Span<T> records) => 0;
}
