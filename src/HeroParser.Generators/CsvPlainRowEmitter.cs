using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>Emits the part of a CSV record writer that writes whole rows into the buffer.</summary>
internal readonly struct CsvPlainRowEmitter
{
    /// <summary>Emits <c>WritePlainRecords</c>.</summary>
    internal static void EmitWritePlainRecords(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<CsvMemberDescriptor> members, bool isValueType)
    {
        builder.AppendLine($"public void WritePlainRecords({WRITER_TYPE} writer, global::System.ReadOnlySpan<{fullyQualifiedName}> records)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("foreach (var record in records)");
        builder.AppendLine("{");
        builder.Indent();
        if (!isValueType)
            builder.AppendLine("if (record is null) return;");
        builder.AppendLine($"if (!writer.TryBeginPlainRow({members.Count}, out var row)) return;");
        builder.AppendLine("int position = row.Start;");
        foreach (var member in members)
            EmitField(builder, member);
        builder.AppendLine("writer.EndPlainRow(position);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private const string WRITER_TYPE = "global::HeroParser.SeparatedValues.Writing.CsvStreamWriter";

    /// <summary>Whether no member has a type that only the general way can write.</summary>
    internal static bool CoversRecord(IReadOnlyList<CsvMemberDescriptor> members)
        => members.Count > 0 && members.All(Covers);

    private static bool Covers(CsvMemberDescriptor member)
        => member.BaseTypeName == "string" ||
            (!member.IsReferenceType && !member.IsEnum && (IsInteger(member) || IsFormatted(member) || member.BaseTypeName is "bool" or "System.Boolean"));

    private static bool IsInteger(CsvMemberDescriptor member)
        => member.BaseTypeName is "int" or "System.Int32" or "long" or "System.Int64" or "short" or "System.Int16" or "byte" or "System.Byte"
            or "uint" or "System.UInt32" or "ushort" or "System.UInt16" or "sbyte" or "System.SByte";

    private static bool IsFormatted(CsvMemberDescriptor member)
        => member.IsSpanFormattable || member.BaseTypeName is "double" or "System.Double" or "decimal" or "System.Decimal" or "float" or "System.Single"
            or "ulong" or "System.UInt64" or "System.DateTime" or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly"
            or "System.TimeSpan" or "System.Guid" or "System.Half" or "System.Int128" or "System.UInt128" or "System.Numerics.BigInteger";

    private static void EmitField(SourceBuilder builder, CsvMemberDescriptor member)
    {
        string value = $"record.{member.MemberName}";
        if (!member.IsNullable || member.IsReferenceType)
        {
            EmitValue(builder, member, value);
            return;
        }

        builder.AppendLine($"if ({value} is {{ }} value_{member.MemberName})");
        builder.AppendLine("{");
        builder.Indent();
        EmitValue(builder, member, $"value_{member.MemberName}");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("else");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("position = row.Write(position, (string?)null);");
        builder.AppendLine("if (position < 0) return;");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static void EmitValue(SourceBuilder builder, CsvMemberDescriptor member, string value)
    {
        string? format = member.WriteFormat ?? member.Format;
        bool isText = member.BaseTypeName == "string";
        bool isPlain = format is null && (IsInteger(member) || member.BaseTypeName is "double" or "System.Double" or "decimal" or "System.Decimal");
        if (isText || isPlain || member.BaseTypeName is "bool" or "System.Boolean")
            builder.AppendLine($"position = row.Write(position, {value});");
        else
            builder.AppendLine($"position = row.Write(position, {value}, {(format is null ? "null" : new CSharpStringLiteral(format).Quoted)});");

        if (!(format is null && IsInteger(member)) && member.BaseTypeName is not ("bool" or "System.Boolean"))
            builder.AppendLine("if (position < 0) return;");
    }
}
