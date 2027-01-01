using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>
/// Emits <c>ReadFixedSizeRecords</c>, which creates many records in one call, for types whose values all take a fixed
/// number of bytes.
/// </summary>
internal readonly struct HtbRecordBatchEmitter
{
    internal bool Supports(IReadOnlyList<HtbMemberDescriptor> members)
        => members.All(m => !m.IsNullable && !m.IsReferenceType && GetSize(m) > 0 && !HtbValidationEmitter.HasAnyValidation(m));

    internal void Emit(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<HtbMemberDescriptor> members)
    {
        int maskSize = (members.Count + 7) / 8;
        int recordSize = maskSize + members.Sum(GetSize);

        builder.AppendLine($"public int ReadFixedSizeRecords(ReadOnlySpan<byte> source, Span<{fullyQualifiedName}> records)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (!_columnsMatchMembers)");
        builder.AppendLine("    return 0;");
        builder.AppendLine();
        builder.AppendLine($"int count = Math.Min(source.Length / {recordSize}, records.Length);");
        builder.AppendLine("for (int i = 0; i < count; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"var data = source.Slice(i * {recordSize}, {recordSize});");

        // A null or an invalid value ends the batch; the usual path then reports it.
        var rejected = Enumerable.Range(0, maskSize).Select(i => $"data[{i}] != 0").ToList();
        int position = maskSize;
        for (int i = 0; i < members.Count; i++)
        {
            string bytes = $"data.Slice({position}, {GetSize(members[i])})";
            position += GetSize(members[i]);
#pragma warning disable IDE0010
            switch (HtbSerializationEmitter.ResolveDataType(members[i].BaseTypeName))
            {
                case HtbGeneratorDataType.DateTime:
                    builder.AppendLine($"long raw{i} = BinaryPrimitives.ReadInt64LittleEndian({bytes});");
                    rejected.Add($"(ulong)raw{i} > (ulong)global::System.DateTime.MaxValue.Ticks");
                    break;
                case HtbGeneratorDataType.TimeOnly:
                    builder.AppendLine($"long raw{i} = BinaryPrimitives.ReadInt64LittleEndian({bytes});");
                    rejected.Add($"(ulong)raw{i} >= (ulong)global::System.TimeSpan.TicksPerDay");
                    break;
                case HtbGeneratorDataType.DateOnly:
                    builder.AppendLine($"int raw{i} = BinaryPrimitives.ReadInt32LittleEndian({bytes});");
                    rejected.Add($"(uint)raw{i} > (uint)global::System.DateOnly.MaxValue.DayNumber");
                    break;
                case HtbGeneratorDataType.Decimal:
                    builder.AppendLine($"var raw{i} = {bytes};");
                    builder.AppendLine($"int flags{i} = BinaryPrimitives.ReadInt32LittleEndian(raw{i}.Slice(12, 4));");
                    rejected.Add($"(flags{i} & 0x7F00FFFF) != 0");
                    rejected.Add($"(byte)(flags{i} >> 16) > 28");
                    break;
            }
#pragma warning restore IDE0010
        }

        builder.AppendLine($"if ({string.Join(" || ", rejected)})");
        builder.AppendLine("    return i;");
        builder.AppendLine();
        builder.AppendLine($"var instance = new {fullyQualifiedName}();");
        position = maskSize;
        for (int i = 0; i < members.Count; i++)
        {
            builder.AppendLine($"instance.{members[i].MemberName} = {GetValue(members[i], i, position)};");
            position += GetSize(members[i]);
        }

        builder.AppendLine("records[i] = instance;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("return count;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static string GetValue(HtbMemberDescriptor member, int index, int position)
    {
        var type = HtbSerializationEmitter.ResolveDataType(member.BaseTypeName);
        string bytes = $"data.Slice({position}, {GetSize(member)})";
        return type switch
        {
            HtbGeneratorDataType.Boolean => $"data[{position}] != 0",
            HtbGeneratorDataType.Byte => $"data[{position}]",
            HtbGeneratorDataType.SByte => $"(sbyte)data[{position}]",
            HtbGeneratorDataType.Char => $"(char)BinaryPrimitives.ReadUInt16LittleEndian({bytes})",
            HtbGeneratorDataType.Float => $"BinaryPrimitives.ReadSingleLittleEndian({bytes})",
            HtbGeneratorDataType.Guid => $"new global::System.Guid({bytes})",
            HtbGeneratorDataType.TimeSpan => $"new global::System.TimeSpan(BinaryPrimitives.ReadInt64LittleEndian({bytes}))",
            HtbGeneratorDataType.DateTime => $"new global::System.DateTime(raw{index})",
            HtbGeneratorDataType.TimeOnly => $"new global::System.TimeOnly(raw{index})",
            HtbGeneratorDataType.DateOnly => $"global::System.DateOnly.FromDayNumber(raw{index})",
            HtbGeneratorDataType.Decimal => $"new decimal(BinaryPrimitives.ReadInt32LittleEndian(raw{index}), BinaryPrimitives.ReadInt32LittleEndian(raw{index}.Slice(4, 4)), BinaryPrimitives.ReadInt32LittleEndian(raw{index}.Slice(8, 4)), flags{index} < 0, (byte)(flags{index} >> 16))",
            _ => $"BinaryPrimitives.Read{type}LittleEndian({bytes})"
        };
    }

    /// <summary>Gets the encoded size, or 0 for a type that isn't read in batches.</summary>
    private static int GetSize(HtbMemberDescriptor member)
        => HtbSerializationEmitter.ResolveDataType(member.BaseTypeName) switch
        {
            HtbGeneratorDataType.Boolean or HtbGeneratorDataType.Byte or HtbGeneratorDataType.SByte => 1,
            HtbGeneratorDataType.Int16 or HtbGeneratorDataType.UInt16 or HtbGeneratorDataType.Char => 2,
            HtbGeneratorDataType.Int32 or HtbGeneratorDataType.UInt32 or HtbGeneratorDataType.Float
                or HtbGeneratorDataType.DateOnly => 4,
            HtbGeneratorDataType.Int64 or HtbGeneratorDataType.UInt64 or HtbGeneratorDataType.Double
                or HtbGeneratorDataType.DateTime or HtbGeneratorDataType.TimeOnly or HtbGeneratorDataType.TimeSpan => 8,
            HtbGeneratorDataType.Decimal or HtbGeneratorDataType.Guid => 16,
            _ => 0
        };
}
