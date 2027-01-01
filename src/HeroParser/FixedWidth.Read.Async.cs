using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Records;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser;

public static partial class FixedWidth
{
    // Each read of a file costs a switch to another thread, which takes longer than binding the records in 16 KB.
    private const int DESERIALIZATION_BUFFER_SIZE = 64 * 1024;
    private const int MIN_DESERIALIZATION_BUFFER_SIZE = 4 * 1024;

    /// <summary>
    /// Asynchronously reads fixed-width data from a file on disk.
    /// </summary>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="cancellationToken">Token to cancel I/O.</param>
    /// <returns>A <see cref="FixedWidthTextSource"/> that can produce a <see cref="FixedWidthCharSpanReader"/>.</returns>
    public static async Task<FixedWidthTextSource> ReadFromFileAsync(
        string path,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        var text = await ReadFileTextAsync(path, options, encoding, cancellationToken).ConfigureAwait(false);
        return new FixedWidthTextSource(text, options);
    }

    /// <summary>
    /// Asynchronously reads fixed-width data from a stream.
    /// </summary>
    /// <param name="stream">Readable stream containing fixed-width data.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the provided <paramref name="stream"/> remains open after reading.</param>
    /// <param name="cancellationToken">Token to cancel I/O.</param>
    /// <returns>A <see cref="FixedWidthTextSource"/> that can produce a <see cref="FixedWidthCharSpanReader"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is <see langword="null"/>.</exception>
    public static async Task<FixedWidthTextSource> ReadFromStreamAsync(
        Stream stream,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        // Check stream size before reading (if seekable)
        if (stream.CanSeek)
        {
            options.ValidateInputSize(stream.Length - stream.Position);
        }

        using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        return new FixedWidthTextSource(text, options);
    }

    /// <summary>
    /// Creates an async streaming reader from a fixed-width file without loading the entire payload into memory.
    /// </summary>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">Parser configuration; defaults to <see cref="FixedWidthReadOptions.Default"/>.</param>
    /// <param name="encoding">Text encoding; defaults to UTF-8 with BOM detection.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    public static FixedWidthAsyncStreamReader CreateAsyncStreamReader(
        string path,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        int bufferSize = 16 * 1024)
        => CreateAsyncStreamReaderCore(
            path,
            options,
            encoding,
            bufferSize,
            FixedWidthAsyncStreamReader.ABSOLUTE_MAX_BUFFER_SIZE);

    internal static FixedWidthAsyncStreamReader CreateDeserializationStreamReader(
        string path,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        int bufferSize = DESERIALIZATION_BUFFER_SIZE)
        => CreateAsyncStreamReaderCore(
            path,
            options,
            encoding,
            bufferSize,
            Array.MaxLength,
            limitBufferToInput: true);

    private static FixedWidthAsyncStreamReader CreateAsyncStreamReaderCore(
        string path,
        FixedWidthReadOptions? options,
        Encoding? encoding,
        int bufferSize,
        int maxBufferSize,
        bool limitBufferToInput = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        var file = new CompressedFile(path);
        if (!file.IsCompressed)
        {
            long fileLength = new FileInfo(path).Length;
            options.ValidateInputSize(fileLength);
            if (limitBufferToInput)
                bufferSize = LimitToInput(bufferSize, fileLength);
        }

        var stream = file.OpenAsyncSequentialRead();

        try
        {
            return new FixedWidthAsyncStreamReader(
                stream,
                options,
                encoding,
                leaveOpen: false,
                initialBufferSize: bufferSize,
                maxBufferSize: maxBufferSize);
        }
        catch
        {
            // Only a successfully created reader owns the file; a failed construction must close it here.
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates an async streaming reader from a <see cref="Stream"/> without loading the entire payload into memory.
    /// </summary>
    /// <param name="stream">Readable stream containing fixed-width data.</param>
    /// <param name="options">Parser configuration; defaults to <see cref="FixedWidthReadOptions.Default"/>.</param>
    /// <param name="encoding">Text encoding; defaults to UTF-8 with BOM detection.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the provided <paramref name="stream"/> remains open after parsing.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    public static FixedWidthAsyncStreamReader CreateAsyncStreamReader(
        Stream stream,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        int bufferSize = 16 * 1024)
        => CreateAsyncStreamReaderCore(
            stream,
            options,
            encoding,
            leaveOpen,
            bufferSize,
            FixedWidthAsyncStreamReader.ABSOLUTE_MAX_BUFFER_SIZE);

    internal static FixedWidthAsyncStreamReader CreateDeserializationStreamReader(
        Stream stream,
        FixedWidthReadOptions? options = null,
        Encoding? encoding = null,
        bool leaveOpen = true,
        int bufferSize = DESERIALIZATION_BUFFER_SIZE)
        => CreateAsyncStreamReaderCore(
            stream,
            options,
            encoding,
            leaveOpen,
            bufferSize,
            Array.MaxLength,
            limitBufferToInput: true);

    private static FixedWidthAsyncStreamReader CreateAsyncStreamReaderCore(
        Stream stream,
        FixedWidthReadOptions? options,
        Encoding? encoding,
        bool leaveOpen,
        int bufferSize,
        int maxBufferSize,
        bool limitBufferToInput = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            options.ValidateInputSize(remaining);
            if (limitBufferToInput)
                bufferSize = LimitToInput(bufferSize, remaining);
        }

        return new FixedWidthAsyncStreamReader(
            stream,
            options,
            encoding,
            leaveOpen,
            initialBufferSize: bufferSize,
            maxBufferSize: maxBufferSize);
    }

    // The pools clear a buffer when it is returned, which a small input should not pay for. The input can still grow, so
    // its length only sets the size of one read.
    private static int LimitToInput(int bufferSize, long inputLength)
        => (int)Math.Clamp(inputLength + 1, Math.Min(MIN_DESERIALIZATION_BUFFER_SIZE, bufferSize), bufferSize);
}
