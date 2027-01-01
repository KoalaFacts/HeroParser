using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using HeroParser.Validation;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// Low-level JSONL stream writer. Serializes each record as <see cref="JsonSerializer"/> does and emits a configurable newline.
/// </summary>
public sealed class JsonlStreamWriter : IDisposable, IAsyncDisposable
{
    // Combined writes go to the stream once this many bytes are ready.
    private const int COMBINED_WRITE_SIZE = 32 * 1024;

    private readonly Stream stream;
    private readonly bool leaveOpen;
    private readonly JsonlOutputBuffer output = new();
    private Utf8JsonWriter? writer;
    private readonly byte[] newlineBytes;
    private readonly JsonlWriteOptions options;
    private JsonSerializerOptions? effectiveSerializerOptions;
    private object? generatedWriter;
    private object? generatedWriterKey;
    private long recordIndex;
    private bool needsTrailingNewline;
    private (long Records, long Bytes, bool NeedsTrailingNewline) delivered;
    private bool disposed;

    /// <summary>
    /// Initializes a new <see cref="JsonlStreamWriter"/>.
    /// </summary>
    /// <param name="stream">The destination stream.</param>
    /// <param name="options">Writer options.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the underlying stream is left open on dispose.</param>
    public JsonlStreamWriter(Stream stream, JsonlWriteOptions? options = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        this.stream = stream;
        this.leaveOpen = leaveOpen;
        this.options = options ?? JsonlWriteOptions.Default;
        this.options.Validate();

        newlineBytes = Encoding.UTF8.GetBytes(this.options.NewLine);
    }

    /// <summary>
    /// Gets whether records may wait in memory for later ones, so that the stream sees fewer and larger writes.
    /// </summary>
    internal bool CombinesWrites { get; init; }

    /// <summary>
    /// Whether all records exist already. If not, the source may be slow, and each record should reach a caller's stream at once.
    /// </summary>
    internal static bool AreInMemory<T>(IEnumerable<T> records)
        => records is ICollection<T> or IReadOnlyCollection<T> or System.Collections.ICollection;

    /// <summary>Gets the number of records successfully written.</summary>
    public long RecordsWritten { get; private set; }

    /// <summary>Gets the total byte count written to the underlying stream.</summary>
    public long BytesWritten { get; private set; }

