using System.Data;
using System.Data.Common;
using System.Text;
using HeroParser.Conversion;
using HeroParser.FixedWidths.Writing;

namespace HeroParser;

public static partial class FixedWidth
{
    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into a <see cref="TextWriter"/> in fixed-width format without reflection.
    /// </summary>
    /// <param name="writer">The destination text writer.</param>
    /// <param name="reader">The source data reader providing columns and rows.</param>
    /// <param name="columns">The fixed-width field layout definitions.</param>
    /// <param name="options">Optional fixed-width formatting options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="writer"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        TextWriter writer,
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options = null,
        bool leaveOpen = true)
        => new FixedWidthDataReaderExporter().Write(writer, reader, columns, options, leaveOpen);

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into a <see cref="Stream"/> in fixed-width format without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The source data reader providing columns and rows.</param>
    /// <param name="columns">The fixed-width field layout definitions.</param>
    /// <param name="options">Optional fixed-width formatting options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true)
        => new FixedWidthDataReaderExporter().Write(stream, reader, columns, options, encoding, leaveOpen);

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> directly to a fixed-width file (including transparent <c>.gz</c>, <c>.br</c>, and <c>.zst</c>/<c>.zstd</c> compression) without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The source data reader providing columns and rows.</param>
    /// <param name="columns">The fixed-width field layout definitions.</param>
    /// <param name="options">Optional fixed-width formatting options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    public static void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options = null,
        Encoding? encoding = null)
        => new FixedWidthDataReaderExporter().WriteToFile(path, reader, columns, options, encoding);

    /// <summary>
    /// Serializes rows from an <see cref="IDataReader"/> into a fixed-width string without reflection.
    /// </summary>
    /// <param name="reader">The source data reader providing columns and rows.</param>
    /// <param name="columns">The fixed-width field layout definitions.</param>
    /// <param name="options">Optional fixed-width formatting options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <returns>The serialized fixed-width text.</returns>
    public static string WriteFromDataReaderToText(
        IDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options = null)
        => new FixedWidthDataReaderExporter().WriteToText(reader, columns, options);

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> into a <see cref="Stream"/> in fixed-width format without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="columns">The fixed-width field layout definitions.</param>
    /// <param name="options">Optional fixed-width formatting options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    public static ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
        => new FixedWidthDataReaderExporter().WriteAsync(stream, reader, columns, options, encoding, leaveOpen, cancellationToken);

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> directly to a fixed-width file (including transparent <c>.gz</c>, <c>.br</c>, and <c>.zst</c>/<c>.zstd</c> compression) without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="columns">The fixed-width field layout definitions.</param>
    /// <param name="options">Optional fixed-width formatting options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    public static ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        FixedWidthWriteOptions? options = null,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
        => new FixedWidthDataReaderExporter().WriteToFileAsync(path, reader, columns, options, encoding, cancellationToken);
}
