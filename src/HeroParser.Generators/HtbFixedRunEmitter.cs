using System.Collections.Generic;

namespace HeroParser.Generators;

/// <summary>
/// Emits one buffer access for neighboring columns whose values always take the same number of bytes, instead of one
/// for each column.
/// </summary>
internal readonly struct HtbFixedRunEmitter
{
    /// <summary>Gets the index after the last column of the run that starts at <paramref name="start"/>, or <paramref name="start"/>.</summary>
    /// <remarks>A run stays within one byte of the null mask, which also keeps it far smaller than any buffer.</remarks>
    internal int FindEnd(IReadOnlyList<HtbMemberDescriptor> members, int start)
    {
        int end = start;
        while (end < members.Count && end / 8 == start / 8 && !members[end].IsNullable && !members[end].IsReferenceType
            && GetSize(members[end]) > 0)
        {
            end++;
        }

        return end - start >= 2 ? end : start;
    }

    internal void EmitWrite(SourceBuilder builder, IReadOnlyList<HtbMemberDescriptor> members, int start, int end)
    {
        // A property can throw, and so does a null record. Read every value before taking the bytes, or the unset ones,
        // which hold old data from the shared pool, would still reach the output.
        for (int i = start; i < end; i++)
            builder.AppendLine($"var value{i} = record.{members[i].MemberName};");

        builder.AppendLine($"var run{start} = writer.GetFixedBytes({GetTotalSize(members, start, end)});");
        int position = 0;
        for (int i = start; i < end; i++)
        {
            string value = $"value{i}";
            builder.AppendLine(HtbSerializationEmitter.ResolveDataType(members[i].BaseTypeName) switch
            {
                HtbGeneratorDataType.Boolean => $"run{start}[{position}] = {value} ? (byte)1 : (byte)0;",
                HtbGeneratorDataType.Byte => $"run{start}[{position}] = {value};",
                HtbGeneratorDataType.DateTime or HtbGeneratorDataType.TimeSpan
                    => $"BinaryPrimitives.WriteInt64LittleEndian(run{start}.Slice({position}, 8), {value}.Ticks);",
                _ => $"BinaryPrimitives.Write{GetPrimitiveName(members[i])}LittleEndian(run{start}.Slice({position}, {GetSize(members[i])}), {value});"
            });
            position += GetSize(members[i]);
        }
    }

    /// <summary>Emits the condition and body for a run without nulls that is in the buffer. The caller emits the else branch.</summary>
    internal void EmitRead(SourceBuilder builder, IReadOnlyList<HtbMemberDescriptor> members, int start, int end)
    {
        int bits = 0;
        for (int i = start; i < end; i++)
            bits |= 1 << (i % 8);

        builder.AppendLine($"if ((nullMask[{start / 8}] & {bits}) == 0 && reader.TryReadFixedBytes({GetTotalSize(members, start, end)}, out var run{start}))");
        builder.AppendLine("{");
        builder.Indent();
        int position = 0;
        for (int i = start; i < end; i++)
        {
            string value = HtbSerializationEmitter.ResolveDataType(members[i].BaseTypeName) switch
            {
                HtbGeneratorDataType.Boolean => $"run{start}[{position}] != 0",
                HtbGeneratorDataType.Byte => $"run{start}[{position}]",
                HtbGeneratorDataType.DateTime => $"new global::System.DateTime(BinaryPrimitives.ReadInt64LittleEndian(run{start}.Slice({position}, 8)))",
                HtbGeneratorDataType.TimeSpan => $"new global::System.TimeSpan(BinaryPrimitives.ReadInt64LittleEndian(run{start}.Slice({position}, 8)))",
                _ => $"BinaryPrimitives.Read{GetPrimitiveName(members[i])}LittleEndian(run{start}.Slice({position}, {GetSize(members[i])}))"
            };
            builder.AppendLine($"instance.{members[i].MemberName} = {value};");
            position += GetSize(members[i]);
        }
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static int GetTotalSize(IReadOnlyList<HtbMemberDescriptor> members, int start, int end)
    {
        int size = 0;
        for (int i = start; i < end; i++)
            size += GetSize(members[i]);
        return size;
    }

    private static string GetPrimitiveName(HtbMemberDescriptor member)
        => HtbSerializationEmitter.ResolveDataType(member.BaseTypeName) is HtbGeneratorDataType.Float
            ? "Single"
            : HtbSerializationEmitter.GetHtbDataTypeName(member.BaseTypeName);

    /// <summary>Gets the encoded size, or 0 for a type that isn't read or written as part of a run.</summary>
    private static int GetSize(HtbMemberDescriptor member)
        => HtbSerializationEmitter.ResolveDataType(member.BaseTypeName) switch
        {
            HtbGeneratorDataType.Boolean or HtbGeneratorDataType.Byte => 1,
            HtbGeneratorDataType.Int16 or HtbGeneratorDataType.UInt16 => 2,
            HtbGeneratorDataType.Int32 or HtbGeneratorDataType.UInt32 or HtbGeneratorDataType.Float => 4,
            HtbGeneratorDataType.Int64 or HtbGeneratorDataType.UInt64 or HtbGeneratorDataType.Double
                or HtbGeneratorDataType.DateTime or HtbGeneratorDataType.TimeSpan => 8,
            _ => 0
        };
}
