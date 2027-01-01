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
    /// <summary>
    /// Creates a reader that iterates over fixed-width records stored in a managed <see cref="string"/>.
    /// </summary>
    /// <param name="data">Complete fixed-width payload encoded as UTF-16.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> that enumerates the parsed records.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="data"/> is <see langword="null"/>.</exception>
    /// <exception cref="FixedWidthException">Thrown when the payload violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromText(string data, FixedWidthReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        return ReadFromCharSpan(data.AsSpan(), options);
    }

    /// <summary>
    /// Creates a reader over a UTF-16 span (e.g., a substring or memory-mapped buffer).
    /// </summary>
    /// <param name="data">Span containing the fixed-width content.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A streaming reader that exposes each record as a <see cref="FixedWidthCharSpanRow"/>.</returns>
    /// <exception cref="FixedWidthException">Thrown when the input violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromCharSpan(ReadOnlySpan<char> data, FixedWidthReadOptions? options = null)
    {
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        return new FixedWidthCharSpanReader(data, options);
    }

    /// <summary>
    /// Creates a reader over a UTF-8 byte span.
    /// </summary>
    /// <param name="data">Span containing the fixed-width content encoded as UTF-8.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A streaming reader that exposes each record as a <see cref="FixedWidthCharSpanRow"/>.</returns>
    /// <remarks>
    /// This method decodes the UTF-8 bytes to UTF-16 before parsing.
    /// For large files, consider using <see cref="ReadFromStream"/> or <see cref="ReadFromFile"/> instead.
    /// </remarks>
    /// <exception cref="FixedWidthException">Thrown when the input violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromByteSpan(ReadOnlySpan<byte> data, FixedWidthReadOptions? options = null)
    {
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        // Encoding.UTF8.GetString preserves the BOM as U+FEFF; the direct UTF-8 and
        // stream readers consume it before parsing header or fixed-length offsets.
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            data = data[3..];

        // Decode UTF-8 to UTF-16
        var text = Encoding.UTF8.GetString(data);
        return new FixedWidthCharSpanReader(text.AsSpan(), options);
    }

    /// <summary>
    /// Creates a reader over a UTF-8 byte span for direct byte-level parsing without UTF-16 conversion.
    /// </summary>
    /// <param name="data">Span containing the fixed-width content encoded as UTF-8.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <returns>A streaming reader that exposes each record as a <see cref="FixedWidthByteSpanRow"/>.</returns>
    /// <remarks>
    /// This method works directly on UTF-8 bytes without decoding to UTF-16, which can be more efficient
    /// for scenarios where you're primarily parsing numeric or ASCII data. Use this when you need to avoid
    /// the overhead of UTF-8 to UTF-16 conversion.
    /// </remarks>
    /// <exception cref="FixedWidthException">Thrown when the input violates the supplied <paramref name="options"/>.</exception>
    public static FixedWidthByteSpanReader ReadFromUtf8ByteSpan(ReadOnlySpan<byte> data, FixedWidthReadOptions? options = null)
    {
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        return new FixedWidthByteSpanReader(data, options);
    }

    /// <summary>
    /// Creates a reader from a fixed-width file on disk using UTF-8 encoding by default.
    /// </summary>
    /// <param name="path">Filesystem path to the fixed-width file.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> that reads the file contents.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="IOException">Propagates file system errors encountered while reading.</exception>
    public static FixedWidthCharSpanReader ReadFromFile(string path, FixedWidthReadOptions? options = null, Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        encoding ??= Encoding.UTF8;
        options ??= FixedWidthReadOptions.Default;
        options.Validate();

        var text = ReadFileText(path, options, encoding);
        return ReadFromText(text, options);
    }

    /// <summary>
    /// Creates a reader from a <see cref="Stream"/>.
    /// </summary>
    /// <param name="stream">Readable stream containing fixed-width data.</param>
    /// <param name="options">
    /// Optional parser configuration. When <see langword="null"/>, <see cref="FixedWidthReadOptions.Default"/> is used.
    /// </param>
    /// <param name="encoding">Optional text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the provided <paramref name="stream"/> remains open after reading.</param>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> that reads the stream contents.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is <see langword="null"/>.</exception>
    public static FixedWidthCharSpanReader ReadFromStream(Stream stream, FixedWidthReadOptions? options = null, Encoding? encoding = null, bool leaveOpen = true)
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
        var text = reader.ReadToEnd();
        return ReadFromText(text, options);
    }

    internal static bool IsAsciiNewlineCompatible(Encoding encoding)
    {
        if (Utf8SpanParser.IsUtf8Encoding(encoding) || encoding == Encoding.ASCII || encoding == Encoding.Latin1)
        {
            return true;
        }

        try
        {
            Span<byte> lf = stackalloc byte[4];
            Span<byte> cr = stackalloc byte[4];
            return encoding.GetMaxByteCount(1) <= 4
                && encoding.GetBytes("\n".AsSpan(), lf) == 1 && lf[0] == (byte)'\n'
                && encoding.GetBytes("\r".AsSpan(), cr) == 1 && cr[0] == (byte)'\r';
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return false;
        }
    }

    private static ValueTask CompletePipeOnExitAsync(System.IO.Pipelines.PipeReader reader, bool suppressCleanupFailure)
        => PipeAbandonedReadRegistry.CompletePipeSafelyAsync(reader, suppressCleanupFailure);

    internal static string ReadFileText(string path, FixedWidthReadOptions options, Encoding encoding)
    {
        var file = new CompressedFile(path);
        if (!file.IsCompressed)
        {
            options.ValidateInputSize(new FileInfo(path).Length);
            return File.ReadAllText(path, encoding);
        }

        using var stream = file.OpenRead(bufferSize: 4096, FileOptions.SequentialScan);
        using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Opens a file for a reader that gets it in blocks, or returns <see langword="null"/> for a compressed file,
    /// whose decompressed length is unknown and has a limit.
    /// </summary>
    internal static FileStream? OpenFileForBlocks(string path, FixedWidthReadOptions options)
    {
        var file = new CompressedFile(path);
        if (file.IsCompressed)
            return null;

        options.ValidateInputSize(new FileInfo(path).Length);
        return (FileStream)file.OpenRead(bufferSize: 0, FileOptions.SequentialScan);
    }

    /// <summary>Reads a file like <see cref="ReadFileText"/>, for callers that finish with the text before they return.</summary>
    internal static PooledText ReadFilePooledText(string path, FixedWidthReadOptions options, Encoding encoding)
    {
        var file = new CompressedFile(path);
        if (!file.IsCompressed)
        {
            options.ValidateInputSize(new FileInfo(path).Length);
            using var plainStream = file.OpenRead(bufferSize: 0, FileOptions.SequentialScan);
            return PooledText.FromStream(plainStream, encoding);
        }

        using var stream = file.OpenRead(bufferSize: 4096, FileOptions.SequentialScan);
        using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen: true);
        return PooledText.FromReader(reader);
    }

    internal static async Task<string> ReadFileTextAsync(
        string path,
        FixedWidthReadOptions options,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        var file = new CompressedFile(path);
        if (!file.IsCompressed)
        {
            options.ValidateInputSize(new FileInfo(path).Length);
            return await File.ReadAllTextAsync(path, encoding, cancellationToken).ConfigureAwait(false);
        }

        var stream = file.OpenRead(bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            using var reader = CreateBufferedTextReader(stream, options, encoding, leaveOpen: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static StreamReader CreateBufferedTextReader(
        Stream stream,
        FixedWidthReadOptions options,
        Encoding encoding,
        bool leaveOpen)
    {
        // Enforce MaxInputSize while buffering from non-seekable streams.
        var countingStream = new CountingReadStream(stream, options, leaveOpen);
        return new StreamReader(countingStream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: false);
    }
}

/// <summary>
/// Represents a buffered fixed-width text source for creating readers.
/// </summary>
public sealed class FixedWidthTextSource
{
    /// <summary>
    /// Gets the raw text content.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Gets the parser options.
    /// </summary>
    public FixedWidthReadOptions Options { get; }

    internal FixedWidthTextSource(string text, FixedWidthReadOptions options)
    {
        Text = text;
        Options = options;
    }

    /// <summary>
    /// Creates a reader from the buffered text.
    /// </summary>
    /// <returns>A <see cref="FixedWidthCharSpanReader"/> for parsing the text.</returns>
    public FixedWidthCharSpanReader CreateReader()
        => FixedWidth.ReadFromCharSpan(Text.AsSpan(), Options);
}

