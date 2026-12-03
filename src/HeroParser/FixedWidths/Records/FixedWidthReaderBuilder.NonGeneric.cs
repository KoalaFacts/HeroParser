using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipelines;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths.Mapping;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.Validation;
using FixedWidthFactory = HeroParser.FixedWidth;

namespace HeroParser.FixedWidths.Records;

/// <summary>
/// Non-generic builder for manual row-by-row fixed-width file reading.
/// </summary>
public sealed class FixedWidthReaderBuilder
{
    // Parser options
    private int? recordLength = null;
    private char defaultPadChar = ' ';
    private FieldAlignment defaultAlignment = FieldAlignment.Left;
    private int maxRecordCount = 100_000;
    private bool trackSourceLineNumbers = false;
    private bool skipEmptyLines = true;
    private bool allowShortRows = false;
    private char? commentCharacter = null;
    private bool hasHeaderRow = false;
    private int skipRows = 0;
    private long? maxInputSize = 100 * 1024 * 1024; // 100 MB default

    // Encoding for file/stream operations
    private Encoding encoding = Encoding.UTF8;

    // Cached options - invalidated when any setting changes
    private FixedWidthReadOptions? cachedOptions;

    internal FixedWidthReaderBuilder() { }

    /// <summary>
    /// Sets the fixed record length for non-line-based parsing.
    /// </summary>
    /// <param name="length">The record length in characters.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithRecordLength(int length)
    {
        recordLength = length;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets line-based parsing mode where each line is a record (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder LineBased()
    {
        recordLength = null;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the default padding character for all fields.
    /// </summary>
    /// <param name="padChar">The padding character (default: space).</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithDefaultPadChar(char padChar)
    {
        defaultPadChar = padChar;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the default field alignment for all fields.
    /// </summary>
    /// <param name="alignment">The alignment determining which side to trim.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithDefaultAlignment(FieldAlignment alignment)
    {
        defaultAlignment = alignment;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the maximum number of records to parse.
    /// </summary>
    /// <param name="maxRows">The maximum record count.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithMaxRows(int maxRows)
    {
        maxRecordCount = maxRows;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Enables source line number tracking for error reporting.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder TrackLineNumbers()
    {
        trackSourceLineNumbers = true;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets whether to skip empty lines (only applies to line-based parsing).
    /// </summary>
    /// <param name="skip">True to skip empty lines (default), false to include them.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder SkipEmptyLines(bool skip = true)
    {
        skipEmptyLines = skip;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Includes empty lines as records (only applies to line-based parsing).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder IncludeEmptyLines()
    {
        skipEmptyLines = false;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets whether to allow rows that are shorter than expected.
    /// When enabled, fields that extend beyond the row's actual length return empty values.
    /// </summary>
    /// <param name="allow">True to allow short rows (default when called), false to throw on short rows.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// This is useful when parsing files where trailing fields may be omitted if empty,
    /// similar to how CSV parsers handle missing columns at the end of rows.
    /// </remarks>
    public FixedWidthReaderBuilder AllowShortRows(bool allow = true)
    {
        allowShortRows = allow;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets whether to allow rows that are shorter than expected.
    /// This is an alias for <see cref="AllowShortRows(bool)"/> to mirror CSV naming conventions.
    /// </summary>
    public FixedWidthReaderBuilder AllowMissingColumns(bool allow = true)
        => AllowShortRows(allow);

    /// <summary>
    /// Sets the comment character. Lines starting with this character are skipped.
    /// Only applies to line-based parsing.
    /// </summary>
    /// <param name="commentChar">The comment character (e.g., '#').</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithCommentCharacter(char commentChar)
    {
        commentCharacter = commentChar;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Indicates that the first data row (after any skipped rows) is a header row that should be discarded.
    /// Unlike CSV, fixed-width columns are positional, so the header is not used for column resolution.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithHeader()
    {
        hasHeaderRow = true;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Indicates that the data does not include a header row (default).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithoutHeader()
    {
        hasHeaderRow = false;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Skips the specified number of rows before parsing data.
    /// The header row (if <see cref="WithHeader"/> was called) is expected after the skipped rows.
    /// </summary>
    /// <param name="rowCount">The number of rows to skip.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder SkipRows(int rowCount)
    {
        skipRows = rowCount;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the maximum input size in bytes for file and stream operations.
    /// </summary>
    /// <param name="maxBytes">The maximum size in bytes, or null to disable the limit.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithMaxInputSize(long? maxBytes)
    {
        maxInputSize = maxBytes;
        InvalidateCache();
        return this;
    }

    /// <summary>
    /// Sets the encoding for file and stream operations.
    /// </summary>
    /// <param name="encoding">The encoding to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthReaderBuilder WithEncoding(Encoding encoding)
    {
        this.encoding = encoding ?? Encoding.UTF8;
        return this;
    }

    /// <summary>
    /// Creates a reader from fixed-width text for manual row-by-row reading.
    /// </summary>
    /// <param name="text">The fixed-width content to parse.</param>
    /// <returns>A configured FixedWidthCharSpanReader.</returns>
    public FixedWidthCharSpanReader FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return FixedWidthFactory.ReadFromText(text, GetOptions());
    }

    /// <summary>
    /// Reads text from a file and returns a reader for manual row-by-row reading.
    /// </summary>
    /// <param name="path">The file path to read from.</param>
    /// <returns>The file content and a configured FixedWidthCharSpanReader.</returns>
    /// <remarks>
    /// Note: This method reads the entire file into memory. For large files,
    /// consider using streaming approaches.
    /// </remarks>
    public FixedWidthCharSpanReader FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var options = GetOptions();
        var text = FixedWidthFactory.ReadFileText(path, options, encoding);
        return FromText(text);
    }

    /// <summary>
    /// Reads text from a stream and returns a reader for manual row-by-row reading.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <returns>A configured FixedWidthCharSpanReader.</returns>
    /// <remarks>
    /// Note: This method reads the entire stream into memory. For large streams,
    /// consider using streaming approaches.
    /// </remarks>
    public FixedWidthCharSpanReader FromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var options = GetOptions();
        if (stream.CanSeek)
        {
            options.ValidateInputSize(stream.Length);
        }

        using var reader = new StreamReader(stream, encoding, leaveOpen: true);
        var text = reader.ReadToEnd();
        return FromText(text);
    }

    /// <summary>
    /// Creates an async streaming reader from a file without loading the entire payload into memory.
    /// </summary>
    /// <param name="path">The file path to read from.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    /// <remarks>
    /// Unlike <see cref="FromFile"/>, this method does not load the entire file into memory.
    /// Use this for large files that need to be processed record-by-record.
    /// </remarks>
    public FixedWidthAsyncStreamReader FromFileAsync(string path, int bufferSize = 16 * 1024)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return FixedWidthFactory.CreateAsyncStreamReader(path, GetOptions(), encoding, bufferSize);
    }

    /// <summary>
    /// Creates an async streaming reader from a stream without loading the entire payload into memory.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream remains open after the reader is disposed.</param>
    /// <param name="bufferSize">Initial pooled buffer size in characters; zero or a negative value selects the minimum (4096 characters).</param>
    /// <returns>A <see cref="FixedWidthAsyncStreamReader"/> for asynchronous streaming.</returns>
    /// <remarks>
    /// Unlike <see cref="FromStream"/>, this method does not load the entire stream into memory.
    /// Use this for large streams that need to be processed record-by-record.
    /// </remarks>
    public FixedWidthAsyncStreamReader FromStreamAsync(Stream stream, bool leaveOpen = true, int bufferSize = 16 * 1024)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return FixedWidthFactory.CreateAsyncStreamReader(stream, GetOptions(), encoding, leaveOpen, bufferSize);
    }

    /// <summary>
    /// Creates an async row stream from a <see cref="PipeReader"/> without buffering the entire payload into memory.
    /// </summary>
    /// <param name="reader">The pipe reader to read from.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of fixed-width rows.</returns>
    public IAsyncEnumerable<FixedWidthPipeRow> FromPipeReaderAsync(
        PipeReader reader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return FixedWidthFactory.ReadFromPipeReaderAsync(reader, GetOptions(), cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateCache()
    {
        cachedOptions = null;
    }

    private FixedWidthReadOptions GetOptions()
    {
        return cachedOptions ??= new FixedWidthReadOptions
        {
            RecordLength = recordLength,
            DefaultPadChar = defaultPadChar,
            DefaultAlignment = defaultAlignment,
            MaxRecordCount = maxRecordCount,
            TrackSourceLineNumbers = trackSourceLineNumbers,
            SkipEmptyLines = skipEmptyLines,
            AllowShortRows = allowShortRows,
            CommentCharacter = commentCharacter,
            HasHeaderRow = hasHeaderRow,
            SkipRows = skipRows,
            MaxInputSize = maxInputSize
        };
    }
}
