using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace HeroParser.JsonLines.Writing.Runtime;

/// <summary>
/// Builds writers for record types without generated code from the serializer's own contract. Types it does not know,
/// and types with a custom converter, are written by the serializer.
/// </summary>
[RequiresDynamicCode("Creates generic types for the members of the record at run time.")]
internal sealed class JsonlWriterFactory(JsonSerializerOptions options)
{
    private readonly HashSet<Type> unfinished = [];

    /// <summary>Creates a writer for a record type, or returns null when only the serializer can write it.</summary>
    public JsonlObjectWriter<TRecord>? TryCreateObjectWriter<TRecord>(JsonTypeInfo<TRecord> typeInfo)
    {
        if (!new JsonlSerializerContract(typeInfo).AllowsWrites() || !unfinished.Add(typeof(TRecord)))
            return null;

        var members = new List<JsonlWriteMember>();
        // OrderBy keeps the order of members with the same number, as the serializer does.
        foreach (JsonPropertyInfo property in typeInfo.Properties.OrderBy(static property => property.Order))
        {
            if (property.Get is null)
                continue;
            if (!JsonlSerializerContract.IsPlainProperty(property)
                || new JsonlGenericCall(this, typeof(JsonlWriterFactory)).Invoke(nameof(TryCreateMember), [property.PropertyType], property)
                    is not JsonlWriteMember member)
            {
                return null;
            }
            members.Add(member);
        }
        if (!JsonlSerializerContract.IsWorthCompiling(members.Count, members.Count(static member => member.IsSerialized)))
            return null;
        unfinished.Remove(typeof(TRecord));
        return new(new JsonlObjectWriterCompiler<TRecord>(members).Compile());
    }

    private JsonlWriteMember? TryCreateMember<TValue>(JsonPropertyInfo property)
    {
        if (property.AttributeProvider is not MemberInfo member
            || member is not (FieldInfo or PropertyInfo { GetMethod: not null })
            || !TryGetOmission(property, member, out bool omitsDefault))
        {
            return null;
        }
        // Null is the only default a nullable type can have, so both conditions mean the same for it.
        MethodInfo? isDefault = omitsDefault
            ? typeof(JsonlValueWriter<TValue>).GetMethod(nameof(JsonlValueWriter<>.IsDefault), BindingFlags.Static | BindingFlags.NonPublic)
            : null;
        JsonlValueWriter<TValue> writer = CreateValueWriter<TValue>();
        byte[] name = JsonEncodedText.Encode(property.Name, options.Encoder).EncodedUtf8Bytes.ToArray();
        return new(member, typeof(TValue), name, writer, writer.Method, isDefault, writer is JsonlSerializedValueWriter<TValue>);
    }

    private bool TryGetOmission(JsonPropertyInfo property, MemberInfo member, out bool omitsDefault)
    {
        // The serializer does not look at the attributes of an overridden property.
        JsonIgnoreCondition? own = member.GetCustomAttribute<JsonIgnoreAttribute>(inherit: false)?.Condition;
        JsonIgnoreCondition condition = own ?? options.DefaultIgnoreCondition;
        omitsDefault = condition == JsonIgnoreCondition.WhenWritingDefault
            || (condition == JsonIgnoreCondition.WhenWritingNull && !IsNonNullable(property.PropertyType));
        // The serializer implements the attribute with ShouldSerialize, so without the attribute it comes from elsewhere.
        return condition is JsonIgnoreCondition.Never or JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault
            && (own is not null || property.ShouldSerialize is null);
    }

    private static bool IsNonNullable(Type type) => type.IsValueType && Nullable.GetUnderlyingType(type) is null;

