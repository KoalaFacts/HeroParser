using System.IO.Pipelines;
using System.Text.Json.Serialization.Metadata;
using HeroParser.Internal;
using HeroParser.Validation;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// AOT-safe fluent builder for configuring and executing JSONL reading operations using a <see cref="JsonTypeInfo{T}"/>.
/// </summary>
/// <typeparam name="T">The record type to deserialize.</typeparam>
public sealed class JsonlAotRecordReaderBuilder<T>
{
    private readonly JsonTypeInfo<T> typeInfo;
    private int maxLineSizeBytes = 1 * 1024 * 1024;
    private int maxRowCount = 1_000_000;
    private bool skipEmptyLines = true;
    private int skipRows;
    private ValidationMode validationMode = ValidationMode.Strict;
    private JsonlDeserializeErrorHandler? onError;
    private IProgress<JsonlProgress>? progress;
    private int progressIntervalRows = 1000;

    internal JsonlAotRecordReaderBuilder(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        this.typeInfo = typeInfo;
    }

    internal JsonlAotRecordReaderBuilder(
        JsonTypeInfo<T> typeInfo,
        int maxLineSizeBytes,
        int maxRowCount,
        bool skipEmptyLines,
        int skipRows,
        ValidationMode validationMode,
        JsonlDeserializeErrorHandler? onError,
        IProgress<JsonlProgress>? progress,
        int progressIntervalRows)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        this.typeInfo = typeInfo;
        this.maxLineSizeBytes = maxLineSizeBytes;
        this.maxRowCount = maxRowCount;
        this.skipEmptyLines = skipEmptyLines;
        this.skipRows = skipRows;
        this.validationMode = validationMode;
        this.onError = onError;
        this.progress = progress;
        this.progressIntervalRows = progressIntervalRows;
    }

    /// <summary>
    /// Controls whether blank lines are silently skipped (default <see langword="true"/>).
    /// </summary>
    public JsonlAotRecordReaderBuilder<T> SkipEmptyLines(bool value = true)
    {
        skipEmptyLines = value;
        return this;
    }

    /// <summary>
    /// Sets the maximum allowed length of a single JSONL line in bytes.
    /// Defaults to 1 MiB.
    /// </summary>
    public JsonlAotRecordReaderBuilder<T> WithMaxLineSize(int bytes)
    {
        maxLineSizeBytes = bytes;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of records that may be read.
    /// </summary>
    public JsonlAotRecordReaderBuilder<T> WithMaxRows(int maxRows)
    {
        maxRowCount = maxRows;
        return this;
    }

    /// <summary>
    /// Skips the specified number of leading data records.
    /// </summary>
    public JsonlAotRecordReaderBuilder<T> SkipRows(int n)
    {
        skipRows = n;
        return this;
    }

    /// <summary>
    /// Sets a progress reporter invoked every <paramref name="intervalRows"/> records.
    /// </summary>
    public JsonlAotRecordReaderBuilder<T> WithProgress(IProgress<JsonlProgress> progress, int intervalRows = 1000)
    {
        ArgumentNullException.ThrowIfNull(progress);
        this.progress = progress;
        progressIntervalRows = intervalRows;
        return this;
    }

    /// <summary>
    /// Sets the validation mode (Strict by default — throws after enumeration if errors were collected).
    /// </summary>
    public JsonlAotRecordReaderBuilder<T> WithValidationMode(ValidationMode mode)
    {
        validationMode = mode;
        return this;
    }

    /// <summary>
    /// Registers a callback invoked when a line fails to deserialize.
    /// </summary>
    public JsonlAotRecordReaderBuilder<T> OnError(JsonlDeserializeErrorHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        onError = handler;
        return this;
    }

    /// <summary>
    /// Reads records from a JSONL string.
    /// </summary>
    public JsonlRecordReader<T> FromText(string jsonl)
    {
        ArgumentNullException.ThrowIfNull(jsonl);
        return CreateReader(new Utf8TextStream(jsonl), leaveOpen: false);
    }

    /// <summary>
    /// Reads records from a JSONL file.
    /// </summary>
    public JsonlRecordReader<T> FromFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Stream stream = new CompressedFile(path).OpenRead();
        try
        {
            return CreateReader(stream, leaveOpen: false);
        }
        catch
        {
            // The reader owns the file only once it exists; close it if options validation fails.
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads records from a UTF-8 JSONL stream.
    /// </summary>
    public JsonlRecordReader<T> FromStream(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return CreateReader(stream, leaveOpen);
    }

    /// <summary>
    /// Asynchronously reads records from a JSONL file without loading the entire file into memory.
    /// </summary>
    public IAsyncEnumerable<T> FromFileAsync(string path, CancellationToken cancellationToken = default)
    {
        // As before, a missing path is reported when enumeration starts.
        return EnumerateStreamAsync(
            () => new CompressedFile(path ?? throw new ArgumentNullException(nameof(path))).OpenAsyncSequentialRead(),
            leaveOpen: false,
            cancellationToken);
    }

    /// <summary>
    /// Asynchronously reads records from a stream without loading the entire stream into memory.
    /// </summary>
    public IAsyncEnumerable<T> FromStreamAsync(Stream stream, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        return EnumerateStreamAsync(() => stream ?? throw new ArgumentNullException(nameof(stream)), leaveOpen, cancellationToken);
    }

    /// <summary>
    /// Asynchronously reads records from a <see cref="PipeReader"/>.
    /// </summary>
    public IAsyncEnumerable<T> FromPipeReaderAsync(PipeReader reader, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return EnumeratePipeAsync(reader, cancellationToken);
    }

    private JsonlReadOptions BuildOptions() => new()
    {
        MaxLineSizeBytes = maxLineSizeBytes,
        MaxRowCount = maxRowCount,
        SkipEmptyLines = skipEmptyLines,
        SkipRows = skipRows,
        ValidationMode = validationMode,
        OnError = onError,
        Progress = progress,
        ProgressIntervalRows = progressIntervalRows
    };

    private JsonlRecordReader<T> CreateReader(Stream stream, bool leaveOpen)
        => new(stream, typeInfo, BuildOptions(), leaveOpen);

    private IAsyncEnumerable<T> EnumeratePipeAsync(PipeReader reader, CancellationToken cancellationToken)
    {
        JsonlReadOptions options = BuildOptions();
        return new JsonlPipeRecordEnumerator<T>(reader, options, new JsonlLineDeserializer<T>(typeInfo, options)).EnumerateAsync(cancellationToken);
    }

    private IAsyncEnumerable<T> EnumerateStreamAsync(Func<Stream> openStream, bool leaveOpen, CancellationToken cancellationToken)
    {
        // The settings of the builder count when enumeration starts.
        return new JsonlStreamRecordEnumerator<T>(openStream, leaveOpen, () =>
        {
            JsonlReadOptions options = BuildOptions();
            return (options, new JsonlLineDeserializer<T>(typeInfo, options));
        }).EnumerateAsync(cancellationToken);
    }
}