    /// <summary>
    /// Writes a record using a <see cref="JsonTypeInfo{T}"/> (AOT-safe).
    /// </summary>
    public void WriteRecord<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (TryAppendRecord(value, typeInfo) && MustWriteOut)
            WriteOut();
    }

    /// <summary>
    /// Writes a record using reflection-based <see cref="JsonSerializer"/>.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public void WriteRecord<T>(T value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (TryAppendRecord(value) && MustWriteOut)
            WriteOut();
    }

    /// <summary>
    /// Asynchronously writes a record using a <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public ValueTask WriteRecordAsync<T>(T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(typeInfo);
            return TryAppendRecord(value, typeInfo) && MustWriteOut ? WriteOutAsync(cancellationToken) : ValueTask.CompletedTask;
        }
        catch (Exception ex)
        {
            return ValueTask.FromException(ex);
        }
    }

    /// <summary>
    /// Asynchronously writes a record using reflection-based <see cref="JsonSerializer"/>.
    /// </summary>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    public ValueTask WriteRecordAsync<T>(T value, CancellationToken cancellationToken = default)
    {
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return TryAppendRecord(value) && MustWriteOut ? WriteOutAsync(cancellationToken) : ValueTask.CompletedTask;
        }
        catch (Exception ex)
        {
            return ValueTask.FromException(ex);
        }
    }

    /// <summary>
    /// Gets whether all output stays in memory for <see cref="GetText"/>, and nothing goes to the stream.
    /// </summary>
    internal bool KeepsOutput { get; init; }

    /// <summary>Gets the text of all records. Requires <see cref="KeepsOutput"/>.</summary>
    internal string GetText() => Encoding.UTF8.GetString(output.WrittenMemory.Span);

    private bool MustWriteOut => !KeepsOutput && (!CombinesWrites || output.Length >= COMBINED_WRITE_SIZE);

    /// <summary>Appends a record to the output buffer.</summary>
    /// <returns><see langword="false"/> when the error handler skipped the record.</returns>
    private bool TryAppendRecord<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        EnforcePreWriteLimits();
        long currentIndex = recordIndex++;
        int start = output.Length;
        int jsonStart = BeginRecord();
        bool appended = false;
        try
        {
            bool needsValidation = true;
            try
            {
                if (!ReferenceEquals(generatedWriterKey, typeInfo))
                {
                    generatedWriter = JsonlGeneratedWriter<T>.Create(typeInfo);
                    generatedWriterKey = typeInfo;
                }
                if (generatedWriter is JsonlGeneratedWriter<T> generated && generated.TryWrite(value, output, Encoder))
                    needsValidation = generated.NeedsValidation(value);
                else
                    SerializeTo(jsonStart, value, typeInfo);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                HandleSerializeFailure(ex, currentIndex);
                return false;
            }

            if (needsValidation
                && ValidateAotRecord(value, typeInfo, currentIndex, output.WrittenMemory.Span[jsonStart..])
                && !JsonlTypeInfoRecordValidator.IsEmptyJsonObject(output.WrittenMemory.Span[jsonStart..]))
            {
                throw JsonlTypeInfoRecordValidator.CreateUnsupportedStrictContractException(value?.GetType() ?? typeInfo.Type);
            }

            CompleteRecord(start);
            appended = true;
            return true;
        }
        finally
        {
            if (!appended)
                output.Truncate(start);
        }
    }

    /// <summary>Appends a record to the output buffer, using reflection when no generated writer applies.</summary>
    /// <returns><see langword="false"/> when the error handler skipped the record.</returns>
    [RequiresUnreferencedCode("JSONL serialization without a JsonTypeInfo<T> uses reflection. Use the JsonTypeInfo<T> overload for AOT.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    private bool TryAppendRecord<T>(T value)
    {
        EnforcePreWriteLimits();
        long currentIndex = recordIndex++;
        int start = output.Length;
        int jsonStart = BeginRecord();
        bool appended = false;
        try
        {
            bool needsValidation = true;
            try
            {
                JsonSerializerOptions serializerOptions = GetEffectiveSerializerOptions();
                if (!ReferenceEquals(generatedWriterKey, typeof(T)))
                {
                    if (!serializerOptions.IsReadOnly)
                        serializerOptions.MakeReadOnly(populateMissingResolver: true);
                    generatedWriter = JsonlGeneratedWriter<T>.Create(serializerOptions.GetTypeInfo(typeof(T)));
                    generatedWriterKey = typeof(T);
                }
                if (generatedWriter is JsonlGeneratedWriter<T> generated && generated.TryWrite(value, output, Encoder))
                {
                    needsValidation = generated.NeedsValidation(value);
                }
                else
                {
                    Utf8JsonWriter target = ResetWriter(jsonStart);
                    JsonSerializer.Serialize(target, value, serializerOptions);
                    target.Flush();
                }
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                HandleSerializeFailure(ex, currentIndex);
                return false;
            }

            if (needsValidation
                && ValidateReflectionRecord(value, currentIndex, output.WrittenMemory.Span[jsonStart..])
                && !JsonlTypeInfoRecordValidator.IsEmptyJsonObject(output.WrittenMemory.Span[jsonStart..]))
            {
                throw JsonlTypeInfoRecordValidator.CreateUnsupportedStrictContractException(value?.GetType() ?? typeof(T));
            }

            CompleteRecord(start);
            appended = true;
            return true;
        }
        finally
        {
            if (!appended)
                output.Truncate(start);
        }
    }

    private JavaScriptEncoder? Encoder => options.SerializerOptions?.Encoder;

    private void SerializeTo<T>(int jsonStart, T value, JsonTypeInfo<T> typeInfo)
    {
        Utf8JsonWriter target = ResetWriter(jsonStart);
        JsonSerializer.Serialize(target, value, typeInfo);
        target.Flush();
    }

    private Utf8JsonWriter ResetWriter(int jsonStart)
    {
        output.Truncate(jsonStart);
        if (writer is null)
        {
            writer = new Utf8JsonWriter(output, new JsonWriterOptions
            {
                Indented = false,
                SkipValidation = false,
                Encoder = Encoder
            });
        }
        else
        {
            writer.Reset(output);
        }
        return writer;
    }

    /// <summary>Separates the next record from the one before it, and returns where its JSON starts.</summary>
    private int BeginRecord()
    {
        if (needsTrailingNewline)
            output.Write(newlineBytes);
        return output.Length;
    }

    private void CompleteRecord(int start)
    {
        long added = output.Length - start;
        long finalNewline = options.WriteFinalNewline ? newlineBytes.Length : 0;
        EnforceMaxOutputSize(BytesWritten + added + finalNewline);
        BytesWritten += added;
        RecordsWritten++;
        needsTrailingNewline = true;
    }

    private void WriteOut()
    {
        if (output.Length == 0 || KeepsOutput)
            return;
        try
        {
            stream.Write(output.WrittenMemory.Span);
            MarkDelivered();
        }
        catch
        {
            RestoreDelivered();
            throw;
        }
        finally
        {
            // After a failure nobody knows how much arrived, so the bytes are never sent again.
            output.Truncate(0);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteOutAsync(CancellationToken cancellationToken)
    {
        if (output.Length == 0 || KeepsOutput)
            return;
        try
        {
            await stream.WriteAsync(output.WrittenMemory, cancellationToken).ConfigureAwait(false);
            MarkDelivered();
        }
        catch
        {
            RestoreDelivered();
            throw;
        }
        finally
        {
            output.Truncate(0);
        }
    }

    private void MarkDelivered() => delivered = (RecordsWritten, BytesWritten, needsTrailingNewline);

    /// <summary>Forgets the records of a failed write, so that the caller can write them again.</summary>
    private void RestoreDelivered() => (RecordsWritten, BytesWritten, needsTrailingNewline) = delivered;

    private JsonSerializerOptions GetEffectiveSerializerOptions()
        => effectiveSerializerOptions ??= BigIntegerJsonConverter.ResolveOptions(options.SerializerOptions);

    /// <summary>
    /// Flushes any pending bytes (and emits a trailing newline if <see cref="JsonlWriteOptions.WriteFinalNewline"/> is set).
    /// </summary>
    public void Flush()
    {
        if (disposed) return;
        if (options.WriteFinalNewline && needsTrailingNewline)
        {
            EnforceMaxOutputSize(BytesWritten + newlineBytes.Length);
            output.Write(newlineBytes);
            BytesWritten += newlineBytes.Length;
            needsTrailingNewline = false;
        }
        WriteOut();
        stream.Flush();
    }

    /// <summary>
    /// Asynchronously flushes any pending bytes.
    /// </summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        if (disposed) return;
        if (options.WriteFinalNewline && needsTrailingNewline)
        {
            EnforceMaxOutputSize(BytesWritten + newlineBytes.Length);
            output.Write(newlineBytes);
            BytesWritten += newlineBytes.Length;
            needsTrailingNewline = false;
        }
        await WriteOutAsync(cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnforcePreWriteLimits()
    {
        if (options.MaxRowCount is { } cap && RecordsWritten >= cap)
        {
            throw new JsonlException(
                JsonlErrorCode.OutputSizeExceeded,
                string.Create(CultureInfo.InvariantCulture, $"MaxRowCount of {cap:N0} exceeded."));
        }
    }

    private static bool CanUseGeneratedWriteValidator(JsonTypeInfo typeInfo)
        => typeInfo.Kind == JsonTypeInfoKind.Object
            && typeInfo.Properties.Count == 0
            && typeInfo.OriginatingResolver is JsonSerializerContext
            && typeInfo.Options.TypeInfoResolver is JsonSerializerContext
            && typeInfo.Options.TypeInfoResolverChain.Count <= 1
            && typeInfo.OnSerialized is null
            && !typeInfo.Options.IncludeFields
            && !typeInfo.Options.IgnoreReadOnlyProperties
            && !typeInfo.Options.IgnoreReadOnlyFields
            && typeInfo.Options.DefaultIgnoreCondition == JsonIgnoreCondition.Never
            && typeInfo.Options.Converters.Count == 0;

    private bool ValidateAotRecord<T>(T value, JsonTypeInfo<T> typeInfo, long currentIndex, ReadOnlySpan<byte> json)
    {
        if (options.ValidationMode != ValidationMode.Strict || value is null)
            return false;

        int rowNumber = (int)Math.Min(currentIndex + 1, int.MaxValue);
        JsonTypeInfo effectiveTypeInfo = JsonlTypeInfoRecordValidator.ResolveEffectiveWriteTypeInfo(value, typeInfo);
        Reading.Binders.JsonlRecordBinderFactory.TryGetValidator<T>(out var validator);
        if (effectiveTypeInfo.Type == typeof(T)
            && value is not IJsonOnSerialized
            && CanUseGeneratedWriteValidator(effectiveTypeInfo)
            && validator is not null)
        {
            validator.Validate(value, rowNumber);
            return false;
        }

        return JsonlTypeInfoRecordValidator.Instance.Validate(value, effectiveTypeInfo, json, rowNumber, validator);
    }

    [RequiresUnreferencedCode("JSONL write validation without [GenerateBinder] uses reflection to inspect [Validate] attributes.")]
    [RequiresDynamicCode("JSONL serialization without a JsonTypeInfo<T> uses runtime code generation.")]
    private bool ValidateReflectionRecord<T>(T value, long currentIndex, ReadOnlySpan<byte> json)
    {
        if (options.ValidationMode != ValidationMode.Strict || value is null)
            return false;

        int rowNumber = (int)Math.Min(currentIndex + 1, int.MaxValue);
        JsonSerializerOptions effectiveOptions = GetEffectiveSerializerOptions();
        if (!effectiveOptions.IsReadOnly)
            effectiveOptions.MakeReadOnly(populateMissingResolver: true);
        JsonTypeInfo declaredTypeInfo = effectiveOptions.GetTypeInfo(typeof(T));
        JsonTypeInfo effectiveTypeInfo = JsonlTypeInfoRecordValidator.ResolveEffectiveWriteTypeInfo(value, declaredTypeInfo);
        return JsonlTypeInfoRecordValidator.Instance.Validate(value, effectiveTypeInfo, json, rowNumber);
    }

    private void HandleSerializeFailure(Exception ex, long failedIndex)
    {
        if (options.OnError is not null)
        {
            var ctx = new JsonlSerializeErrorContext
            {
                RecordIndex = failedIndex,
                SourceType = ex.GetType()
            };
            if (options.OnError(ctx, ex) == JsonlSerializeErrorAction.SkipRecord)
                return;
        }
        throw new JsonlException(JsonlErrorCode.SerializeError, $"Failed to serialize record at index {failedIndex}: {ex.Message}", failedIndex + 1, ex);
    }

    private void EnforceMaxOutputSize(long projectedBytes)
    {
        if (options.MaxOutputSize is { } cap && projectedBytes > cap)
        {
            throw new JsonlException(
                JsonlErrorCode.OutputSizeExceeded,
                string.Create(CultureInfo.InvariantCulture, $"Output size of {projectedBytes:N0} bytes exceeds MaxOutputSize of {cap:N0} bytes."));
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (disposed) return;
        try { Flush(); } catch { /* swallow to avoid masking earlier exception */ }
        writer?.Dispose();
        output.Dispose();
        if (!leaveOpen) stream.Dispose();
        disposed = true;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        try { await FlushAsync().ConfigureAwait(false); } catch { /* swallow to avoid masking earlier exception */ }
        writer?.Dispose();
        output.Dispose();
        if (!leaveOpen) await stream.DisposeAsync().ConfigureAwait(false);
        disposed = true;
    }
}