    private JsonlValueWriter<TValue> CreateValueWriter<TValue>()
    {
        var typeInfo = (JsonTypeInfo<TValue>)options.GetTypeInfo(typeof(TValue));
        // What the serializer writes for such a value can depend on the members before it, so it has to write them all.
        if (JsonlSerializerContract.IsPolymorphic(typeInfo))
            throw new NotSupportedException("Records with polymorphic members are written by the serializer.");
        return TryCreateBuiltInWriter(typeInfo) ?? new JsonlSerializedValueWriter<TValue>(typeInfo);
    }

    private JsonlValueWriter<TValue>? TryCreateBuiltInWriter<TValue>(JsonTypeInfo<TValue> typeInfo)
    {
        if (!JsonlSerializerContract.HasBuiltInConverter(typeInfo))
            return null;
        if (typeof(TValue) == typeof(string))
            return (JsonlValueWriter<TValue>)(object)new JsonlStringWriter();
        if (typeInfo.Kind == JsonTypeInfoKind.Object)
            return TryCreateObjectWriter(typeInfo);

        var call = new JsonlGenericCall(this, typeof(JsonlWriterFactory));
        object? writer = null;
        if (Nullable.GetUnderlyingType(typeof(TValue)) is { } inner)
            writer = call.Invoke(nameof(CreateNullableWriter), [inner]);
        else if (typeof(TValue).IsValueType)
            writer = call.Invoke(nameof(TryCreateScalarWriter), [typeof(TValue)], typeInfo);
        else if (typeof(TValue).IsSZArray && typeof(TValue) != typeof(byte[]))
            writer = call.Invoke(nameof(CreateArrayWriter), [typeof(TValue).GetElementType()!]);
        else if (JsonlSerializerContract.IsListOrInterface(typeof(TValue)))
            writer = call.Invoke(nameof(CreateListWriter), [typeof(TValue), typeof(TValue).GetGenericArguments()[0]], typeInfo);
        else if (JsonlSerializerContract.IsTextDictionary(typeof(TValue), options) && options.DictionaryKeyPolicy is null)
            writer = call.Invoke(nameof(CreateDictionaryWriter), [typeof(TValue).GetGenericArguments()[1]]);
        return (JsonlValueWriter<TValue>?)writer;
    }

    private JsonlValueWriter<TValue>? TryCreateScalarWriter<TValue>(JsonTypeInfo<TValue> typeInfo)
        where TValue : struct
    {
        if (typeof(TValue).IsEnum && !new JsonlSerializerContract(typeInfo).IsNumericEnum(typeof(TValue)))
            return (JsonlValueWriter<TValue>?)new JsonlGenericCall(this, typeof(JsonlWriterFactory)).Invoke(nameof(CreateEnumTextWriter), [typeof(TValue)], typeInfo);
        return JsonlScalarWriter<TValue>.IsSupported ? new JsonlScalarWriter<TValue>() : null;
    }

    private JsonlEnumTextWriter<TEnum> CreateEnumTextWriter<TEnum>(JsonTypeInfo<TEnum> typeInfo)
        where TEnum : struct, Enum
        => new(new JsonlEnumNames<TEnum>(typeInfo), new JsonlSerializedValueWriter<TEnum>(typeInfo));

    private JsonlValueWriter<TValue?> CreateNullableWriter<TValue>()
        where TValue : struct
    {
        JsonlValueWriter<TValue> inner = CreateValueWriter<TValue>();
        return inner is JsonlScalarWriter<TValue> ? new JsonlNullableScalarWriter<TValue>() : new JsonlNullableWriter<TValue>(inner);
    }

    private JsonlArrayWriter<TElement> CreateArrayWriter<TElement>() => new(CreateValueWriter<TElement>());

    private JsonlListWriter<TList, TElement> CreateListWriter<TList, TElement>(JsonTypeInfo<TList> typeInfo)
        where TList : class
        => new(CreateValueWriter<TElement>(), new JsonlSerializedValueWriter<TList>(typeInfo));

    private JsonlDictionaryWriter<TElement> CreateDictionaryWriter<TElement>() => new(CreateValueWriter<TElement>());
}
