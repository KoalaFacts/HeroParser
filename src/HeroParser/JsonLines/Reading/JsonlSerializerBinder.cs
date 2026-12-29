using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Reads lines with a generated binder in place of <see cref="System.Text.Json.JsonSerializer"/> where both give the same record.
/// </summary>
internal sealed class JsonlSerializerBinder<T>
{
    private static readonly ConditionalWeakTable<JsonTypeInfo, Resolution> cache = [];

    private readonly IJsonlSerializerStandIn<T> standIn;
    private readonly JsonlNameMatching names;
    private readonly bool declineUnknown;

    private JsonlSerializerBinder(IJsonlSerializerStandIn<T> standIn, JsonlNameMatching names, bool declineUnknown, bool needsValidation)
    {
        this.standIn = standIn;
        this.names = names;
        this.declineUnknown = declineUnknown;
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
        if (!JsonlRecordBinderFactory.TryGetByteBinder<T>(out var binder)
            || binder is not IJsonlSerializerStandIn<T> standIn
            || typeInfo.Type != typeof(T)
            || !new JsonlSerializerContract(typeInfo).AllowsGeneratedReads(standIn.Members, out JsonlNameMatching names, out bool declineUnknown))
        {
            return null;
        }
        return new(standIn, names, declineUnknown, !JsonlReadContractValidator.HasNoRulesBeyond(standIn.CheckedRuleCount, typeInfo));
    }

    /// <summary>Binds a line, or declines so that the caller uses the serializer.</summary>
    public bool TryBind(ReadOnlySpan<byte> line, [MaybeNullWhen(false)] out T value)
    {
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

    private sealed record Resolution(JsonlSerializerBinder<T>? Binder);
}
