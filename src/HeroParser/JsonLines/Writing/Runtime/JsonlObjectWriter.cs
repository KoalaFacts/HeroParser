using System.Reflection;
using HeroParser.JsonLines.Writing.Binders;

namespace HeroParser.JsonLines.Writing.Runtime;

/// <summary>The compiled method that writes a record as a JSON object.</summary>
internal delegate bool JsonlWriteObject<in TRecord>(TRecord value, ref JsonlLineWriter writer);

/// <summary>
/// Writes records without generated code as JSON objects, with a method compiled at run time from the property list
/// that the serializer uses.
/// </summary>
internal sealed class JsonlObjectWriter<TRecord>(JsonlWriteObject<TRecord> writeObject) : JsonlValueWriter<TRecord>
{
    /// <summary>Writes a record of a line, or declines and leaves partial output that the caller must drop.</summary>
    public bool TryWriteLine(TRecord value, ref JsonlLineWriter writer)
    {
        try
        {
            return value is not null && TryWrite(value, ref writer);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The serializer writes the record again and reports the error with its own message.
            return false;
        }
    }

    /// <inheritdoc/>
    public override bool TryWrite(TRecord value, ref JsonlLineWriter writer)
    {
        if (value is null)
        {
            writer.WriteNull();
            return true;
        }
        if (!writer.TryEnterContainer() || !writeObject(value, ref writer))
            return false;
        writer.LeaveContainer();
        return true;
    }
}

/// <summary>A member that a compiled method writes.</summary>
/// <param name="Member">The field or property.</param>
/// <param name="MemberType">Its type.</param>
/// <param name="EncodedName">Its JSON name, already escaped.</param>
/// <param name="Writer">The <see cref="JsonlValueWriter{TValue}"/> for its type.</param>
/// <param name="WriteMethod">The method to call: a static one, or an instance method of <paramref name="Writer"/>.</param>
/// <param name="IsDefaultMethod">Tells whether to leave a value out, or null when the member is always written.</param>
/// <param name="IsSerialized">Whether the serializer writes the value.</param>
internal sealed record JsonlWriteMember(
    MemberInfo Member, Type MemberType, byte[] EncodedName, object Writer, MethodInfo WriteMethod, MethodInfo? IsDefaultMethod, bool IsSerialized);
