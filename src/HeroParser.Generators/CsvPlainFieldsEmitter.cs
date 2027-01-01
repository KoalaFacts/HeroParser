using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>
/// Emits the part of a CSV byte binder that reads rows whose fields need no trimming.
/// </summary>
internal readonly struct CsvPlainFieldsEmitter
{
    private const string ISO_DATE = "yyyy-MM-dd";

    /// <summary>
    /// Whether whole records can be read from plain fields. Other members, and validation, need the row itself.
    /// </summary>
    internal static bool CoversRecord(IReadOnlyList<CsvMemberDescriptor> members)
        => members.All(Covers);

    internal static bool Covers(CsvMemberDescriptor member)
        => !member.Validation.HasAnyRule && (member.BaseTypeName == "string" || CsvByteParsingEmitter.ParsesColumn(member));

    /// <summary>
    /// Emits <c>TryBindPlainFields</c>. It returns <see langword="false"/> for a row that the general path has to look at,
    /// which then reads the record again and reports what is wrong with it.
    /// </summary>
    internal static void EmitTryBindPlainFields(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<CsvMemberDescriptor> members)
    {
        builder.AppendLine("public bool BindsPlainFields => _lastPlainIndex != int.MaxValue;");
        builder.AppendLine();
        // Inlined, its locals would join the frame of the record loop, which clears them for every record.
        builder.AppendLine("[MethodImpl(MethodImplOptions.NoInlining)]");
        builder.AppendLine($"public bool TryBindPlainFields({CsvGeneratorTypes.PLAIN_FIELDS_TYPE} fields, int columnCount, int quote, out {fullyQualifiedName} result)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("result = default!;");
        builder.AppendLine("if ((uint)_lastPlainIndex >= (uint)columnCount)");
        builder.AppendLine("    return false;");
        builder.AppendLine();
        builder.AppendLine($"var instance = new {fullyQualifiedName}();");
        foreach (var member in members)
            EmitField(builder, member, member.IsNullable ? $"if (fields.HoldsQuote(_{member.MemberName}Index, quote)) return false;" : "return false;", ", quote");
        builder.AppendLine("result = instance;");
        builder.AppendLine("return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    /// <summary>
    /// Emits the statements that read one covered member, and <paramref name="otherwise"/> for text that isn't a value.
    /// </summary>
    internal static void EmitField(SourceBuilder builder, CsvMemberDescriptor member, string? otherwise, string quoteArgument = "")
    {
        string name = member.MemberName;
        if (member.BaseTypeName == "string")
        {
            builder.AppendLine($"instance.{name} = fields.ReadString(_{name}Index{quoteArgument});");
            return;
        }

        PrimitiveParseDescriptor.TryResolve(member.BaseTypeName, out var primitive);
        string condition = primitive.TryParseMethod switch
        {
            "TryParseInt32" => $"TryReadInt32(_{name}Index, out var plain_{name})",
            "TryParseInt64" => $"TryReadInt64(_{name}Index, out var plain_{name})",
            "TryParseDouble" => $"TryReadDouble(_{name}Index, out var plain_{name})",
            "TryParseDecimal" => $"TryReadDecimal(_{name}Index, out var plain_{name})",
            "TryParseBoolean" => $"TryReadBoolean(_{name}Index, out var plain_{name})",
            // Without a format, the framework reads this shape as the same date.
            "TryParseDateTime" or "TryParseDateOnly" when member.Format is null or ISO_DATE =>
                $"{primitive.TryParseMethod.Replace("Parse", "Read")}(_{name}Index, out var plain_{name}{(member.Format is null ? "" : $", \"{ISO_DATE}\"")})",
            _ => $"GetColumn(_{name}Index).{GetParseCall(member, primitive, $"plain_{name}")}"
        };
        builder.AppendLine($"if (fields.{condition})");
        builder.AppendLine($"    instance.{name} = plain_{name};");
        if (otherwise is not null)
        {
            builder.AppendLine("else");
            builder.AppendLine($"    {otherwise}");
        }
    }

    /// <summary>Emits the method that finds the highest column index which a plain row must have.</summary>
    internal static void EmitFindLastPlainIndex(SourceBuilder builder, IReadOnlyList<CsvMemberDescriptor> members)
    {
        builder.AppendLine("private int FindLastPlainIndex()");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (_nullValuesUtf8 is not null || !_culture.Equals(CultureInfo.InvariantCulture))");
        builder.AppendLine("    return int.MaxValue;");
        builder.AppendLine("uint last = 0;");
        foreach (var member in members)
        {
            // A missing column stays at -1, which as an unsigned number is above every other index.
            builder.AppendLine($"last = Math.Max(last, (uint)_{member.MemberName}Index);");
        }
        builder.AppendLine("return (int)Math.Min(last, int.MaxValue);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static string GetParseCall(CsvMemberDescriptor member, PrimitiveParseDescriptor primitive, string local)
    {
        string format = primitive.Category == PrimitiveParseCategory.DateTime && member.Format is not null
            ? $", \"{new CSharpStringLiteral(member.Format).Escaped}\""
            : "";
        string culture = primitive.Category == PrimitiveParseCategory.DateTime || primitive.CsvPassesCulture ? ", _culture" : "";
        return $"{primitive.TryParseMethod}(out var {local}{format}{culture})";
    }
}
