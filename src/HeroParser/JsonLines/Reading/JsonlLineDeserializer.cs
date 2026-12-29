using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Turns JSONL lines into records, with a generated binder where possible and <see cref="JsonSerializer"/> otherwise.
/// </summary>
internal sealed class JsonlLineDeserializer<T>
{
    private readonly JsonTypeInfo<T>? typeInfo;
    private readonly IJsonlSourceBinder<byte, T>? binder;
    private readonly IJsonlTryByteBinder<T>? tryBinder;
    private readonly IJsonlRecordValidator<T>? validator;
    private readonly JsonSerializerOptions? serializerOptions;
    private readonly Validation.ValidationMode validationMode;
    private JsonTypeInfo? contractTypeInfo;
    private JsonlSerializerBinder<T>? serializerBinder;
    private bool serializerBinderResolved;

    /// <summary>Creates a deserializer that follows the contract of <paramref name="typeInfo"/>.</summary>
    public JsonlLineDeserializer(JsonTypeInfo<T> typeInfo, JsonlReadOptions options)
    {
        this.typeInfo = typeInfo;
        contractTypeInfo = typeInfo;
        validationMode = options.ValidationMode;
        JsonlRecordBinderFactory.TryGetValidator<T>(out validator);
    }

    /// <summary>Creates a deserializer that uses reflection when no generated binder applies.</summary>
    [RequiresUnreferencedCode("JSON deserialization without JsonTypeInfo<T> uses reflection. Pass a JsonTypeInfo<T> from a JsonSerializerContext for AOT/trimming support.")]
    [RequiresDynamicCode("JSON deserialization without JsonTypeInfo<T> uses runtime code generation.")]
    public JsonlLineDeserializer(JsonlReadOptions options)
    {
        validationMode = options.ValidationMode;
        if (options.SerializerOptions is null)
            JsonlRecordBinderFactory.TryGetByteBinder<T>(out binder);
        tryBinder = binder as IJsonlTryByteBinder<T>;
        JsonlRecordBinderFactory.TryGetValidator<T>(out validator);
        if (binder is null || tryBinder is not null)
            serializerOptions = BigIntegerJsonConverter.ResolveOptions(options.SerializerOptions);
    }

    /// <summary>Deserializes one line.</summary>
    public T? Deserialize(ReadOnlySpan<byte> utf8, long lineNumber)
    {
        if (binder is not null)
        {
            if (default(T) is null && new JsonlValidationHelper().IsJsonNullLiteral(utf8))
                return default;
            if (tryBinder is null)
                return binder.Bind(utf8);
            if (tryBinder.TryBind(utf8, out var bound))
                return bound;
        }

        return DeserializeWithSerializer(utf8, lineNumber);
    }

    private T? DeserializeWithSerializer(ReadOnlySpan<byte> utf8, long lineNumber)
    {
        if (!serializerBinderResolved)
            ResolveSerializerBinder();

        bool isBound = false;
        T? value = default;
        if (serializerBinder is not null)
        {
            isBound = serializerBinder.TryBind(utf8, out value);
            if (isBound && !serializerBinder.NeedsValidation)
                return value;
        }

        if (!isBound)
            value = typeInfo is not null ? JsonSerializer.Deserialize(utf8, typeInfo) : DeserializeReflection(utf8);

        if (value is not null)
        {
            contractTypeInfo ??= JsonlReadContractValidator.TryGetTypeInfo<T>(serializerOptions!);
            JsonlReadContractValidator.Instance.ValidateDeserialized(
                value,
                utf8,
                contractTypeInfo,
                validator,
                (int)Math.Min(lineNumber, int.MaxValue),
                validationMode);
        }
        return value;
    }

    private void ResolveSerializerBinder()
    {
        // Without a JsonTypeInfo<T>, the options have metadata only after the serializer has used them once.
        JsonTypeInfo? resolved = contractTypeInfo;
        if (resolved is null && serializerOptions is { IsReadOnly: true })
            resolved = JsonlReadContractValidator.TryGetTypeInfo<T>(serializerOptions);
        if (resolved is null)
            return;

        serializerBinderResolved = true;
        if (binder is null)
            serializerBinder = JsonlSerializerBinder<T>.Create(resolved);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection path is gated by the [RequiresUnreferencedCode] constructor; callers using JsonTypeInfo<T> never reach this branch.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection path is gated by the [RequiresDynamicCode] constructor; callers using JsonTypeInfo<T> never reach this branch.")]
    private T? DeserializeReflection(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize<T>(utf8, serializerOptions);
}
