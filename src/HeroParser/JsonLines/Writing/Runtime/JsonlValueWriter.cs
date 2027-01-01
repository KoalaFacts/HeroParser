using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Writing.Binders;

namespace HeroParser.JsonLines.Writing.Runtime;

/// <summary>
/// Writes values of one type for records without generated code, with the same bytes as <see cref="JsonSerializer"/>.
/// </summary>
internal abstract class JsonlValueWriter<TValue>
{
    /// <summary>Writes a value, or declines so that the serializer writes the whole record.</summary>
    public abstract bool TryWrite(TValue value, ref JsonlLineWriter writer);

    /// <summary>Gets the method for compiled code to call. A static one needs no writer.</summary>
    public virtual MethodInfo Method => typeof(JsonlValueWriter<TValue>).GetMethod(nameof(TryWrite))!;

    /// <summary>Whether a value is null or the default of its type.</summary>
    internal static bool IsDefault(TValue value) => EqualityComparer<TValue>.Default.Equals(default, value);
}

/// <summary>Writes any type with the serializer itself.</summary>
internal sealed class JsonlSerializedValueWriter<TValue>(JsonTypeInfo<TValue> typeInfo) : JsonlValueWriter<TValue>
{
    // A converter from elsewhere may write something else for null, or something that is not one value.
    private readonly bool isBuiltIn = JsonlSerializerContract.HasBuiltInConverter(typeInfo);

    /// <inheritdoc/>
    public override bool TryWrite(TValue value, ref JsonlLineWriter writer)
    {
        if (value is null && isBuiltIn)
        {
            writer.WriteNull();
            return true;
        }
        return writer.TryWriteSerialized(value, typeInfo, mustCheck: !isBuiltIn);
    }
}

/// <summary>Writes a nullable value type.</summary>
internal sealed class JsonlNullableWriter<TValue>(JsonlValueWriter<TValue> inner) : JsonlValueWriter<TValue?>
    where TValue : struct
{
    /// <inheritdoc/>
    public override bool TryWrite(TValue? value, ref JsonlLineWriter writer)
    {
        if (value is { } present)
            return inner.TryWrite(present, ref writer);
        writer.WriteNull();
        return true;
    }
}

/// <summary>Writes arrays.</summary>
internal sealed class JsonlArrayWriter<TElement>(JsonlValueWriter<TElement> elementWriter) : JsonlValueWriter<TElement[]?>
{
    /// <inheritdoc/>
    public override bool TryWrite(TElement[]? value, ref JsonlLineWriter writer)
        => new JsonlElementsWriter<TElement>(elementWriter).TryWrite(value is null, value, ref writer);
}

/// <summary>Writes lists, also for the interfaces that <see cref="List{T}"/> and arrays implement.</summary>
internal sealed class JsonlListWriter<TList, TElement>(JsonlValueWriter<TElement> elementWriter, JsonlSerializedValueWriter<TList> fallback)
    : JsonlValueWriter<TList>
    where TList : class?
{
    /// <inheritdoc/>
    public override bool TryWrite(TList value, ref JsonlLineWriter writer)
    {
        var elements = new JsonlElementsWriter<TElement>(elementWriter);
        return value switch
        {
            null => elements.TryWrite(isNull: true, default, ref writer),
            // A derived list can have an enumerator of its own.
            List<TElement> list when list.GetType() == typeof(List<TElement>) => elements.TryWrite(isNull: false, CollectionsMarshal.AsSpan(list), ref writer),
            TElement[] array when array.GetType() == typeof(TElement[]) => elements.TryWrite(isNull: false, array, ref writer),
            _ => fallback.TryWrite(value, ref writer)
        };
    }
}

/// <summary>Writes dictionaries with text keys.</summary>
internal sealed class JsonlDictionaryWriter<TElement>(JsonlValueWriter<TElement> elementWriter) : JsonlValueWriter<Dictionary<string, TElement>?>
{
    /// <inheritdoc/>
    public override bool TryWrite(Dictionary<string, TElement>? value, ref JsonlLineWriter writer)
    {
        if (value is null)
        {
            writer.WriteNull();
            return true;
        }

        if (!writer.TryEnterContainer())
            return false;
        writer.WriteToken("{"u8);
        bool isFirst = true;
        foreach ((string key, TElement element) in value)
        {
            if (!isFirst)
                writer.WriteToken(","u8);
            isFirst = false;
            writer.WriteString(key);
            writer.WriteToken(":"u8);
            if (!elementWriter.TryWrite(element, ref writer))
                return false;
        }
        writer.WriteToken("}"u8);
        writer.LeaveContainer();
        return true;
    }
}

/// <summary>Writes enums that are stored as text. Values without a plain name go to the serializer.</summary>
internal sealed class JsonlEnumTextWriter<TEnum>(JsonlEnumNames<TEnum> names, JsonlSerializedValueWriter<TEnum> fallback) : JsonlValueWriter<TEnum>
    where TEnum : struct, Enum
{
    /// <inheritdoc/>
    public override bool TryWrite(TEnum value, ref JsonlLineWriter writer)
    {
        if (!names.TryGetToken(value, out byte[]? token))
            return fallback.TryWrite(value, ref writer);
        writer.WriteToken(token);
        return true;
    }
}

/// <summary>Writes the elements of an array or list.</summary>
internal readonly struct JsonlElementsWriter<TElement>(JsonlValueWriter<TElement> elementWriter)
{
    /// <summary>Writes the elements, or <c>null</c>.</summary>
    public bool TryWrite(bool isNull, ReadOnlySpan<TElement> elements, ref JsonlLineWriter writer)
    {
        if (isNull)
        {
            writer.WriteNull();
            return true;
        }

        if (!writer.TryEnterContainer())
            return false;
        writer.WriteToken("["u8);
        for (int i = 0; i < elements.Length; i++)
        {
            if (i > 0)
                writer.WriteToken(","u8);
            if (!elementWriter.TryWrite(elements[i], ref writer))
                return false;
        }
        writer.WriteToken("]"u8);
        writer.LeaveContainer();
        return true;
    }
}
