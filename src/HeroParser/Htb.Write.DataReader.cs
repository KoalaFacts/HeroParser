using System.Data;
using System.Data.Common;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.Htbs.Writing;

namespace HeroParser;

public static partial class Htb
{
    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into an HTB <see cref="Stream"/> without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The source data reader providing columns and rows.</param>
    /// <param name="options">Optional HTB write options; defaults to <see cref="HtbWriteOptions.Default"/>.</param>
    /// <param name="schema">Optional explicit HTB schema; inferred from <paramref name="reader"/> when <see langword="null"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        HtbWriteOptions? options = null,
        HtbSchema? schema = null,
        bool leaveOpen = true)
        => new HtbDataReaderExporter().Write(stream, reader, options, schema, leaveOpen);

    /// <summary>
    /// Serializes rows from an <see cref="IDataReader"/> into an in-memory HTB byte array without reflection.
    /// </summary>
    /// <param name="reader">The source data reader providing columns and rows.</param>
    /// <param name="options">Optional HTB write options; defaults to <see cref="HtbWriteOptions.Default"/>.</param>
    /// <param name="schema">Optional explicit HTB schema; inferred from <paramref name="reader"/> when <see langword="null"/>.</param>
    /// <returns>The generated HTB binary payload.</returns>
    public static byte[] WriteFromDataReaderToBytes(
        IDataReader reader,
        HtbWriteOptions? options = null,
        HtbSchema? schema = null)
        => new HtbDataReaderExporter().WriteToBytes(reader, options, schema);

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> directly to an HTB file (including transparent <c>.gz</c>, <c>.br</c>, and <c>.zst</c>/<c>.zstd</c> compression) without reflection.
    /// </summary>
    /// <param name="path">Destination HTB file path.</param>
    /// <param name="reader">The source data reader providing columns and rows.</param>
    /// <param name="options">Optional HTB write options; defaults to <see cref="HtbWriteOptions.Default"/>.</param>
    /// <param name="schema">Optional explicit HTB schema; inferred from <paramref name="reader"/> when <see langword="null"/>.</param>
    public static void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        HtbWriteOptions? options = null,
        HtbSchema? schema = null)
        => new HtbDataReaderExporter().WriteToFile(path, reader, options, schema);

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> into an HTB <see cref="Stream"/> without reflection.
    /// </summary>
    /// <param name="stream">The destination writable stream.</param>
    /// <param name="reader">The async-capable source database reader.</param>
    /// <param name="options">Optional HTB write options; defaults to <see cref="HtbWriteOptions.Default"/>.</param>
    /// <param name="schema">Optional explicit HTB schema; inferred from <paramref name="reader"/> when <see langword="null"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    public static ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        HtbWriteOptions? options = null,
        HtbSchema? schema = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
        => new HtbDataReaderExporter().WriteAsync(stream, reader, options, schema, leaveOpen, cancellationToken);

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> directly to an HTB file (including transparent <c>.gz</c>, <c>.br</c>, and <c>.zst</c>/<c>.zstd</c> compression) without reflection.
    /// </summary>
    /// <param name="path">Destination HTB file path.</param>
    /// <param name="reader">The async-capable source database reader.</param>
    /// <param name="options">Optional HTB write options; defaults to <see cref="HtbWriteOptions.Default"/>.</param>
    /// <param name="schema">Optional explicit HTB schema; inferred from <paramref name="reader"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    public static ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        HtbWriteOptions? options = null,
        HtbSchema? schema = null,
        CancellationToken cancellationToken = default)
        => new HtbDataReaderExporter().WriteToFileAsync(path, reader, options, schema, cancellationToken);

    /// <summary>
    /// Asynchronously serializes rows from a <see cref="DbDataReader"/> into an in-memory HTB byte array without reflection.
    /// </summary>
    /// <param name="reader">The async-capable source database reader.</param>
    /// <param name="options">Optional HTB write options; defaults to <see cref="HtbWriteOptions.Default"/>.</param>
    /// <param name="schema">Optional explicit HTB schema; inferred from <paramref name="reader"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> resolving to the generated HTB binary payload.</returns>
    public static ValueTask<byte[]> WriteFromDataReaderToBytesAsync(
        DbDataReader reader,
        HtbWriteOptions? options = null,
        HtbSchema? schema = null,
        CancellationToken cancellationToken = default)
        => new HtbDataReaderExporter().WriteToBytesAsync(reader, options, schema, cancellationToken);
}
