using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines;

/// <summary>
/// Decides whether a <see cref="JsonTypeInfo"/> has no customization, so that generated code gives the same result as
/// <see cref="JsonSerializer"/>. Any setting that is not known to be harmless counts as a customization.
/// </summary>
internal readonly struct JsonlSerializerContract
{
    private readonly JsonTypeInfo typeInfo;

    public JsonlSerializerContract(JsonTypeInfo typeInfo)
    {
        this.typeInfo = typeInfo;
    }

    /// <summary>
    /// Checks whether generated code can read the type, and if so which names it must accept.
    /// </summary>
    public bool AllowsGeneratedReads(
        IReadOnlyList<JsonlMemberContract> members, out JsonlNameMatching names, out bool declineUnknown)
    {
        names = JsonlNameMatching.Declared;
        declineUnknown = false;
        if (!IsPlainObject()
            || typeInfo.OnDeserializing is not null
            || typeInfo.OnDeserialized is not null
            || typeInfo.PreferredPropertyObjectCreationHandling is not null
            || typeInfo.Options.PreferredObjectCreationHandling != JsonObjectCreationHandling.Replace)
        {
            return false;
        }
#if NET9_0_OR_GREATER
        if (typeInfo.Options.RespectNullableAnnotations)
            return false;
#endif
#if NET10_0_OR_GREATER
        if (!typeInfo.Options.AllowDuplicateProperties)
            return false;
#endif

        // Names that match only when case is ignored, and names that must be reported, are left to the serializer.
        declineUnknown = typeInfo.Options.PropertyNameCaseInsensitive
            || (typeInfo.UnmappedMemberHandling ?? typeInfo.Options.UnmappedMemberHandling) != JsonUnmappedMemberHandling.Skip;

        var settable = new Dictionary<string, JsonPropertyInfo>(StringComparer.Ordinal);
        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            if (property.Set is null)
                continue;
            if (!IsPlainProperty(property) || property.IsRequired || property.ObjectCreationHandling is not null)
                return false;
            settable.Add(property.Name, property);
        }
        if (settable.Count != members.Count)
            return false;

        if (MatchesAll(members, settable, static member => member.DeclaredName))
            return true;
        names = JsonlNameMatching.CamelCase;
        return MatchesAll(members, settable, static member => member.CamelCaseName);
    }

    /// <summary>
    /// Checks whether generated code can write the type. The members must appear in the order the serializer uses.
    /// </summary>
    public bool AllowsGeneratedWrites(IReadOnlyList<JsonlMemberContract> members, out JsonlNameMatching names)
    {
        names = JsonlNameMatching.Declared;
        JsonSerializerOptions options = typeInfo.Options;
        if (!IsPlainObject()
            || typeInfo.OnSerializing is not null
            || typeInfo.OnSerialized is not null
            || options.DefaultIgnoreCondition != JsonIgnoreCondition.Never
            || options.IgnoreReadOnlyProperties
            || options.IgnoreReadOnlyFields
            || (options.NumberHandling & ~JsonNumberHandling.AllowReadingFromString) != 0)
        {
            return false;
        }
#if NET9_0_OR_GREATER
        if (options.RespectNullableAnnotations)
            return false;
#endif

        int index = 0;
        bool declared = true;
        bool camelCase = true;
        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            if (property.Get is null)
                continue;
            if (index == members.Count || property.ShouldSerialize is not null || property.Order != 0
                || property.PropertyType != members[index].MemberType || !IsPlainProperty(property))
            {
                return false;
            }
            declared &= property.Name == members[index].DeclaredName;
            camelCase &= property.Name == members[index].CamelCaseName;
            index++;
        }
        if (index != members.Count)
            return false;
        if (!declared)
            names = JsonlNameMatching.CamelCase;
        return declared || camelCase;
    }

    private bool MatchesAll(
        IReadOnlyList<JsonlMemberContract> members,
        Dictionary<string, JsonPropertyInfo> properties,
        Func<JsonlMemberContract, string> getName)
    {
        foreach (JsonlMemberContract member in members)
        {
            if (!properties.TryGetValue(getName(member), out JsonPropertyInfo? property) || property.PropertyType != member.MemberType)
                return false;
        }
        return true;
    }

    private bool IsPlainObject()
    {
        JsonSerializerOptions options = typeInfo.Options;
        if (typeInfo.Kind != JsonTypeInfoKind.Object
            || typeInfo.Properties.Count == 0
            || typeInfo.PolymorphismOptions is not null
            || typeInfo.NumberHandling is not null
            || options.ReferenceHandler is not null
            || options.MaxDepth is not (0 or 64)
            || !HasPlainResolver(options)
            || IgnoresNullValues(options))
        {
            return false;
        }

        foreach (JsonConverter converter in options.Converters)
        {
            // HeroParser adds this one itself. No generated fast path covers BigInteger members.
            if (converter is not BigIntegerJsonConverter)
                return false;
        }

        // A caller can edit the metadata of a type info it created, but not of the one the options hand out.
        return options.TryGetTypeInfo(typeInfo.Type, out JsonTypeInfo? official) && ReferenceEquals(official, typeInfo);
    }

    // Obsolete, but it still works, and DefaultIgnoreCondition does not show it.
#pragma warning disable SYSLIB0020
    private static bool IgnoresNullValues(JsonSerializerOptions options) => options.IgnoreNullValues;
#pragma warning restore SYSLIB0020

    private static bool HasPlainResolver(JsonSerializerOptions options) => options.TypeInfoResolver switch
    {
        JsonSerializerContext => true,
        DefaultJsonTypeInfoResolver resolver => resolver.GetType() == typeof(DefaultJsonTypeInfoResolver) && resolver.Modifiers.Count == 0,
        _ => false
    };

    private bool IsPlainProperty(JsonPropertyInfo property)
        => property.CustomConverter is null
            && property.NumberHandling is null
            && !property.IsExtensionData
            && (!(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType).IsEnum || IsNumericEnum(property.PropertyType));

    /// <summary>Whether the serializer writes the enum as a number. A context can choose text without a visible converter.</summary>
    private bool IsNumericEnum(Type propertyType)
    {
        Type enumType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        Array values = Enum.GetValuesAsUnderlyingType(enumType);
        if (values.Length == 0 || !typeInfo.Options.TryGetTypeInfo(enumType, out JsonTypeInfo? enumTypeInfo))
            return false;
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(Enum.ToObject(enumType, values.GetValue(0)!), enumTypeInfo);
        return utf8[0] != (byte)'"';
    }
}
