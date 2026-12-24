using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Binders;
using System.Text;

namespace HeroParser.SeparatedValues.Reading.Records;

public sealed partial class CsvRecordReaderBuilder<T>
{
    // Bytes requested per stream read by FromFileAsync/FromStreamAsync. A read still returns as soon as the
    // stream has any data, so this only reduces the number of reads when more data is available.
    private const int ASYNC_PIPE_BUFFER_SIZE = 64 * 1024;

    /// <summary>
    /// Reads records from a CSV string.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For optimal performance with zero-copy UTF-8 SIMD acceleration, pass UTF-8 bytes to
    /// <see cref="FromUtf8Span"/>, or use <see cref="FromFile"/> / <see cref="FromStream"/>.
    /// </para>
    /// <para>
    /// When a fluent map has been configured via <see cref="WithMap"/> or <see cref="Map{TProperty}"/>,
    /// this uses char-based descriptor binding.
    /// </para>
    /// </remarks>
    public CsvRecordReader<char, T> FromText(string csvText)
    {
        ArgumentNullException.ThrowIfNull(csvText);

        if (mapSource is not null)
            return FromTextWithMap(csvText);

        var (parserOptions, recordOptions) = GetOptions();
        return Csv.DeserializeRecords<T>(csvText, recordOptions, parserOptions);
    }

    /// <summary>
    /// Reads records directly from a UTF-8 encoded CSV span with zero-copy SIMD-accelerated parsing.
    /// </summary>
    /// <param name="utf8Data">The UTF-8 encoded CSV data.</param>
    /// <returns>A record reader over the UTF-8 span.</returns>
    /// <exception cref="NotSupportedException">
    /// Thrown when a fluent map is configured. Fluent maps use char-based descriptor binding;
    /// use <see cref="FromText(string)"/>, <see cref="FromFile(string)"/>, or <see cref="FromStream(Stream, bool)"/> instead.
    /// </exception>
    public CsvRecordReader<byte, T> FromUtf8Span(ReadOnlySpan<byte> utf8Data)
    {
        ThrowIfMapConfigured();
        var (parserOptions, recordOptions) = GetOptions();
        var reader = Csv.ReadFromByteSpan(utf8Data, parserOptions);
        var binder = CsvRecordBinderFactory.GetByteBinder<T>(recordOptions);
        return new CsvRecordReader<byte, T>(reader, binder, recordOptions.SkipRows,
            recordOptions.Progress, recordOptions.ProgressIntervalRows, recordOptions.ValidationMode,
            recordOptions.OnDeserializeError);
    }

