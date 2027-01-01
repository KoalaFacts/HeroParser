using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HeroParser.JsonLines.Reading.Runtime;

/// <summary>
/// Builds readers for record types without generated code from the serializer's own contract. Types it does not know,
/// and types with a custom converter, are read by the serializer.
/// </summary>
[RequiresDynamicCode("Creates generic types for the members of the record at run time.")]
internal sealed class JsonlReaderFactory(JsonSerializerOptions options)
{
    private readonly HashSet<Type> unfinished = [];

    /// <summary>Creates a reader for a record type, or returns null when only the serializer can read it.</summary>
    public JsonlObjectReader<TRecord>? TryCreateObjectReader<TRecord>(JsonTypeInfo<TRecord> typeInfo)
    {
        if (!new JsonlSerializerContract(typeInfo).AllowsReads(out bool declineUnknown) || !unfinished.Add(typeof(TRecord)))
            return null;

        var members = new List<JsonlReadMember>();
        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            // The serializer can fill a collection that has no setter.
            if (property.ObjectCreationHandling is not null)
                return null;
            int parameter = GetParameterIndex(property);
            if (property.Set is null && parameter < 0)
                continue;
            if (!JsonlSerializerContract.IsPlainProperty(property)
                || !CanSet(property, parameter)
                || new JsonlGenericCall(this, typeof(JsonlReaderFactory)).Invoke(nameof(CreateMember), [property.PropertyType], property, parameter) is not JsonlReadMember member)
            {
                return null;
            }
            members.Add(member);
        }

        if (!JsonlSerializerContract.IsWorthCompiling(members.Count, members.Count(static member => member.IsSerialized)))
            return null;

