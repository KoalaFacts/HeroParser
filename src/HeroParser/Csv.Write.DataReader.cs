using System.Data;
using System.Data.Common;
using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Writing;

namespace HeroParser;

public static partial class Csv
{
    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into a <see cref="TextWriter"/> in CSV format without reflection.
    /// </summary>
    /// <param name="writer">The destination text writer.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional CSV formatting options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="writer"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        TextWriter writer,
        IDataReader reader,
        CsvWriteOptions? options = null,
        bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(reader);

        default(CsvDataReaderExporter).WriteFromDataReader(writer, reader, options, leaveOpen);
    }

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into a <see cref="Stream"/> in CSV format without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional CSV formatting options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        CsvWriteOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);

        default(CsvDataReaderExporter).WriteFromDataReader(stream, reader, options, encoding, leaveOpen);
    }

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> directly to a CSV file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional CSV formatting options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    public static void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        CsvWriteOptions? options = null,
        Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);

        default(CsvDataReaderExporter).WriteFromDataReaderToFile(path, reader, options, encoding);
    }

    /// <summary>
    /// Serializes rows from an <see cref="IDataReader"/> into a CSV string without reflection.
    /// </summary>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional CSV formatting options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <returns>The serialized CSV text.</returns>
    public static string WriteFromDataReaderToText(
        IDataReader reader,
        CsvWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(reader);

        return default(CsvDataReaderExporter).WriteFromDataReaderToText(reader, options);
    }

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> into a <see cref="Stream"/> in CSV format without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional CSV formatting options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        CsvWriteOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);

        return default(CsvDataReaderExporter).WriteFromDataReaderAsync(stream, reader, options, encoding, leaveOpen, cancellationToken);
    }

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> directly to a CSV file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional CSV formatting options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        CsvWriteOptions? options = null,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);

        return default(CsvDataReaderExporter).WriteFromDataReaderToFileAsync(path, reader, options, encoding, cancellationToken);
    }
}