    /// <summary>
    /// Reads records from a CSV file, parsing as raw UTF-8 bytes when a byte binder is available
    /// or char-based descriptor binding when a fluent map is configured.
    /// </summary>
    /// <param name="path">Path to the CSV file.</param>
    /// <returns>A record reader over the file contents.</returns>
    /// <remarks>
    /// For very large files that don't fit in memory, use <see cref="FromFileAsync"/> instead.
    /// </remarks>
    public CsvRecordReader<char, T> FromFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var (parserOptions, recordOptions) = GetOptions();
        if (!new CompressedFile(path).IsCompressed)
            parserOptions.ValidateInputSize(new FileInfo(path).Length);
        byte[] fileBytes = Csv.ReadFileBytes(path, parserOptions);
        return CreateRecordReaderFromBytes(fileBytes, parserOptions, recordOptions);
    }

    /// <summary>
    /// Reads records from a stream, parsing as raw UTF-8 bytes when a byte binder is available
    /// or char-based descriptor binding when a fluent map is configured.
    /// </summary>
    /// <param name="stream">The stream containing CSV data.</param>
    /// <param name="leaveOpen">Whether to leave the stream open after reading.</param>
    /// <returns>A record reader over the stream contents.</returns>
    /// <remarks>
    /// This method reads the entire stream into memory. For very large streams that don't fit
    /// in memory, use <see cref="FromStreamAsync"/> instead.
    /// </remarks>
    public CsvRecordReader<char, T> FromStream(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var (parserOptions, recordOptions) = GetOptions();
        if (stream.CanSeek)
            parserOptions.ValidateInputSize(stream.Length);
        byte[] streamBytes = Csv.ReadStreamBytes(stream, leaveOpen, Csv.DEFAULT_MAX_BUFFERED_STREAM_BYTES);
        return CreateRecordReaderFromBytes(streamBytes, parserOptions, recordOptions);
    }

    /// <summary>
    /// Asynchronously reads records from a CSV file without loading the entire file into memory.
    /// </summary>
    /// <param name="path">Filesystem path to the CSV file.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>An async sequence of deserialized records.</returns>
    /// <remarks>
    /// Unlike <see cref="FromFile(string)"/>, this method does not load the entire file
    /// into memory. Use this for large files.
    /// </remarks>
    public async IAsyncEnumerable<T> FromFileAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ThrowIfMapConfigured();
        ThrowIfOnErrorConfiguredForAsync();
        var (parserOptions, recordOptions) = GetOptions();
        if (!new CompressedFile(path).IsCompressed)
            parserOptions.ValidateInputSize(new FileInfo(path).Length);
        // Declare the Stream with await using here (not in a finally) so CodeQL can prove
        // disposal across the iterator state machine and so it's released if a later
        // construction (e.g. PipeReader.Create) throws.
        var fileStream = new CompressedFile(path).OpenRead(
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var fileStreamDisposal = fileStream.ConfigureAwait(false);
        var pipeReader = PipeReader.Create(fileStream, new StreamPipeReaderOptions(bufferSize: ASYNC_PIPE_BUFFER_SIZE));
        bool bodyFaulted = false;
        try
        {
            var enumerator = Csv.DeserializeRecordsAsync<T>(pipeReader, recordOptions, parserOptions, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            await using var enumeratorDisposal = enumerator.ConfigureAwait(false);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch
                {
                    bodyFaulted = true;
                    throw;
                }

                if (!hasNext)
                {
                    break;
                }

                yield return enumerator.Current;
            }
        }
        finally
        {
            await CompletePipeOnExitAsync(pipeReader, suppressCleanupFailure: bodyFaulted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asynchronously reads records from a stream without loading the entire stream into memory.
    /// </summary>
    /// <param name="stream">The stream containing UTF-8 CSV data.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream remains open after enumeration completes.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>An async sequence of deserialized records.</returns>
    /// <remarks>
    /// Unlike <see cref="FromStream(Stream, bool)"/>, this method does not load the entire
    /// stream into memory. Use this for large streams.
    /// </remarks>
    public async IAsyncEnumerable<T> FromStreamAsync(
        Stream stream,
        bool leaveOpen = true,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ThrowIfMapConfigured();
        ThrowIfOnErrorConfiguredForAsync();
        var (parserOptions, recordOptions) = GetOptions();
        if (stream.CanSeek)
            parserOptions.ValidateInputSize(stream.Length);
        var pipeReader = PipeReader.Create(
            stream,
            new StreamPipeReaderOptions(bufferSize: ASYNC_PIPE_BUFFER_SIZE, leaveOpen: leaveOpen));
        bool bodyFaulted = false;
        try
        {
            var enumerator = Csv.DeserializeRecordsAsync<T>(pipeReader, recordOptions, parserOptions, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            await using var enumeratorDisposal = enumerator.ConfigureAwait(false);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch
                {
                    bodyFaulted = true;
                    throw;
                }

                if (!hasNext)
                {
                    break;
                }

                yield return enumerator.Current;
            }
        }
        finally
        {
            await CompletePipeOnExitAsync(pipeReader, suppressCleanupFailure: bodyFaulted).ConfigureAwait(false);
        }
    }

    private static ValueTask CompletePipeOnExitAsync(PipeReader pipeReader, bool suppressCleanupFailure)
        => PipeAbandonedReadRegistry.CompletePipeSafelyAsync(pipeReader, suppressCleanupFailure);

    private CsvRecordReader<char, T> CreateRecordReaderFromBytes(
        byte[] bytes,
        Core.CsvReadOptions parserOptions,
        CsvRecordOptions recordOptions)
    {
        if (mapSource is not null)
        {
            parserOptions.Validate();
            Csv.ThrowIfUtf16Bom(bytes);
            return FromTextWithMap(DecodeBufferedCsvBytes(bytes));
        }

        if (CsvRecordBinderFactory.TryGetByteBinder<T>(recordOptions, out var byteBinder))
        {
            var byteReader = Csv.ReadFromByteSpan(bytes, parserOptions);
            return CsvRecordReader<char, T>.CreateByteBacked(
                byteReader,
                byteBinder!,
                bytes,
                recordOptions.SkipRows,
                recordOptions.Progress,
                recordOptions.ProgressIntervalRows,
                recordOptions.ValidationMode,
                recordOptions.OnDeserializeError);
        }

        parserOptions.Validate();
        Csv.ThrowIfUtf16Bom(bytes);
        string decoded = DecodeBufferedCsvBytes(bytes);
        var charReader = Csv.ReadFromCharSpan(decoded.AsSpan(), parserOptions);
        var charBinder = CsvRecordBinderFactory.GetCharBinder<T>(recordOptions, parserOptions.Delimiter);
        return new CsvRecordReader<char, T>(
            charReader,
            charBinder,
            recordOptions.SkipRows,
            recordOptions.Progress,
            recordOptions.ProgressIntervalRows,
            recordOptions.ValidationMode,
            recordOptions.OnDeserializeError);
    }

    private CsvRecordReader<char, T> FromTextWithMap(string csvText)
    {
        var (parserOptions, recordOptions) = GetOptions();
        var descriptor = mapSource!.BuildReadDescriptor().ToCsvRecordDescriptor();
        var binder = new CsvDescriptorBinder<T>(descriptor, recordOptions);
        var rowReader = Csv.ReadFromCharSpan(csvText.AsSpan(), parserOptions);
        return new CsvRecordReader<char, T>(rowReader, binder, recordOptions.SkipRows,
            recordOptions.Progress, recordOptions.ProgressIntervalRows, recordOptions.ValidationMode,
            recordOptions.OnDeserializeError);
    }

    private void ThrowIfMapConfigured()
    {
        if (mapSource is not null)
        {
            throw new NotSupportedException(
                "FromUtf8Span is not supported when a fluent map is configured. " +
                "Fluent maps use char-based descriptor binding. Use FromText(string), FromFile(string), " +
                "or FromStream(Stream, bool) instead.");
        }
    }

    private void ThrowIfOnErrorConfiguredForAsync()
    {
        if (onDeserializeError is not null)
        {
            throw new NotSupportedException(
                "OnError is not supported with FromFileAsync/FromStreamAsync. " +
                "The async pipe reader path does not support per-row error handling. " +
                "Use the synchronous FromFile/FromStream methods with OnError, or use " +
                "FromPipeReaderAsync without OnError.");
        }
    }

    private static string DecodeBufferedCsvBytes(byte[] data)
    {
        ReadOnlySpan<byte> bytes = data;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];

        return Encoding.UTF8.GetString(bytes);
    }
}
