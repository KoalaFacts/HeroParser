using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using HeroParser.Internal;
using HeroParser.JsonLines.Writing;

namespace HeroParser;

public static partial class Jsonl
{
    /// <summary>
    /// Creates a fluent writer builder for the specified record type.
    /// </summary>
    public static JsonlWriterBuilder<T> Write<T>() => new();

    /// <summary>
    /// Creates an AOT-safe fluent writer builder for the specified record type using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static JsonlAotWriterBuilder<T> Write<T>(JsonTypeInfo<T> typeInfo)
        => new(typeInfo);

    /// <summary>
    /// Creates a non-generic fluent writer builder for exporting an <see cref="System.Data.IDataReader"/> without reflection.
    /// </summary>
    public static JsonlWriterBuilder Write() => new();

    /// <summary>
    /// Serializes records to a JSONL string using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static string WriteToText<T>(IEnumerable<T> records, JsonlWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(records);

        using var writer = new JsonlStreamWriter(Stream.Null, options, leaveOpen: true) { KeepsOutput = true };
        foreach (T record in records)
            writer.WriteRecord(record);
        writer.Flush();
        return writer.GetText();
    }

    /// <summary>
    /// Serializes records to a JSONL string using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static string WriteToText<T>(IEnumerable<T> records, JsonTypeInfo<T> typeInfo, JsonlWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);

        using var writer = new JsonlStreamWriter(Stream.Null, options, leaveOpen: true) { KeepsOutput = true };
        foreach (T record in records)
            writer.WriteRecord(record, typeInfo);
        writer.Flush();
        return writer.GetText();
    }

    /// <summary>
    /// Serializes records to a file using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static void WriteToFile<T>(string path, IEnumerable<T> records, JsonlWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        using var stream = OpenRecordFile(path, FileOptions.None);
        using var writer = new JsonlStreamWriter(stream, options, leaveOpen: false) { CombinesWrites = true };
        foreach (T record in records)
            writer.WriteRecord(record);
        writer.Flush();
    }

    /// <summary>
    /// Serializes records to a file using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static void WriteToFile<T>(string path, IEnumerable<T> records, JsonlWriteOptions? options, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        using var stream = OpenRecordFile(path, FileOptions.None);
        using var writer = new JsonlStreamWriter(stream, options, leaveOpen: false) { CombinesWrites = true };
        foreach (T record in records)
            writer.WriteRecord(record, typeInfo);
        writer.Flush();
    }

    /// <summary>
    /// Serializes records to a stream using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static void WriteToStream<T>(Stream stream, IEnumerable<T> records, JsonlWriteOptions? options = null, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        using var writer = new JsonlStreamWriter(stream, options, leaveOpen) { CombinesWrites = JsonlStreamWriter.AreInMemory(records) };
        foreach (T record in records)
            writer.WriteRecord(record);
        writer.Flush();
    }

    /// <summary>
    /// Serializes records to a stream using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static void WriteToStream<T>(Stream stream, IEnumerable<T> records, JsonlWriteOptions? options, JsonTypeInfo<T> typeInfo, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        using var writer = new JsonlStreamWriter(stream, options, leaveOpen) { CombinesWrites = JsonlStreamWriter.AreInMemory(records) };
        foreach (T record in records)
            writer.WriteRecord(record, typeInfo);
        writer.Flush();
    }

    /// <summary>
    /// Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to a file using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static async ValueTask WriteToFileAsync<T>(
        string path,
        IEnumerable<T> records,
        JsonlWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = OpenRecordFile(path, FileOptions.Asynchronous);
        await using var streamDisposal = stream.ConfigureAwait(false);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen: true) { CombinesWrites = true };
        await using var writerDisposal = writer.ConfigureAwait(false);
        foreach (T record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteRecordAsync(record, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to a file using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static async ValueTask WriteToFileAsync<T>(
        string path,
        IEnumerable<T> records,
        JsonlWriteOptions? options,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = OpenRecordFile(path, FileOptions.Asynchronous);
        await using var streamDisposal = stream.ConfigureAwait(false);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen: true) { CombinesWrites = true };
        await using var writerDisposal = writer.ConfigureAwait(false);
        foreach (T record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteRecordAsync(record, typeInfo, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously serializes records to a file using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static async ValueTask WriteToFileAsync<T>(
        string path,
        IAsyncEnumerable<T> records,
        JsonlWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = OpenRecordFile(path, FileOptions.Asynchronous);
        await using var streamDisposal = stream.ConfigureAwait(false);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen: true) { CombinesWrites = true };
        await using var writerDisposal = writer.ConfigureAwait(false);
        await foreach (T record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
            await writer.WriteRecordAsync(record, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously serializes records to a file using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static async ValueTask WriteToFileAsync<T>(
        string path,
        IAsyncEnumerable<T> records,
        JsonlWriteOptions? options,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = OpenRecordFile(path, FileOptions.Asynchronous);
        await using var streamDisposal = stream.ConfigureAwait(false);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen: true) { CombinesWrites = true };
        await using var writerDisposal = writer.ConfigureAwait(false);
        await foreach (T record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
            await writer.WriteRecordAsync(record, typeInfo, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to a stream using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static async ValueTask WriteToStreamAsync<T>(
        Stream stream,
        IEnumerable<T> records,
        JsonlWriteOptions? options = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen) { CombinesWrites = JsonlStreamWriter.AreInMemory(records) };
        await using var writerDisposal = writer.ConfigureAwait(false);
        foreach (T record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteRecordAsync(record, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously serializes an <see cref="IEnumerable{T}"/> sequence of records to a stream using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static async ValueTask WriteToStreamAsync<T>(
        Stream stream,
        IEnumerable<T> records,
        JsonlWriteOptions? options,
        JsonTypeInfo<T> typeInfo,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen) { CombinesWrites = JsonlStreamWriter.AreInMemory(records) };
        await using var writerDisposal = writer.ConfigureAwait(false);
        foreach (T record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteRecordAsync(record, typeInfo, cancellationToken).ConfigureAwait(false);
        }
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously serializes records to a stream using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static async ValueTask WriteToStreamAsync<T>(
        Stream stream,
        IAsyncEnumerable<T> records,
        JsonlWriteOptions? options = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen);
        await using var writerDisposal = writer.ConfigureAwait(false);
        await foreach (T record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
            await writer.WriteRecordAsync(record, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously serializes records to a stream using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static async ValueTask WriteToStreamAsync<T>(
        Stream stream,
        IAsyncEnumerable<T> records,
        JsonlWriteOptions? options,
        JsonTypeInfo<T> typeInfo,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var writer = new JsonlStreamWriter(stream, options, leaveOpen);
        await using var writerDisposal = writer.ConfigureAwait(false);
        await foreach (T record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
            await writer.WriteRecordAsync(record, typeInfo, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a file for records, which arrive in large blocks and need no second buffer.</summary>
    private static Stream OpenRecordFile(string path, FileOptions options)
    {
        var file = new CompressedFile(path);
        return file.IsCompressed ? file.OpenWrite(options: options) : file.OpenWrite(bufferSize: 0, options);
    }
}
