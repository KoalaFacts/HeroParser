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
        if (!AllowsReads(out declineUnknown) || !HasNoConverters())
            return false;

        var settable = new Dictionary<string, JsonPropertyInfo>(StringComparer.Ordinal);
        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            // The serializer can fill a collection that has no setter.
            if (property.ObjectCreationHandling is not null)
                return false;
            if (property.Set is null)
                continue;
            if (!IsPlainProperty(property) || property.IsRequired || !HasPlainEnum(property))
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
    /// Checks everything about reading that does not depend on single properties.
    /// </summary>
    /// <param name="declineUnknown">Whether a line with a name that matches no property needs the serializer.</param>
    public bool AllowsReads(out bool declineUnknown)
    {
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
        return true;
    }

    /// <summary>
    /// Checks whether generated code can write the type. The members must appear in the order the serializer uses.
    /// </summary>
    public bool AllowsGeneratedWrites(IReadOnlyList<JsonlMemberContract> members, out JsonlNameMatching names)
    {
        names = JsonlNameMatching.Declared;
        if (!AllowsWrites() || !HasNoConverters() || typeInfo.Options.DefaultIgnoreCondition != JsonIgnoreCondition.Never)
            return false;

        int index = 0;
        bool declared = true;
        bool camelCase = true;
        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            if (property.Get is null)
                continue;
            if (index == members.Count || property.ShouldSerialize is not null || property.Order != 0
                || property.PropertyType != members[index].MemberType || !IsPlainProperty(property) || !HasPlainEnum(property))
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

    /// <summary>
    /// Checks everything about writing that does not depend on single properties or <see cref="JsonSerializerOptions.DefaultIgnoreCondition"/>.
    /// </summary>
    public bool AllowsWrites()
    {
        JsonSerializerOptions options = typeInfo.Options;
        if (!IsPlainObject()
            || typeInfo.OnSerializing is not null
            || typeInfo.OnSerialized is not null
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
        return true;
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

        // A caller can edit the metadata of a type info it created, but not of the one the options hand out.
        return options.TryGetTypeInfo(typeInfo.Type, out JsonTypeInfo? official) && ReferenceEquals(official, typeInfo);
    }

    private bool HasNoConverters()
    {
        foreach (JsonConverter converter in typeInfo.Options.Converters)
        {
            // HeroParser adds this one itself. No generated fast path covers BigInteger members.
            if (converter is not BigIntegerJsonConverter)
                return false;
        }
        return true;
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

    /// <summary>Whether the property itself changes nothing about how its value is read and written.</summary>
    public static bool IsPlainProperty(JsonPropertyInfo property)
        => property.CustomConverter is null && property.NumberHandling is null && !property.IsExtensionData;

    /// <summary>Whether the serializer handles the type itself, without a converter from elsewhere or number settings.</summary>
    public static bool HasBuiltInConverter(JsonTypeInfo typeInfo)
        => typeInfo.Converter.GetType().Assembly == typeof(JsonSerializer).Assembly && typeInfo.NumberHandling is null;

    /// <summary>Whether <see cref="List{T}"/> can stand for a collection type, so that the serializer creates one for it.</summary>
    public static bool IsListOrInterface(Type type)
    {
        if (!type.IsGenericType)
            return false;
        Type definition = type.GetGenericTypeDefinition();
        return definition == typeof(List<>)
            || definition == typeof(IList<>) || definition == typeof(ICollection<>) || definition == typeof(IEnumerable<>)
            || definition == typeof(IReadOnlyList<>) || definition == typeof(IReadOnlyCollection<>);
    }

    /// <summary>Whether a type is a <see cref="Dictionary{TKey, TValue}"/> with text keys that no converter changes.</summary>
    public static bool IsTextDictionary(Type type, JsonSerializerOptions options)
        => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) && type.GetGenericArguments()[0] == typeof(string)
            && HasBuiltInConverter(options.GetTypeInfo(typeof(string)));

    /// <summary>Whether the serializer chooses the contract of a value by the type of the value itself.</summary>
    public static bool IsPolymorphic(JsonTypeInfo typeInfo) => typeInfo.Type == typeof(object) || typeInfo.PolymorphismOptions is not null;

    /// <summary>
    /// Whether compiled code is worth it. A value that goes to the serializer alone costs more than it does as part of
    /// a whole line, which the other members have to make up for.
    /// </summary>
    public static bool IsWorthCompiling(int memberCount, int serializedCount) => serializedCount * 3 <= memberCount;

    private bool HasPlainEnum(JsonPropertyInfo property)
        => !(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType).IsEnum || IsNumericEnum(property.PropertyType);

    /// <summary>Whether the serializer writes the enum as a number. A context can choose text without a visible converter.</summary>
    public bool IsNumericEnum(Type propertyType)
    {
        Type enumType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        Array values = Enum.GetValuesAsUnderlyingType(enumType);
        if (values.Length == 0 || !typeInfo.Options.TryGetTypeInfo(enumType, out JsonTypeInfo? enumTypeInfo))
            return false;
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(Enum.ToObject(enumType, values.GetValue(0)!), enumTypeInfo);
        return utf8[0] != (byte)'"';
    }
}
