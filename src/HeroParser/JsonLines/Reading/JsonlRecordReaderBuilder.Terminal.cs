using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HeroParser.Internal;

namespace HeroParser.JsonLines.Reading;

public sealed partial class JsonlRecordReaderBuilder<T>
{
    /// <summary>
    /// Reads records from a JSONL string using a <see cref="JsonTypeInfo{T}"/> for AOT-safe deserialization.
    /// </summary>
    public JsonlRecordReader<T> FromText(string jsonl, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(jsonl);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).FromText(jsonl);
    }

    /// <summary>
    /// Reads records from a JSONL file using a <see cref="JsonTypeInfo{T}"/> for AOT-safe deserialization.
    /// </summary>
    public JsonlRecordReader<T> FromFile(string path, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).FromFile(path);
    }

    /// <summary>
    /// Reads records from a UTF-8 JSONL stream using a <see cref="JsonTypeInfo{T}"/> for AOT-safe deserialization.
    /// </summary>
    public JsonlRecordReader<T> FromStream(Stream stream, JsonTypeInfo<T> typeInfo, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).FromStream(stream, leaveOpen);
    }

    /// <summary>
    /// Asynchronously reads records from a JSONL file without loading the entire file into memory using a <see cref="JsonTypeInfo{T}"/> for AOT-safe deserialization.
    /// </summary>
    public IAsyncEnumerable<T> FromFileAsync(
        string path,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).FromFileAsync(path, cancellationToken);
    }

    /// <summary>
    /// Asynchronously reads records from a stream without loading the entire stream into memory using a <see cref="JsonTypeInfo{T}"/> for AOT-safe deserialization.
    /// </summary>
    public IAsyncEnumerable<T> FromStreamAsync(
        Stream stream,
        JsonTypeInfo<T> typeInfo,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).FromStreamAsync(stream, leaveOpen, cancellationToken);
    }

    /// <summary>
    /// Asynchronously reads records from a <see cref="PipeReader"/> using a <see cref="JsonTypeInfo{T}"/> for AOT-safe deserialization.
    /// </summary>
    public IAsyncEnumerable<T> FromPipeReaderAsync(PipeReader reader, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return WithTypeInfo(typeInfo).FromPipeReaderAsync(reader, cancellationToken);
    }

    /// <summary>
    /// Reads records from a JSONL string.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public JsonlRecordReader<T> FromText(string jsonl)
    {
        ArgumentNullException.ThrowIfNull(jsonl);
        byte[] utf8 = Encoding.UTF8.GetBytes(jsonl);
        return CreateReader(new MemoryStream(utf8, writable: false), leaveOpen: false);
    }

    /// <summary>
    /// Reads records from a JSONL file.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public JsonlRecordReader<T> FromFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return CreateFileReader(path);
    }

    /// <summary>
    /// Reads records from a UTF-8 JSONL stream.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public JsonlRecordReader<T> FromStream(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return CreateReader(stream, leaveOpen);
    }

    /// <summary>
    /// Asynchronously reads records from a JSONL file without loading the entire file into memory.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public async IAsyncEnumerable<T> FromFileAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);

        Stream stream = new CompressedFile(path).OpenRead(
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var streamDisposal = stream.ConfigureAwait(false);

        PipeReader pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: JsonlPipeLineReader.STREAM_READ_SIZE));
        bool bodyFaulted = false;
        try
        {
            var enumerator = EnumeratePipeAsync(pipe, cancellationToken).GetAsyncEnumerator(cancellationToken);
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
            await CompletePipeOnExitAsync(pipe, suppressCleanupFailure: bodyFaulted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asynchronously reads records from a stream without loading the entire stream into memory.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public async IAsyncEnumerable<T> FromStreamAsync(
        Stream stream,
        bool leaveOpen = true,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        PipeReader pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: JsonlPipeLineReader.STREAM_READ_SIZE, leaveOpen: leaveOpen));
        bool bodyFaulted = false;
        try
        {
            var enumerator = EnumeratePipeAsync(pipe, cancellationToken).GetAsyncEnumerator(cancellationToken);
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
            await CompletePipeOnExitAsync(pipe, suppressCleanupFailure: bodyFaulted).ConfigureAwait(false);
        }
    }

    private static ValueTask CompletePipeOnExitAsync(PipeReader pipe, bool suppressCleanupFailure)
        => PipeAbandonedReadRegistry.CompletePipeSafelyAsync(pipe, suppressCleanupFailure);

    /// <summary>
    /// Asynchronously reads records from a <see cref="PipeReader"/>.
    /// </summary>
    [RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public IAsyncEnumerable<T> FromPipeReaderAsync(PipeReader reader, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return EnumeratePipeAsync(reader, cancellationToken);
    }

    private IAsyncEnumerable<T> EnumeratePipeAsync(
        PipeReader reader,
        CancellationToken cancellationToken)
    {
        JsonlReadOptions options = BuildOptions();
        Binders.IJsonlSourceBinder<byte, T>? binder = null;
        if (options.SerializerOptions is null)
            Binders.JsonlRecordBinderFactory.TryGetByteBinder<T>(out binder);
        Binders.JsonlRecordBinderFactory.TryGetValidator<T>(out var validator);
        JsonSerializerOptions? effectiveSerializerOptions = binder is null || binder is Binders.IJsonlTryByteBinder<T>
            ? BigIntegerJsonConverter.ResolveOptions(options.SerializerOptions)
            : null;
        JsonTypeInfo? activeTypeInfo = null;

        return new JsonlPipeRecordEnumerator<T>(
            reader,
            options,
            (bytes, lineNumber) => DeserializeLine(
                bytes,
                lineNumber,
                binder,
                validator,
                effectiveSerializerOptions,
                ref activeTypeInfo,
                options.ValidationMode))
            .EnumerateAsync(cancellationToken);
    }

    private static T? DeserializeLine(
        ReadOnlySpan<byte> bytes,
        long lineNumber,
        Binders.IJsonlSourceBinder<byte, T>? binder,
        Binders.IJsonlRecordValidator<T>? validator,
        JsonSerializerOptions? effectiveSerializerOptions,
        ref JsonTypeInfo? activeTypeInfo,
        Validation.ValidationMode validationMode)
    {
        if (binder is not null && default(T) is null && new JsonlValidationHelper().IsJsonNullLiteral(bytes))
        {
            return default;
        }

        if (binder is Binders.IJsonlTryByteBinder<T> tryBinder && tryBinder.TryBind(bytes, out var bound))
        {
            return bound;
        }

        if (binder is not null && binder is not Binders.IJsonlTryByteBinder<T>)
        {
            return binder.Bind(bytes);
        }

        T? value = DeserializeReflectionInstance(bytes, effectiveSerializerOptions);
        if (value is not null)
        {
            activeTypeInfo ??= TryGetReflectionTypeInfo(effectiveSerializerOptions);
            JsonlReadContractValidator.Instance.ValidateDeserialized(
                value,
                bytes,
                activeTypeInfo,
                validator,
                (int)Math.Min(lineNumber, int.MaxValue),
                validationMode);
        }
        return value;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection path is gated by [RequiresUnreferencedCode] on the public async terminals; callers using WithTypeInfo never reach this branch.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection path is gated by [RequiresDynamicCode] on the public async terminals; callers using WithTypeInfo never reach this branch.")]
    private static T? DeserializeReflectionInstance(ReadOnlySpan<byte> utf8, JsonSerializerOptions? options)
        => JsonSerializer.Deserialize<T>(utf8, options);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection path is gated by [RequiresUnreferencedCode] on the public async terminals; callers using WithTypeInfo never reach this branch.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection path is gated by [RequiresDynamicCode] on the public async terminals; callers using WithTypeInfo never reach this branch.")]
    private static JsonTypeInfo? TryGetReflectionTypeInfo(JsonSerializerOptions? options)
        => options is null ? null : JsonlReadContractValidator.TryGetTypeInfo<T>(options);
}
