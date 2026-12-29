using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace HeroParser.Generators;

/// <summary>
/// Emits the fast path of a JSONL byte binder. It reads the usual shape of a line with <c>JsonlLineCursor</c> and
/// declines everything else, which the <c>Utf8JsonReader</c> binder then handles from the start of the line.
/// </summary>
internal readonly struct JsonlLineCursorBinderEmitter
{
    private const string BINDERS_NAMESPACE = "global::HeroParser.JsonLines.Reading.Binders";
    private const string NAMES_TYPE = BINDERS_NAMESPACE + ".JsonlNameMatching";

    /// <summary>
    /// Whether <c>JsonSerializer</c> gives the same values as the cursor for every member, so that the fast path can
    /// also serve callers that pass a <c>JsonTypeInfo</c>.
    /// </summary>
    internal static bool CanStandInForSerializer(IReadOnlyList<JsonlMemberDescriptor> members)
        => members.All(m => m.IsEnum
            ? m.EnumUnderlyingReaderMethod is not null
            : GetCursorMethod(m) is not null || m.BaseTypeName is "float[]" or "System.Single[]");

    internal static void EmitCall(SourceBuilder builder, bool triesBinding)
    {
        builder.AppendLine($"if (TryReadLine(line, {NAMES_TYPE}.Any, declineUnknown: false, out var fast))");
        if (!triesBinding)
        {
            builder.AppendLine("    return fast;");
            return;
        }
        builder.AppendLine("{");
        builder.AppendLine("    result = fast;");
        builder.AppendLine("    return true;");
        builder.AppendLine("}");
    }

    internal static void Emit(
        SourceBuilder builder,
        JsonlTypeDescriptor descriptor,
        IReadOnlyList<JsonlMemberDescriptor> members,
        IReadOnlyList<string>[] keys,
        string? validateCall,
        IReadOnlyList<JsonlMemberDescriptor> presenceMembers,
        IReadOnlyList<JsonlMemberDescriptor> localMembers)
    {
        string signature = $"(global::System.ReadOnlySpan<byte> line, {NAMES_TYPE} names, bool declineUnknown, [global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out {descriptor.FullyQualifiedName} result)";

        builder.AppendLine();
        if (CanStandInForSerializer(members))
        {
            EmitSerializerStandIn(builder, members, signature);
            builder.AppendLine();
        }

        bool usesReader = members.Any(m => GetCursorMethod(m) is null);
        if (usesReader)
        {
            // The value parsers below throw on bad input. The general binder then reports the error in its own words.
            builder.AppendLine($"private static bool TryReadLine{signature}");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("try");
            builder.AppendLine("{");
            builder.AppendLine("    return TryReadLineCore(line, names, declineUnknown, out result);");
            builder.AppendLine("}");
            builder.AppendLine("catch (global::System.Exception ex) when (ex is JsonException or global::System.FormatException or global::System.OverflowException or global::System.InvalidOperationException or global::System.ArgumentException)");
            builder.AppendLine("{");
            builder.AppendLine("    result = default;");
            builder.AppendLine("    return false;");
            builder.AppendLine("}");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine();
        }

        builder.AppendLine($"private static bool {(usesReader ? "TryReadLineCore" : "TryReadLine")}{signature}");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("result = default;");
        builder.AppendLine($"var cursor = new {BINDERS_NAMESPACE}.JsonlLineCursor(line);");
        builder.AppendLine($"var record = new {descriptor.FullyQualifiedName}();");
        foreach (var m in presenceMembers)
            builder.AppendLine($"bool _has_{m.MemberName} = false;");
        foreach (var m in localMembers)
            builder.AppendLine($"{m.TypeName} _val_{m.MemberName} = default!;");
        if (usesReader && JsonlGeneratorTypes.NeedsCharDecodeHelper(members))
            builder.AppendLine("global::System.Span<char> chars = stackalloc char[128];");
        builder.AppendLine("int next = 0;");
        builder.AppendLine("while (true)");
        builder.AppendLine("{");
        builder.Indent();

        EmitExpectedMemberSwitch(builder, members, keys);

        builder.AppendLine("if (index < 0)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (!cursor.TryReadName(out var name))");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (!cursor.IsComplete)");
        builder.AppendLine("    return false;");
        if (validateCall is not null)
        {
            // In place of the serializer, a record that breaks a rule goes to the caller, so that the errors stay the same.
            builder.AppendLine($"if (names == {NAMES_TYPE}.Any)");
            builder.AppendLine("    " + validateCall);
            if (ChecksRules(members))
            {
                string missing = string.Concat(presenceMembers.Select(m => $"!_has_{m.MemberName} || "));
                builder.AppendLine($"else if ({missing}!PassesRules(record))");
                builder.AppendLine("    return false;");
            }
        }
        builder.AppendLine("result = record;");
        builder.AppendLine("return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("index = MatchName(name, names);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        builder.AppendLine("switch (index)");
        builder.AppendLine("{");
        builder.Indent();
        for (int i = 0; i < members.Count; i++)
        {
            builder.AppendLine($"case {i}:");
            builder.AppendLine("{");
            builder.Indent();
            EmitValue(builder, members[i]);
            builder.AppendLine("break;");
            builder.Unindent();
            builder.AppendLine("}");
        }
        builder.AppendLine("default:");
        builder.AppendLine("    if (declineUnknown || !cursor.TrySkipValue())");
        builder.AppendLine("        return false;");
        // The first member is only expected together with the opening brace, which has been read now.
        builder.AppendLine("    if (next == 0)");
        builder.AppendLine("        next = -1;");
        builder.AppendLine("    continue;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("next = index + 1;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
        EmitMatchName(builder, members, keys);
        if (ChecksRules(members))
        {
            builder.AppendLine();
            JsonlRuleCheckEmitter.EmitMethod(builder, "private static", descriptor.FullyQualifiedName, members);
        }
    }

    private static bool ChecksRules(IReadOnlyList<JsonlMemberDescriptor> members)
        => CanStandInForSerializer(members)
            && JsonlRuleCheckEmitter.CoversAllRules(members)
            && JsonlRuleCheckEmitter.CountRules(members) > 0;

    private static void EmitSerializerStandIn(SourceBuilder builder, IReadOnlyList<JsonlMemberDescriptor> members, string signature)
    {
        builder.AppendLine($"public global::System.Collections.Generic.IReadOnlyList<{BINDERS_NAMESPACE}.JsonlMemberContract> Members {{ get; }} =");
        builder.AppendLine("[");
        builder.Indent();
        foreach (var m in members)
            builder.AppendLine(FormatContract(m) + ",");
        builder.Unindent();
        builder.AppendLine("];");
        builder.AppendLine();
        JsonlRuleCheckEmitter.EmitCheckedRuleCount(builder, members);
        builder.AppendLine();
        builder.AppendLine($"public bool TryBindLikeSerializer{signature}");
        builder.AppendLine("    => TryReadLine(line, names, declineUnknown, out result);");
    }

    internal static string FormatContract(JsonlMemberDescriptor member)
    {
        string declared = member.CustomJsonName ?? member.MemberName;
        string camel = member.CustomJsonName ?? JsonlGeneratorTypes.JsonCamelCase(member.MemberName);
        return $"new(\"{new CSharpStringLiteral(declared).Escaped}\", \"{new CSharpStringLiteral(camel).Escaped}\", typeof({member.TypeOfTypeName}))";
    }

    /// <summary>Lines usually hold every member in declaration order, so the next name is compared directly.</summary>
    private static void EmitExpectedMemberSwitch(
        SourceBuilder builder, IReadOnlyList<JsonlMemberDescriptor> members, IReadOnlyList<string>[] keys)
    {
        builder.AppendLine("int index = -1;");
        builder.AppendLine("switch (next)");
        builder.AppendLine("{");
        builder.Indent();
        for (int i = 0; i < members.Count; i++)
        {
            string declared = members[i].CustomJsonName ?? members[i].MemberName;
            string camel = members[i].CustomJsonName ?? JsonlGeneratorTypes.JsonCamelCase(members[i].MemberName);
            var conditions = new List<string>();
            if (IsPlainName(declared))
            {
                string guard = declared == camel ? "" : $"names != {NAMES_TYPE}.CamelCase && ";
                conditions.Add($"{guard}cursor.TryReadToken({FormatToken(i, declared)})");
            }
            if (declared != camel && IsPlainName(camel))
            {
                string guard = keys[i].Contains(camel) ? $"names != {NAMES_TYPE}.Declared" : $"names == {NAMES_TYPE}.CamelCase";
                conditions.Add($"{guard} && cursor.TryReadToken({FormatToken(i, camel)})");
            }
            if (conditions.Count == 0)
                continue;

            builder.AppendLine($"case {i}:");
            builder.AppendLine($"    if ({string.Join(" || ", conditions.Select(c => conditions.Count > 1 ? $"({c})" : c))})");
            builder.AppendLine($"        index = {i};");
            builder.AppendLine("    break;");
        }
        builder.AppendLine("default:");
        builder.AppendLine("    break;");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static string FormatToken(int index, string name)
        => $"\"{(index == 0 ? "{" : ",")}\\\"{new CSharpStringLiteral(name).Escaped}\\\":\"u8";

    private static bool IsPlainName(string name)
        => name.All(c => c >= ' ' && c != '"' && c != '\\' && !char.IsSurrogate(c));

    private static void EmitMatchName(SourceBuilder builder, IReadOnlyList<JsonlMemberDescriptor> members, IReadOnlyList<string>[] keys)
    {
        var byLength = new SortedDictionary<int, List<(int Index, string Name, string? Condition)>>();
        for (int i = 0; i < members.Count; i++)
        {
            string declared = members[i].CustomJsonName ?? members[i].MemberName;
            string camel = members[i].CustomJsonName ?? JsonlGeneratorTypes.JsonCamelCase(members[i].MemberName);
            foreach (string name in keys[i].Concat([declared, camel]).Distinct())
            {
                var modes = new List<string>();
                if (keys[i].Contains(name))
                    modes.Add("Any");
                if (name == declared)
                    modes.Add("Declared");
                if (name == camel)
                    modes.Add("CamelCase");

                string? condition = modes.Count == 3 ? null : string.Join(" or ", modes.Select(m => $"{NAMES_TYPE}.{m}"));
                int length = Encoding.UTF8.GetByteCount(name);
                if (!byLength.TryGetValue(length, out var list))
                    byLength[length] = list = [];
                list.Add((i, name, condition));
            }
        }

        builder.AppendLine($"private static int MatchName(global::System.ReadOnlySpan<byte> name, {NAMES_TYPE} names)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("switch (name.Length)");
        builder.AppendLine("{");
        builder.Indent();
        foreach (var entry in byLength)
        {
            builder.AppendLine($"case {entry.Key}:");
            builder.Indent();
            foreach (var (index, name, condition) in entry.Value)
            {
                string guard = condition is null ? "" : $"names is {condition} && ";
                builder.AppendLine($"if ({guard}global::System.MemoryExtensions.SequenceEqual(name, \"{new CSharpStringLiteral(name).Escaped}\"u8))");
                builder.AppendLine($"    return {index};");
            }
            builder.AppendLine("break;");
            builder.Unindent();
        }
        builder.AppendLine("default:");
        builder.AppendLine("    break;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return -1;");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static void EmitValue(SourceBuilder builder, JsonlMemberDescriptor member)
    {
        bool useLocal = !member.HasGetter && JsonlValidationEmitter.HasAnyValidation(member);
        string? method = GetCursorMethod(member);
        if (method is null)
        {
            if (member.IsEnum && member.EnumUnderlyingReaderMethod is not null)
            {
                builder.AppendLine($"if (names != {NAMES_TYPE}.Any && !cursor.IsAtNumber)");
                builder.AppendLine("    return false;");
            }
            builder.AppendLine("if (!cursor.TryCreateReader(out var reader))");
            builder.AppendLine("    return false;");
            JsonlPropertyParsingEmitter.EmitPropertyParsing(builder, member, useLocal);
            builder.AppendLine("cursor.Advance(in reader);");
            return;
        }

        bool isNullableValue = member.IsNullable && !member.IsReferenceType;
        if (isNullableValue)
        {
            builder.AppendLine("if (cursor.TryReadNull())");
            builder.AppendLine("{");
            EmitAssignment(builder, member, useLocal, "null");
            builder.AppendLine("    break;");
            builder.AppendLine("}");
        }
        builder.AppendLine($"if (!cursor.{method}(out {(member.IsReferenceType ? "string?" : member.UnderlyingTypeName)} value))");
        builder.AppendLine("    return false;");
        EmitAssignment(builder, member, useLocal, member.IsReferenceType ? "value!" : "value");
        if (JsonlValidationEmitter.RequiresValueTypePresenceFlag(member))
            builder.AppendLine($"_has_{member.MemberName} = true;");
    }

    private static void EmitAssignment(SourceBuilder builder, JsonlMemberDescriptor member, bool useLocal, string value)
    {
        if (useLocal)
            builder.AppendLine($"_val_{member.MemberName} = {value};");
        builder.AppendLine($"record.{member.MemberName} = {value};");
    }

    /// <summary>Gets the cursor method for a member, or null when the general value parser must read it.</summary>
    private static string? GetCursorMethod(JsonlMemberDescriptor member)
        => member.IsEnum ? null : member.BaseTypeName switch
        {
            "string" or "System.String" => "TryReadString",
            "int" or "System.Int32" or "long" or "System.Int64" or "short" or "System.Int16" or "sbyte" or "System.SByte"
                or "byte" or "System.Byte" or "ushort" or "System.UInt16" or "uint" or "System.UInt32"
                or "ulong" or "System.UInt64" => "TryReadInteger",
            "decimal" or "System.Decimal" => "TryReadDecimal",
            "double" or "System.Double" => "TryReadDouble",
            "float" or "System.Single" => "TryReadSingle",
            "bool" or "System.Boolean" => "TryReadBoolean",
            "System.DateTime" when member.ParseFormat is null => "TryReadDateTime",
            "System.DateTimeOffset" when member.ParseFormat is null => "TryReadDateTimeOffset",
            "System.Guid" when member.ParseFormat is null => "TryReadGuid",
            _ => null
        };
}
