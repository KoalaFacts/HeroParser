using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Binders;
using HeroParser.SeparatedValues.Reading.Streaming;
using System.Text;

namespace HeroParser.SeparatedValues.Reading.Records;

public sealed partial class CsvRecordReaderBuilder<T>
{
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
        return CreateRecordReaderFromBytes(Csv.BufferFile(path, parserOptions), parserOptions, recordOptions);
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
        return CreateRecordReaderFromBytes(Csv.BufferStream(stream, leaveOpen, Csv.DEFAULT_MAX_BUFFERED_STREAM_BYTES), parserOptions, recordOptions);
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
    public IAsyncEnumerable<T> FromFileAsync(
        string path,
        CancellationToken cancellationToken = default)
        => new CsvStreamRecordAsyncEnumerable<T>(
            () =>
            {
                ArgumentNullException.ThrowIfNull(path);
                ThrowIfMapConfigured();
                ThrowIfOnErrorConfiguredForAsync();
                var (parserOptions, recordOptions) = GetOptions();
                // Asking for the size opens the file once more on Windows, so it is left out when there is no limit.
                if (parserOptions.MaxInputSize is not null && !new CompressedFile(path).IsCompressed)
                    parserOptions.ValidateInputSize(new FileInfo(path).Length);
                return (Csv.OpenAsyncStreamReader(path, parserOptions, recordOptions.SkipRows), recordOptions);
            },
            cancellationToken);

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
    public IAsyncEnumerable<T> FromStreamAsync(
        Stream stream,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
        => new CsvStreamRecordAsyncEnumerable<T>(
            () =>
            {
                ArgumentNullException.ThrowIfNull(stream);
                ThrowIfMapConfigured();
                ThrowIfOnErrorConfiguredForAsync();
                var (parserOptions, recordOptions) = GetOptions();
                if (stream.CanSeek)
                    parserOptions.ValidateInputSize(stream.Length);
                return (new CsvAsyncStreamReader(stream, parserOptions, leaveOpen, Csv.DEFAULT_ASYNC_STREAM_BUFFER_SIZE, recordOptions.SkipRows), recordOptions);
            },
            cancellationToken);

    private CsvRecordReader<char, T> CreateRecordReaderFromBytes(
        PooledBytes bytes,
        Core.CsvReadOptions parserOptions,
        CsvRecordOptions recordOptions)
    {
        if (mapSource is not null)
        {
            parserOptions.Validate();
            return FromTextWithMap(DecodeBufferedCsvBytes(bytes));
        }

        if (CsvRecordBinderFactory.TryGetByteBinder<T>(recordOptions, out var byteBinder))
        {
            var byteReader = Csv.ReadFromByteSpan(bytes.Span, parserOptions);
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

    private static string DecodeBufferedCsvBytes(PooledBytes data)
    {
        using var owner = data;
        ReadOnlySpan<byte> bytes = data.Span;
        Csv.ThrowIfUtf16Bom(bytes);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];

        return Encoding.UTF8.GetString(bytes);
    }
}
