using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines.Reading.Runtime;

/// <summary>The compiled method that reads the members of a record. It ends after the closing brace.</summary>
internal delegate bool JsonlReadObject<TRecord>(ref JsonlLineCursor cursor, out TRecord? value);

/// <summary>What a compiled read method needs besides its code.</summary>
/// <param name="names">The JSON names of the members.</param>
/// <param name="readers">The reader for each member, where the code does not read the value itself.</param>
/// <param name="create">Creates an empty record, for types with a parameterless constructor.</param>
internal sealed class JsonlObjectReaderState<TRecord>(byte[][] names, object[] readers, Func<TRecord>? create)
{
    // Fields, because the compiled method loads them.
    internal readonly object[] Readers = readers;
    internal readonly Func<TRecord>? Create = create;

    /// <summary>Finds a member by name, starting where the next one is expected. Serializers usually keep the order.</summary>
    internal int FindMember(ref JsonlLineCursor cursor, int start)
    {
        if (!cursor.TryReadName(out ReadOnlySpan<byte> name))
            return JsonlObjectReader<TRecord>.NO_NAME;
        for (int i = start; i < names.Length; i++)
        {
            if (name.SequenceEqual(names[i]))
                return i;
        }
        for (int i = 0; i < start; i++)
        {
            if (name.SequenceEqual(names[i]))
                return i;
        }
        return JsonlObjectReader<TRecord>.UNKNOWN_NAME;
    }
}

/// <summary>
/// Reads JSON objects into records without generated code, with a method compiled at run time from the property list
/// that the serializer uses.
/// </summary>
internal sealed class JsonlObjectReader<TRecord>(JsonlReadObject<TRecord> readObject) : JsonlValueReader<TRecord>
{
    /// <summary>The member index for a name that matches no member.</summary>
    public const int UNKNOWN_NAME = -1;

    /// <summary>The member index when no name follows, at the end of the object or on unusual input.</summary>
    public const int NO_NAME = -2;

    /// <summary>Reads a whole line, or declines so that the serializer reads it.</summary>
    public bool TryReadLine(ReadOnlySpan<byte> line, out TRecord? value)
    {
        var cursor = new JsonlLineCursor(line);
        try
        {
            return readObject(ref cursor, out value) && cursor.IsComplete;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The serializer reads the line again and reports the error with its own message.
            value = default;
            return false;
        }
    }

    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TRecord? value)
    {
        value = default;
        if (cursor.TryReadNull())
            return default(TRecord) is null;
        if (!cursor.TryEnterContainer() || !readObject(ref cursor, out value))
            return false;
        cursor.LeaveContainer();
        return true;
    }
}

/// <summary>A member that a compiled method reads.</summary>
/// <param name="Property">The serializer's description of the member.</param>
/// <param name="Reader">The <see cref="JsonlValueReader{TValue}"/> for its type.</param>
/// <param name="ReadMethod">The method to call: a static one, or an instance method of <paramref name="Reader"/>.</param>
/// <param name="ParameterIndex">The constructor parameter that takes the value, or -1.</param>
/// <param name="MustAppear">Whether the serializer must read lines without this member.</param>
/// <param name="IsSerialized">Whether the serializer reads the value.</param>
internal sealed record JsonlReadMember(
    JsonPropertyInfo Property, object Reader, System.Reflection.MethodInfo ReadMethod, int ParameterIndex, bool MustAppear, bool IsSerialized);
