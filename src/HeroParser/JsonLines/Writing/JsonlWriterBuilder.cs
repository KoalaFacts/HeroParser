using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HeroParser.Internal;
using HeroParser.Validation;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// Fluent builder for configuring and executing JSONL writing operations.
/// </summary>
/// <typeparam name="T">The record type to serialize.</typeparam>
public sealed class JsonlWriterBuilder<T>
{
    private JsonSerializerOptions? serializerOptions;
    private string newLine = "\n";
    private Encoding? encoding;
    private int? maxRowCount;
    private long? maxOutputSize;
    private bool writeFinalNewline;
    private JsonlSerializeErrorHandler? onError;
    private ValidationMode validationMode = ValidationMode.Strict;

    internal JsonlWriterBuilder() { }

    /// <summary>Sets serializer options used for reflection-based serialization.</summary>
    public JsonlWriterBuilder<T> WithJsonOptions(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        serializerOptions = options;
        return this;
    }

    /// <summary>Switches to an AOT-safe fluent builder using the provided <see cref="JsonTypeInfo{T}"/>.</summary>
    public JsonlAotWriterBuilder<T> WithTypeInfo(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return new JsonlAotWriterBuilder<T>(
            typeInfo,
            newLine,
            encoding,
            maxRowCount,
            maxOutputSize,
            writeFinalNewline,
            onError,
            validationMode);
    }

    /// <summary>Sets the line separator (default <c>"\n"</c>).</summary>
    public JsonlWriterBuilder<T> WithNewLine(string newLine)
    {
        if (string.IsNullOrEmpty(newLine))
            throw new ArgumentException("NewLine must not be empty.", nameof(newLine));
        this.newLine = newLine;
        return this;
    }

    /// <summary>Sets the output encoding (default UTF-8 without BOM).</summary>
    public JsonlWriterBuilder<T> WithEncoding(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        this.encoding = encoding;
        return this;
    }

