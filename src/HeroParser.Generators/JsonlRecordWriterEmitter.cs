using System;
using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>
/// Emits a JSONL record writer that produces the bytes <c>JsonSerializer</c> produces for a plain contract.
/// </summary>
internal readonly struct JsonlRecordWriterEmitter
{
    private const string WRITERS_NAMESPACE = "global::HeroParser.JsonLines.Writing.Binders";

    internal static bool CanEmit(JsonlTypeDescriptor descriptor)
    {
        if (!descriptor.CanGenerateWriter)
            return false;

        var members = GetWrittenMembers(descriptor);
        return members.Count > 0
            && members.All(m => FormatWrite(m, "value") is not null && KeepsName(m.CustomJsonName ?? m.MemberName));
    }

    internal static void Emit(SourceBuilder builder, JsonlTypeDescriptor descriptor)
    {
        var members = GetWrittenMembers(descriptor);
        string className = $"JsonlRecordWriter_{descriptor.SafeClassName}";

        builder.AppendLine();
        builder.AppendLine($"internal sealed class {className} : {WRITERS_NAMESPACE}.IJsonlRecordWriter<{descriptor.FullyQualifiedName}>");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"internal static {WRITERS_NAMESPACE}.IJsonlRecordWriter<{descriptor.FullyQualifiedName}> Instance {{ get; }} = new {className}();");
        builder.AppendLine();
        builder.AppendLine("public global::System.Collections.Generic.IReadOnlyList<global::HeroParser.JsonLines.Reading.Binders.JsonlMemberContract> Members { get; } =");
        builder.AppendLine("[");
        builder.Indent();
        foreach (var member in members)
            builder.AppendLine(JsonlLineCursorBinderEmitter.FormatContract(member) + ",");
        builder.Unindent();
        builder.AppendLine("];");
        builder.AppendLine();
        JsonlRuleCheckEmitter.EmitCheckedRuleCount(builder, members);
        builder.AppendLine();
        JsonlRuleCheckEmitter.EmitMethod(builder, "public", descriptor.FullyQualifiedName, members);
        builder.AppendLine();
        builder.AppendLine($"public bool TryWrite({descriptor.FullyQualifiedName} record, bool camelCase, ref {WRITERS_NAMESPACE}.JsonlLineWriter writer)");
        builder.AppendLine("{");
        builder.Indent();
        if (!descriptor.IsValueType)
        {
            builder.AppendLine("if (record is null)");
            builder.AppendLine("    return false;");
        }
        for (int i = 0; i < members.Count; i++)
            EmitMember(builder, members[i], isFirst: i == 0);
        builder.AppendLine("writer.WriteToken(\"}\"u8);");
        builder.AppendLine("return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static List<JsonlMemberDescriptor> GetWrittenMembers(JsonlTypeDescriptor descriptor)
        => [.. descriptor.Members.Where(m => m.IsWritten)];

    private static void EmitMember(SourceBuilder builder, JsonlMemberDescriptor member, bool isFirst)
    {
        string declared = member.CustomJsonName ?? member.MemberName;
        string camel = member.CustomJsonName ?? JsonlGeneratorTypes.JsonCamelCase(member.MemberName);
        if (declared == camel)
        {
            builder.AppendLine($"writer.WriteToken({FormatToken(declared, isFirst)});");
        }
        else
        {
            builder.AppendLine("if (camelCase)");
            builder.AppendLine($"    writer.WriteToken({FormatToken(camel, isFirst)});");
            builder.AppendLine("else");
            builder.AppendLine($"    writer.WriteToken({FormatToken(declared, isFirst)});");
        }

        string value = $"record.{member.MemberName}";
        if (member.IsNullable && !member.IsReferenceType)
        {
            string local = $"value_{member.MemberName}";
            builder.AppendLine($"if ({value} is {{ }} {local})");
            builder.AppendLine("{");
            builder.AppendLine($"    {FormatWrite(member, local)}");
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine("{");
            builder.AppendLine("    writer.WriteNull();");
            builder.AppendLine("}");
        }
        else
        {
            builder.AppendLine(FormatWrite(member, value)!);
        }
    }

    private static string FormatToken(string name, bool isFirst)
        => $"\"{(isFirst ? "{" : ",")}\\\"{name}\\\":\"u8";

    /// <summary>Whether every JSON encoder in common use leaves the name unchanged.</summary>
    private static bool KeepsName(string name)
        => name.Length > 0 && name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.' or ' ' or '$' or '@' or '/' or ':');

    /// <summary>Formats the statement that writes a value, or returns null when only the serializer can write the type.</summary>
    private static string? FormatWrite(JsonlMemberDescriptor member, string value)
    {
        if (member.IsEnum)
        {
            return member.EnumUnderlyingReaderMethod switch
            {
                null => null,
                "GetByte" or "GetUInt16" or "GetUInt32" or "GetUInt64" => $"writer.WriteInteger((ulong){value});",
                _ => $"writer.WriteInteger((long){value});"
            };
        }

        return member.BaseTypeName switch
        {
            "string" or "System.String" => $"writer.WriteString({value});",
            "int" or "System.Int32" or "long" or "System.Int64" or "short" or "System.Int16" or "sbyte" or "System.SByte"
                => $"writer.WriteInteger((long){value});",
            "byte" or "System.Byte" or "ushort" or "System.UInt16" or "uint" or "System.UInt32" or "ulong" or "System.UInt64"
                => $"writer.WriteInteger((ulong){value});",
            "decimal" or "System.Decimal" => $"writer.WriteDecimal({value});",
            "double" or "System.Double" => $"if (!writer.TryWriteDouble({value})) return false;",
            "float" or "System.Single" => $"if (!writer.TryWriteSingle({value})) return false;",
            "float[]" or "System.Single[]" => $"if (!writer.TryWriteSingleArray({value})) return false;",
            "bool" or "System.Boolean" => $"writer.WriteBoolean({value});",
            "System.DateTime" => $"writer.WriteDateTime({value});",
            "System.DateTimeOffset" => $"writer.WriteDateTimeOffset({value});",
            "System.DateOnly" => $"writer.WriteDateOnly({value});",
            "System.TimeOnly" => $"writer.WriteTimeOnly({value});",
            "System.TimeSpan" => $"writer.WriteTimeSpan({value});",
            "System.Guid" => $"writer.WriteGuid({value});",
            _ => null
        };
    }
}
