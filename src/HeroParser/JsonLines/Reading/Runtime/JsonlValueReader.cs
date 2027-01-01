using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines.Reading.Runtime;

/// <summary>
/// Reads values of one type for records without generated code, with the same results as <see cref="JsonSerializer"/>.
/// </summary>
internal abstract class JsonlValueReader<TValue>
{
    /// <summary>Reads the next value, or declines so that the serializer reads the whole line.</summary>
    public abstract bool TryRead(ref JsonlLineCursor cursor, out TValue? value);

    /// <summary>Gets the method for compiled code to call. A static one needs no reader.</summary>
    public virtual MethodInfo Method => typeof(JsonlValueReader<TValue>).GetMethod(nameof(TryRead))!;
}

/// <summary>Reads any type with the serializer itself.</summary>
internal sealed class JsonlSerializedValueReader<TValue>(JsonTypeInfo<TValue> typeInfo) : JsonlValueReader<TValue>
{
    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TValue? value)
    {
        value = default;
        if (!cursor.TryCreateReader(out Utf8JsonReader reader))
            return false;
        value = JsonSerializer.Deserialize(ref reader, typeInfo);
        cursor.Advance(in reader);
        return true;
    }
}

/// <summary>Reads a nullable value type.</summary>
internal sealed class JsonlNullableReader<TValue>(JsonlValueReader<TValue> inner) : JsonlValueReader<TValue?>
    where TValue : struct
{
    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TValue? value)
    {
        value = null;
        if (cursor.TryReadNull())
            return true;
        if (!inner.TryRead(ref cursor, out TValue result))
            return false;
        value = result;
        return true;
    }
}

/// <summary>Reads arrays.</summary>
internal sealed class JsonlArrayReader<TElement>(JsonlValueReader<TElement> elementReader) : JsonlValueReader<TElement[]>
{
    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TElement[]? value)
    {
        value = null;
        if (cursor.TryReadNull())
            return true;
        if (!cursor.TryEnterContainer() || !cursor.TryReadElement(out bool hasElement))
            return false;
        if (!hasElement)
        {
            cursor.LeaveContainer();
            value = [];
            return true;
        }

        var elements = new PooledElements<TElement>();
        try
        {
            do
            {
                if (!elementReader.TryRead(ref cursor, out TElement? element))
                    return false;
                elements.Add(element!);
                if (!cursor.TryReadElement(out hasElement))
                    return false;
            }
            while (hasElement);
            value = elements.ToArray();
        }
        finally
        {
            elements.Return();
        }
        cursor.LeaveContainer();
        return true;
    }
}

/// <summary>Reads lists, also for the interfaces that <see cref="List{T}"/> implements.</summary>
internal sealed class JsonlListReader<TList, TElement>(JsonlValueReader<TElement> elementReader) : JsonlValueReader<TList>
    where TList : class
{
    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TList? value)
    {
        value = null;
        if (cursor.TryReadNull())
            return true;
        if (!cursor.TryEnterContainer() || !cursor.TryReadElement(out bool hasElement))
            return false;

        var elements = new List<TElement>();
        while (hasElement)
        {
            if (!elementReader.TryRead(ref cursor, out TElement? element))
                return false;
            elements.Add(element!);
            if (!cursor.TryReadElement(out hasElement))
                return false;
        }
        cursor.LeaveContainer();
        value = (TList)(object)elements;
        return true;
    }
}

/// <summary>Reads dictionaries with text keys.</summary>
internal sealed class JsonlDictionaryReader<TElement>(JsonlValueReader<TElement> elementReader) : JsonlValueReader<Dictionary<string, TElement>>
{
    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out Dictionary<string, TElement>? value)
    {
        value = null;
        if (cursor.TryReadNull())
            return true;
        if (!cursor.TryEnterContainer())
            return false;

        var elements = new Dictionary<string, TElement>();
        while (cursor.TryReadKey(out string? key))
        {
            if (!elementReader.TryRead(ref cursor, out TElement? element))
                return false;
            elements[key] = element!;
        }
        if (!cursor.IsObjectEnd)
            return false;
        cursor.LeaveContainer();
        value = elements;
        return true;
    }
}

/// <summary>Reads enums that are stored as text. Anything but a plain name goes to the serializer.</summary>
internal sealed class JsonlEnumTextReader<TEnum>(JsonlEnumNames<TEnum> names, JsonlSerializedValueReader<TEnum> fallback) : JsonlValueReader<TEnum>
    where TEnum : struct, Enum
{
    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TEnum value)
    {
        JsonlLineCursor start = cursor;
        if (cursor.TryReadPlainText(out ReadOnlySpan<byte> name) && names.TryGetValue(name, out value))
            return true;
        cursor = start;
        return fallback.TryRead(ref cursor, out value);
    }
}
