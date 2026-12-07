using System.Data;
using System.Data.Common;
using HeroParser.Excels.Core;
using HeroParser.Excels.Writing;

namespace HeroParser;

public static partial class Excel
{
    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into an Excel (.xlsx) <see cref="Stream"/> without reflection.
    /// </summary>
    /// <param name="stream">The writable destination stream.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    public static void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        default(ExcelDataReaderExporter).WriteFromDataReader(stream, reader, options, sheetName, leaveOpen);
    }

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> to an Excel (.xlsx) file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    public static void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1")
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        default(ExcelDataReaderExporter).WriteFromDataReaderToFile(path, reader, options, sheetName);
    }

    /// <summary>
    /// Serializes rows from an <see cref="IDataReader"/> into an in-memory Excel (.xlsx) byte array without reflection.
    /// </summary>
    /// <param name="reader">The data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <returns>The generated .xlsx file payload.</returns>
    public static byte[] WriteFromDataReaderToBytes(
        IDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1")
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        return default(ExcelDataReaderExporter).WriteFromDataReaderToBytes(reader, options, sheetName);
    }

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> into an Excel (.xlsx) <see cref="Stream"/> without reflection.
    /// </summary>
    /// <param name="stream">The writable destination stream.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open after writing completes.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        return default(ExcelDataReaderExporter).WriteFromDataReaderAsync(stream, reader, options, sheetName, leaveOpen, cancellationToken);
    }

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> directly to an Excel (.xlsx) file without reflection.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        return default(ExcelDataReaderExporter).WriteFromDataReaderToFileAsync(path, reader, options, sheetName, cancellationToken);
    }

    /// <summary>
    /// Asynchronously serializes rows from a <see cref="DbDataReader"/> into an in-memory Excel (.xlsx) byte array without reflection.
    /// </summary>
    /// <param name="reader">The async-capable database data reader providing columns and rows.</param>
    /// <param name="options">Optional Excel writer configuration; defaults to <see cref="ExcelWriteOptions.Default"/>.</param>
    /// <param name="sheetName">Worksheet name; defaults to <c>"Sheet1"</c>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> resolving to the generated .xlsx file payload.</returns>
    public static ValueTask<byte[]> WriteFromDataReaderToBytesAsync(
        DbDataReader reader,
        ExcelWriteOptions? options = null,
        string sheetName = "Sheet1",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(sheetName);

        return default(ExcelDataReaderExporter).WriteFromDataReaderToBytesAsync(reader, options, sheetName, cancellationToken);
    }
}