        ConstructorInfo? constructor = null;
        if (typeInfo.CreateObject is null
            && (!members.TrueForAll(HasPlainSetter) || !TryGetConstructor(typeInfo, members, out constructor)))
        {
            return null;
        }
        bool mustTrack = constructor is not null || members.Exists(static member => member.MustAppear);
        if (mustTrack && members.Count > JsonlObjectReaderCompiler<TRecord>.MAX_TRACKED_MEMBERS)
            return null;
        unfinished.Remove(typeof(TRecord));
        return new(new JsonlObjectReaderCompiler<TRecord>(members, constructor, declineUnknown).Compile(typeInfo.CreateObject));
    }

    private static bool CanSet(JsonPropertyInfo property, int parameter) => property.AttributeProvider switch
    {
        PropertyInfo member => member.SetMethod is not null || parameter >= 0,
        FieldInfo field => !field.IsInitOnly || parameter >= 0,
        _ => false
    };

    /// <summary>
    /// Whether nobody can notice when and how often the member is set. After a constructor call, the compiled code sets
    /// the members in declared order, and the serializer in the order of the line.
    /// </summary>
    private static bool HasPlainSetter(JsonlReadMember member)
        => member.ParameterIndex >= 0
            || member.Property.AttributeProvider is FieldInfo
            || member.Property.AttributeProvider is PropertyInfo { SetMethod: { } setter } && setter.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    private JsonlReadMember CreateMember<TValue>(JsonPropertyInfo property, int parameter)
    {
        JsonlValueReader<TValue> reader = CreateValueReader<TValue>();
        return new(property, reader, reader.Method, parameter, MustAppear(property), reader is JsonlSerializedValueReader<TValue>);
    }

    private JsonlValueReader<TValue> CreateValueReader<TValue>()
    {
        var typeInfo = (JsonTypeInfo<TValue>)options.GetTypeInfo(typeof(TValue));
        return TryCreateBuiltInReader(typeInfo) ?? new JsonlSerializedValueReader<TValue>(typeInfo);
    }

    private JsonlValueReader<TValue>? TryCreateBuiltInReader<TValue>(JsonTypeInfo<TValue> typeInfo)
    {
        if (!JsonlSerializerContract.HasBuiltInConverter(typeInfo))
            return null;
        if (typeof(TValue) == typeof(string))
            return (JsonlValueReader<TValue>)(object)new JsonlStringReader();
        if (typeInfo.Kind == JsonTypeInfoKind.Object)
            return TryCreateObjectReader(typeInfo);

        var call = new JsonlGenericCall(this, typeof(JsonlReaderFactory));
        object? reader = null;
        if (Nullable.GetUnderlyingType(typeof(TValue)) is { } inner)
            reader = call.Invoke(nameof(CreateNullableReader), [inner]);
        else if (typeof(TValue).IsValueType)
            reader = call.Invoke(nameof(TryCreateScalarReader), [typeof(TValue)], typeInfo);
        else if (typeof(TValue).IsSZArray && typeof(TValue) != typeof(byte[]))
            reader = call.Invoke(nameof(CreateArrayReader), [typeof(TValue).GetElementType()!]);
        else if (JsonlSerializerContract.IsListOrInterface(typeof(TValue)))
            reader = call.Invoke(nameof(CreateListReader), [typeof(TValue), typeof(TValue).GetGenericArguments()[0]]);
        else if (JsonlSerializerContract.IsTextDictionary(typeof(TValue), options))
            reader = call.Invoke(nameof(CreateDictionaryReader), [typeof(TValue).GetGenericArguments()[1]]);
        return (JsonlValueReader<TValue>?)reader;
    }

    private JsonlValueReader<TValue>? TryCreateScalarReader<TValue>(JsonTypeInfo<TValue> typeInfo)
        where TValue : struct
    {
        if (typeof(TValue).IsEnum && !new JsonlSerializerContract(typeInfo).IsNumericEnum(typeof(TValue)))
            return (JsonlValueReader<TValue>?)new JsonlGenericCall(this, typeof(JsonlReaderFactory)).Invoke(nameof(CreateEnumTextReader), [typeof(TValue)], typeInfo);
        return JsonlScalarReader<TValue>.IsSupported ? new JsonlScalarReader<TValue>() : null;
    }

    private JsonlEnumTextReader<TEnum> CreateEnumTextReader<TEnum>(JsonTypeInfo<TEnum> typeInfo)
        where TEnum : struct, Enum
        => new(new JsonlEnumNames<TEnum>(typeInfo), new JsonlSerializedValueReader<TEnum>(typeInfo));

    private JsonlValueReader<TValue?> CreateNullableReader<TValue>()
        where TValue : struct
    {
        JsonlValueReader<TValue> inner = CreateValueReader<TValue>();
        return inner is JsonlScalarReader<TValue> ? new JsonlNullableScalarReader<TValue>() : new JsonlNullableReader<TValue>(inner);
    }

    private JsonlArrayReader<TElement> CreateArrayReader<TElement>() => new(CreateValueReader<TElement>());

    private JsonlListReader<TList, TElement> CreateListReader<TList, TElement>()
        where TList : class
        => new(CreateValueReader<TElement>());

    private JsonlDictionaryReader<TElement> CreateDictionaryReader<TElement>() => new(CreateValueReader<TElement>());

    /// <summary>Gets the position of the constructor parameter that takes the value, or -1.</summary>
    private static int GetParameterIndex(JsonPropertyInfo property)
    {
#if NET9_0_OR_GREATER
        return property.AssociatedParameter is { IsMemberInitializer: false } parameter ? parameter.Position : -1;
#else
        // Before .NET 9 the serializer does not say which property belongs to which parameter. A record that needs
        // its constructor then has no reader.
        _ = property;
        return -1;
#endif
    }

    /// <summary>Whether a missing value means an error, or a default that only the serializer knows.</summary>
    private static bool MustAppear(JsonPropertyInfo property)
    {
#if NET9_0_OR_GREATER
        if (property.AssociatedParameter is { HasDefaultValue: true } or { IsMemberInitializer: true })
            return true;
#endif
        return property.IsRequired;
    }

    private static bool TryGetConstructor(
        JsonTypeInfo typeInfo, List<JsonlReadMember> members, [NotNullWhen(true)] out ConstructorInfo? constructor)
    {
        constructor = null;
#if NET9_0_OR_GREATER
        if (typeInfo.ConstructorAttributeProvider is not ConstructorInfo found || typeInfo.Options.RespectRequiredConstructorParameters)
            return false;

        ParameterInfo[] parameters = found.GetParameters();
        for (int i = 0; i < parameters.Length; i++)
        {
            if (members.Find(member => member.ParameterIndex == i)?.Property.PropertyType != parameters[i].ParameterType)
                return false;
        }
        constructor = found;
        return true;
#else
        _ = typeInfo;
        _ = members;
        return false;
#endif
    }
}
