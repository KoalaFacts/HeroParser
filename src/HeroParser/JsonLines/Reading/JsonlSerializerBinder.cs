using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;
using HeroParser.JsonLines.Reading.Runtime;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Reads lines in place of <see cref="System.Text.Json.JsonSerializer"/> where both give the same record: with a generated
/// binder, or with a reader built at run time for types without one.
/// </summary>
internal sealed class JsonlSerializerBinder<T>
{
    private static readonly ConditionalWeakTable<JsonTypeInfo, Resolution> cache = [];

    private readonly IJsonlSerializerStandIn<T>? standIn;
    private readonly JsonlRuntimeCompilation<JsonlObjectReader<T>>? compilation;
    private readonly JsonlNameMatching names;
    private readonly bool declineUnknown;

    private JsonlSerializerBinder(IJsonlSerializerStandIn<T> standIn, JsonlNameMatching names, bool declineUnknown, bool needsValidation)
    {
        this.standIn = standIn;
        this.names = names;
        this.declineUnknown = declineUnknown;
        NeedsValidation = needsValidation;
    }

    private JsonlSerializerBinder(JsonlRuntimeCompilation<JsonlObjectReader<T>> compilation, bool needsValidation)
    {
        this.compilation = compilation;
        NeedsValidation = needsValidation;
    }

    /// <summary>Gets whether bound records still have to pass <see cref="JsonlReadContractValidator"/>.</summary>
    public bool NeedsValidation { get; }

    /// <summary>Creates a binder for a serializer contract, or returns null when only the serializer can read it.</summary>
    public static JsonlSerializerBinder<T>? Create(JsonTypeInfo typeInfo)
        // Metadata that can still change must be checked again next time.
        => typeInfo.IsReadOnly
            ? cache.GetValue(typeInfo, static ti => new Resolution(Resolve(ti))).Binder
            : Resolve(typeInfo);

    private static JsonlSerializerBinder<T>? Resolve(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Type != typeof(T))
            return null;
        if (JsonlRecordBinderFactory.TryGetByteBinder<T>(out var binder)
            && binder is IJsonlSerializerStandIn<T> standIn
            && new JsonlSerializerContract(typeInfo).AllowsGeneratedReads(standIn.Members, out JsonlNameMatching names, out bool declineUnknown))
        {
            return new(standIn, names, declineUnknown, !JsonlReadContractValidator.HasNoRulesBeyond(standIn.CheckedRuleCount, typeInfo));
        }
        if (RuntimeFeature.IsDynamicCodeSupported
            && JsonlRuntimeCompilation<JsonlObjectReader<T>>.IsPossible
            && typeInfo.IsReadOnly
            && new JsonlSerializerContract(typeInfo).AllowsReads(out _))
        {
            var typed = (JsonTypeInfo<T>)typeInfo;
            return new(
                new JsonlRuntimeCompilation<JsonlObjectReader<T>>(() => new JsonlReaderFactory(typed.Options).TryCreateObjectReader(typed)),
                !JsonlReadContractValidator.HasNoRulesBeyond(0, typeInfo));
        }
        return null;
    }

    /// <summary>Binds a line, or declines so that the caller uses the serializer.</summary>
    public bool TryBind(ReadOnlySpan<byte> line, [MaybeNullWhen(false)] out T value)
    {
        if (standIn is null)
        {
            value = default;
            return compilation!.CountRecord() is { } reader && reader.TryReadLine(line, out value!);
        }

        try
        {
            return standIn.TryBindLikeSerializer(line, names, declineUnknown, out value);
        }
        catch (Exception ex) when (ex is NotSupportedException or System.Text.Json.JsonException)
        {
            // From a property of the record. The serializer adds the type and path to the message.
            value = default;
            return false;
        }
    }

    /// <summary>Compiles the reader now if this type uses one.</summary>
    /// <returns>Whether this binder can bind lines.</returns>
    internal bool EnsureCompiled() => standIn is not null || compilation!.Compile() is not null;

    private sealed record Resolution(JsonlSerializerBinder<T>? Binder);
}