    /// <summary>Caps the number of records that may be written.</summary>
    public JsonlWriterBuilder<T> WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        return this;
    }

    /// <summary>Caps the maximum output byte count.</summary>
    public JsonlWriterBuilder<T> WithMaxOutputSize(long? bytes)
    {
        maxOutputSize = bytes;
        return this;
    }

    /// <summary>Whether to emit a final newline after the last record (default <see langword="false"/>).</summary>
    public JsonlWriterBuilder<T> WithFinalNewline(bool value = true)
    {
        writeFinalNewline = value;
        return this;
    }

    /// <summary>Registers a per-record serialization error handler.</summary>
    public JsonlWriterBuilder<T> OnError(JsonlSerializeErrorHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        onError = handler;
        return this;
    }

    /// <summary>Sets the validation mode applied when writing records.</summary>
    public JsonlWriterBuilder<T> WithValidationMode(ValidationMode mode)
    {
        validationMode = mode;
        return this;
    }

    private JsonlWriteOptions BuildOptions() => new()
    {
        SerializerOptions = serializerOptions,
        NewLine = newLine,
        Encoding = encoding,
        MaxRowCount = maxRowCount,
        MaxOutputSize = maxOutputSize,
        WriteFinalNewline = writeFinalNewline,
        OnError = onError,
        ValidationMode = validationMode
    };

    /// <summary>Serializes records to an in-memory UTF-8 string using a <see cref="JsonTypeInfo{T}"/> for AOT-safe serialization.</summary>
    public string ToText(IEnumerable<T> records, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).ToText(records);
    }

    /// <summary>Serializes records to a file using a <see cref="JsonTypeInfo{T}"/> for AOT-safe serialization.</summary>
    public void ToFile(string path, IEnumerable<T> records, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        WithTypeInfo(typeInfo).ToFile(path, records);
    }

    /// <summary>Serializes records to an existing stream using a <see cref="JsonTypeInfo{T}"/> for AOT-safe serialization.</summary>
    public void ToStream(Stream stream, IEnumerable<T> records, JsonTypeInfo<T> typeInfo, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        WithTypeInfo(typeInfo).ToStream(stream, records, leaveOpen);
    }

    /// <summary>Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to a file using a <see cref="JsonTypeInfo{T}"/> for AOT-safe serialization.</summary>
    public ValueTask ToFileAsync(string path, IEnumerable<T> records, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).ToFileAsync(path, records, cancellationToken);
    }

    /// <summary>Asynchronously serializes records to a file using a <see cref="JsonTypeInfo{T}"/> for AOT-safe serialization.</summary>
    public ValueTask ToFileAsync(string path, IAsyncEnumerable<T> records, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).ToFileAsync(path, records, cancellationToken);
    }

    /// <summary>Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to an existing stream using a <see cref="JsonTypeInfo{T}"/> for AOT-safe serialization.</summary>
    public ValueTask ToStreamAsync(Stream stream, IEnumerable<T> records, JsonTypeInfo<T> typeInfo, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).ToStreamAsync(stream, records, leaveOpen, cancellationToken);
    }

    /// <summary>Asynchronously serializes records to an existing stream using a <see cref="JsonTypeInfo{T}"/> for AOT-safe serialization.</summary>
    public ValueTask ToStreamAsync(Stream stream, IAsyncEnumerable<T> records, JsonTypeInfo<T> typeInfo, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).ToStreamAsync(stream, records, leaveOpen, cancellationToken);
    }

    /// <summary>Serializes records to an in-memory UTF-8 string.</summary>
    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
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
    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
    public void ToFile(string path, IEnumerable<T> records)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        using var stream = new CompressedFile(path).OpenWrite();
        WriteToStreamInternal(stream, records, leaveOpen: false, combineWrites: true);
    }

    /// <summary>Serializes records to an existing stream.</summary>
    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
    public void ToStream(Stream stream, IEnumerable<T> records, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        WriteToStreamInternal(stream, records, leaveOpen, JsonlStreamWriter.AreInMemory(records));
    }

    /// <summary>Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to a file.</summary>
    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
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
    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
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
    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
    public ValueTask ToStreamAsync(Stream stream, IEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        return WriteToStreamInternalAsync(stream, records, leaveOpen, JsonlStreamWriter.AreInMemory(records), cancellationToken);
    }

    /// <summary>Asynchronously serializes records to an existing stream.</summary>
    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
    public ValueTask ToStreamAsync(Stream stream, IAsyncEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        return WriteToStreamInternalAsync(stream, records, leaveOpen, combineWrites: false, cancellationToken);
    }

    [RequiresUnreferencedCode("JSONL serialization without WithTypeInfo uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL serialization without WithTypeInfo uses runtime code generation.")]
    private void WriteToStreamInternal(Stream stream, IEnumerable<T> records, bool leaveOpen, bool combineWrites)
    {
        using var writer = new JsonlStreamWriter(stream, BuildOptions(), leaveOpen) { CombinesWrites = combineWrites };
        foreach (T record in records)
        {
            writer.WriteRecord(record);
        }
        writer.Flush();
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection path is gated by [RequiresUnreferencedCode] on the public terminals.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection path is gated by [RequiresDynamicCode] on the public terminals.")]
    private async ValueTask WriteToStreamInternalAsync(Stream stream, IEnumerable<T> records, bool leaveOpen, bool combineWrites, CancellationToken cancellationToken)
    {
        var writer = new JsonlStreamWriter(stream, BuildOptions(), leaveOpen) { CombinesWrites = combineWrites };
        await using var writerDisposal = writer.ConfigureAwait(false);
        foreach (T record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteRecordAsync(record, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection path is gated by [RequiresUnreferencedCode] on the public terminals.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection path is gated by [RequiresDynamicCode] on the public terminals.")]
    private async ValueTask WriteToStreamInternalAsync(Stream stream, IAsyncEnumerable<T> records, bool leaveOpen, bool combineWrites, CancellationToken cancellationToken)
    {
        var writer = new JsonlStreamWriter(stream, BuildOptions(), leaveOpen) { CombinesWrites = combineWrites };
        await using var writerDisposal = writer.ConfigureAwait(false);
        await foreach (T record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteRecordAsync(record, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
