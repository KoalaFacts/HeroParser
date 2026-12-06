using System.Data;
using System.Data.Common;
using HeroParser.JsonLines.Writing;

namespace HeroParser;

public static partial class Jsonl
{
    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into a <see cref="Stream"/> as UTF-8 JSONL objects without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional JSONL writer options; defaults to <see cref="JsonlWriteOptions.Default"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        JsonlWriteOptions? options = null,
        bool leaveOpen = true)
        => new JsonlDataReaderExporter().Write(stream, reader, options, leaveOpen);

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> directly to a JSONL file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional JSONL writer options; defaults to <see cref="JsonlWriteOptions.Default"/>.</param>
    public static void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        JsonlWriteOptions? options = null)
        => new JsonlDataReaderExporter().WriteToFile(path, reader, options);

    /// <summary>
    /// Serializes rows from an <see cref="IDataReader"/> into a JSONL string without reflection.
    /// </summary>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional JSONL writer options; defaults to <see cref="JsonlWriteOptions.Default"/>.</param>
    /// <returns>The serialized JSONL text.</returns>
    public static string WriteFromDataReaderToText(
        IDataReader reader,
        JsonlWriteOptions? options = null)
        => new JsonlDataReaderExporter().WriteToText(reader, options);

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> into a <see cref="Stream"/> as UTF-8 JSONL objects without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional JSONL writer options; defaults to <see cref="JsonlWriteOptions.Default"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        JsonlWriteOptions? options = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
        => new JsonlDataReaderExporter().WriteAsync(stream, reader, options, leaveOpen, cancellationToken);

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> directly to a JSONL file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional JSONL writer options; defaults to <see cref="JsonlWriteOptions.Default"/>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        JsonlWriteOptions? options = null,
        CancellationToken cancellationToken = default)
        => new JsonlDataReaderExporter().WriteToFileAsync(path, reader, options, cancellationToken);
}
