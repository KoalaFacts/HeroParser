using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading;

namespace HeroParser;

public static partial class Jsonl
{
    /// <summary>
    /// Asynchronously deserializes records from a JSONL stream using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static IAsyncEnumerable<T> DeserializeRecordsAsync<T>(
        Stream stream,
        JsonlReadOptions? options = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        options ??= JsonlReadOptions.Default;
        return new JsonlStreamRecordEnumerator<T>(() => stream, leaveOpen, () => (options, new JsonlLineDeserializer<T>(options))).EnumerateAsync(cancellationToken);
    }

    /// <summary>
    /// Asynchronously deserializes records from a JSONL stream using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static IAsyncEnumerable<T> DeserializeRecordsAsync<T>(
        Stream stream,
        JsonTypeInfo<T> typeInfo,
        JsonlReadOptions? options = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(typeInfo);
        options ??= JsonlReadOptions.Default;
        return new JsonlStreamRecordEnumerator<T>(() => stream, leaveOpen, () => (options, new JsonlLineDeserializer<T>(typeInfo, options))).EnumerateAsync(cancellationToken);
    }

    /// <summary>
    /// Asynchronously deserializes records from a <see cref="PipeReader"/> using reflection.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public static IAsyncEnumerable<T> DeserializeRecordsAsync<T>(
        PipeReader reader,
        JsonlReadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= JsonlReadOptions.Default;
        return new JsonlPipeRecordEnumerator<T>(reader, options, new JsonlLineDeserializer<T>(options)).EnumerateAsync(cancellationToken);
    }

    /// <summary>
    /// Asynchronously deserializes records from a <see cref="PipeReader"/> using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static IAsyncEnumerable<T> DeserializeRecordsAsync<T>(
        PipeReader reader,
        JsonTypeInfo<T> typeInfo,
        JsonlReadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(typeInfo);
        options ??= JsonlReadOptions.Default;
        return new JsonlPipeRecordEnumerator<T>(reader, options, new JsonlLineDeserializer<T>(typeInfo, options)).EnumerateAsync(cancellationToken);
    }

    /// <summary>
    /// Asynchronously enumerates raw JSONL lines (with line numbers) from a <see cref="PipeReader"/>.
    /// </summary>
    public static IAsyncEnumerable<JsonlLine> ReadLinesAsync(
        PipeReader reader,
        JsonlReadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new JsonlPipeLineReader(reader, options ?? JsonlReadOptions.Default).ReadLinesAsync(cancellationToken);
    }
}
