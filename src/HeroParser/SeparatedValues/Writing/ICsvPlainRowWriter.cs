using System.ComponentModel;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// A source-generated writer that can write whole rows into the buffer of a <see cref="CsvStreamWriter"/>.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ICsvPlainRowWriter<T>
{
    /// <summary>
    /// Writes records until one of them needs <see cref="ICsvSourceWriter{T}.WriteRecord"/>, because of its values or
    /// the options, or until the buffer is full. Each written row ends with <see cref="CsvStreamWriter.EndPlainRow"/>.
    /// </summary>
    /// <param name="writer">The writer.</param>
    /// <param name="records">The records.</param>
    void WritePlainRecords(CsvStreamWriter writer, ReadOnlySpan<T> records);
}
