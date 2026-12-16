using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Binders;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.SeparatedValues.Reading.Records.MultiSchema;

public sealed partial class CsvMultiSchemaReaderBuilder
{
    /// <summary>
    /// Specifies the behavior for rows that don't match any registered discriminator.
    /// </summary>
    /// <param name="behavior">The behavior to use for unmatched rows.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvMultiSchemaReaderBuilder OnUnmatchedRow(UnmatchedRowBehavior behavior)
    {
        unmatchedBehavior = behavior;
        return this;
    }

    /// <summary>
    /// Reads records from a CSV string.
    /// </summary>
    /// <param name="csvText">The CSV text to parse.</param>
    /// <returns>A reader that yields records of the registered types.</returns>
    public CsvMultiSchemaRecordReader<char> FromText(string csvText)
    {
        ArgumentNullException.ThrowIfNull(csvText);
        ValidateConfiguration();

        var parserOptions = GetParserOptions();
        parserOptions.Validate();

        var recordOptions = GetRecordOptions();
        var rowReader = new CsvRowReader<char>(csvText.AsSpan(), parserOptions);
        var binder = CreateCharBinder(recordOptions);

        return new CsvMultiSchemaRecordReader<char>(rowReader, binder, skipRows, progress, progressIntervalRows);
    }

    /// <summary>
    /// Reads records from UTF-8 encoded CSV data.
    /// </summary>
    /// <param name="data">The UTF-8 bytes to parse.</param>
    /// <returns>A reader that yields records of the registered types.</returns>
    public CsvMultiSchemaRecordReader<byte> FromBytes(ReadOnlySpan<byte> data)
    {
        ValidateConfiguration();

        var parserOptions = GetParserOptions();
        parserOptions.Validate();

        var recordOptions = GetRecordOptions();

        // Handle BOM
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            data = data[3..];

        var rowReader = new CsvRowReader<byte>(data, parserOptions);
        var binder = CreateByteBinder(recordOptions);

        return new CsvMultiSchemaRecordReader<byte>(rowReader, binder, skipRows, progress, progressIntervalRows);
    }

    /// <summary>
    /// Reads records from a CSV file.
    /// </summary>
    /// <param name="filePath">The path to the CSV file.</param>
    /// <param name="encoding">The encoding to use (defaults to UTF-8).</param>
    /// <returns>A streaming reader that yields records of the registered types.</returns>
    public CsvMultiSchemaStreamingRecordReader FromFile(string filePath, Encoding? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        var stream = new CompressedFile(filePath).OpenRead(4096, FileOptions.SequentialScan);
        try
        {
            return FromStream(stream, encoding, leaveOpen: false);
        }
        catch
        {
            // The reader owns the stream only once it exists; close the file if configuration
            // validation or reader construction fails.
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads records from a stream.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <param name="encoding">The encoding to use (defaults to UTF-8).</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves the stream open after the reader is disposed.</param>
    /// <returns>A streaming reader that yields records of the registered types.</returns>
    public CsvMultiSchemaStreamingRecordReader FromStream(Stream stream, Encoding? encoding = null, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ValidateConfiguration();

        var parserOptions = GetParserOptions();
        parserOptions.Validate();

        var recordOptions = GetRecordOptions();
        var binder = CreateCharBinder(recordOptions);

        return new CsvMultiSchemaStreamingRecordReader(
            stream,
            parserOptions,
            binder,
            encoding ?? Encoding.UTF8,
            leaveOpen,
            skipRows,
            progress,
            progressIntervalRows);
    }

    /// <summary>
    /// Reads records asynchronously from a CSV file.
    /// </summary>
    /// <param name="filePath">The path to the CSV file.</param>
    /// <param name="encoding">The encoding to use (defaults to UTF-8).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable that yields records of the registered types.</returns>
    public async IAsyncEnumerable<object> FromFileAsync(
        string filePath,
        Encoding? encoding = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        var reader = FromFile(filePath, encoding);
        await using var readerDisposal = reader.ConfigureAwait(false);
        while (await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return reader.Current!;
        }
    }

    /// <summary>
    /// Reads records asynchronously from a stream.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <param name="encoding">The encoding to use (defaults to UTF-8).</param>
    /// <param name="leaveOpen">Whether to leave the stream open after enumeration completes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable that yields records of the registered types.</returns>
    public async IAsyncEnumerable<object> FromStreamAsync(
        Stream stream,
        Encoding? encoding = null,
        bool leaveOpen = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var reader = FromStream(stream, encoding, leaveOpen);
        await using var readerDisposal = reader.ConfigureAwait(false);
        while (await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return reader.Current!;
        }
    }

}
