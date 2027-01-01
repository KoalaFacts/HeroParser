using System.Text;
using System.Text.Json.Serialization.Metadata;
using HeroParser.Internal;
using HeroParser.Validation;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// AOT-safe fluent builder for configuring and executing JSONL writing operations using a <see cref="JsonTypeInfo{T}"/>.
/// </summary>
/// <typeparam name="T">The record type to serialize.</typeparam>
public sealed class JsonlAotWriterBuilder<T>
{
    private readonly JsonTypeInfo<T> typeInfo;
    private string newLine = "\n";
    private Encoding? encoding;
    private int? maxRowCount;
    private long? maxOutputSize;
    private bool writeFinalNewline;
    private JsonlSerializeErrorHandler? onError;
    private ValidationMode validationMode = ValidationMode.Strict;

    internal JsonlAotWriterBuilder(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        this.typeInfo = typeInfo;
    }

    internal JsonlAotWriterBuilder(
        JsonTypeInfo<T> typeInfo,
        string newLine,
        Encoding? encoding,
        int? maxRowCount,
        long? maxOutputSize,
        bool writeFinalNewline,
        JsonlSerializeErrorHandler? onError,
        ValidationMode validationMode)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        this.typeInfo = typeInfo;
        this.newLine = newLine;
        this.encoding = encoding;
        this.maxRowCount = maxRowCount;
        this.maxOutputSize = maxOutputSize;
        this.writeFinalNewline = writeFinalNewline;
        this.onError = onError;
        this.validationMode = validationMode;
    }

    /// <summary>Sets the line separator (default <c>"\n"</c>).</summary>
    public JsonlAotWriterBuilder<T> WithNewLine(string newLine)
    {
        if (string.IsNullOrEmpty(newLine))
            throw new ArgumentException("NewLine must not be empty.", nameof(newLine));
        this.newLine = newLine;
        return this;
    }

    /// <summary>Sets the output encoding (default UTF-8 without BOM).</summary>
    public JsonlAotWriterBuilder<T> WithEncoding(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        this.encoding = encoding;
        return this;
    }

    /// <summary>Caps the number of records that may be written.</summary>
    public JsonlAotWriterBuilder<T> WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        return this;
    }

    /// <summary>Caps the maximum output byte count.</summary>
    public JsonlAotWriterBuilder<T> WithMaxOutputSize(long? bytes)
    {
        maxOutputSize = bytes;
        return this;
    }

    /// <summary>Whether to emit a final newline after the last record (default <see langword="false"/>).</summary>
    public JsonlAotWriterBuilder<T> WithFinalNewline(bool value = true)
    {
        writeFinalNewline = value;
        return this;
    }

    /// <summary>Registers a per-record serialization error handler.</summary>
    public JsonlAotWriterBuilder<T> OnError(JsonlSerializeErrorHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        onError = handler;
        return this;
    }

    /// <summary>Sets the validation mode applied when writing records.</summary>
    public JsonlAotWriterBuilder<T> WithValidationMode(ValidationMode mode)
    {
        validationMode = mode;
        return this;
    }

    private JsonlWriteOptions BuildOptions() => new()
    {
        NewLine = newLine,
        Encoding = encoding,
        MaxRowCount = maxRowCount,
        MaxOutputSize = maxOutputSize,
        WriteFinalNewline = writeFinalNewline,
        OnError = onError,
        ValidationMode = validationMode
    };

    /// <summary>Serializes records to an in-memory UTF-8 string.</summary>
    public string ToText(IEnumerable<T> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        int capacity = 4096;
        if (records is System.Collections.ICollection collection)
        {
            capacity = collection.Count * 128;
        }
        else if (records is IReadOnlyCollection<T> readOnlyCollection)
        {
            capacity = readOnlyCollection.Count * 128;
        }

        using var stream = new MemoryStream(capacity);
        WriteToStreamInternal(stream, records, leaveOpen: true, combineWrites: true);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>Serializes records to a file.</summary>
    public void ToFile(string path, IEnumerable<T> records)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        using var stream = new CompressedFile(path).OpenWrite();
        WriteToStreamInternal(stream, records, leaveOpen: false, combineWrites: true);
    }

    /// <summary>Serializes records to an existing stream.</summary>
    public void ToStream(Stream stream, IEnumerable<T> records, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        WriteToStreamInternal(stream, records, leaveOpen, JsonlStreamWriter.AreInMemory(records));
    }

    /// <summary>Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to a file.</summary>
    public async ValueTask ToFileAsync(string path, IEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new CompressedFile(path).OpenWrite(bufferSize: 4096, FileOptions.Asynchronous);
        await using var streamDisposal = stream.ConfigureAwait(false);
        await WriteToStreamInternalAsync(stream, records, leaveOpen: true, combineWrites: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asynchronously serializes records to a file.</summary>
    public async ValueTask ToFileAsync(string path, IAsyncEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new CompressedFile(path).OpenWrite(bufferSize: 4096, FileOptions.Asynchronous);
        await using var streamDisposal = stream.ConfigureAwait(false);
        await WriteToStreamInternalAsync(stream, records, leaveOpen: true, combineWrites: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to an existing stream.</summary>
    public ValueTask ToStreamAsync(Stream stream, IEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        return WriteToStreamInternalAsync(stream, records, leaveOpen, JsonlStreamWriter.AreInMemory(records), cancellationToken);
    }

    /// <summary>Asynchronously serializes records to an existing stream.</summary>
    public ValueTask ToStreamAsync(Stream stream, IAsyncEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        return WriteToStreamInternalAsync(stream, records, leaveOpen, combineWrites: false, cancellationToken);
    }

    private void WriteToStreamInternal(Stream stream, IEnumerable<T> records, bool leaveOpen, bool combineWrites)
    {
        using var writer = new JsonlStreamWriter(stream, BuildOptions(), leaveOpen) { CombinesWrites = combineWrites };
        foreach (T record in records)
        {
            writer.WriteRecord(record, typeInfo);
        }
        writer.Flush();
    }

    private async ValueTask WriteToStreamInternalAsync(Stream stream, IEnumerable<T> records, bool leaveOpen, bool combineWrites, CancellationToken cancellationToken)
    {
        var writer = new JsonlStreamWriter(stream, BuildOptions(), leaveOpen) { CombinesWrites = combineWrites };
        await using var writerDisposal = writer.ConfigureAwait(false);
        foreach (T record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteRecordAsync(record, typeInfo, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WriteToStreamInternalAsync(Stream stream, IAsyncEnumerable<T> records, bool leaveOpen, bool combineWrites, CancellationToken cancellationToken)
    {
        var writer = new JsonlStreamWriter(stream, BuildOptions(), leaveOpen) { CombinesWrites = combineWrites };
        await using var writerDisposal = writer.ConfigureAwait(false);
        await foreach (T record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteRecordAsync(record, typeInfo, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
