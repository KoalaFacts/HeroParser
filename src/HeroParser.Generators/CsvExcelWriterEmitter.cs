using System.Collections.Generic;

namespace HeroParser.Generators;

/// <summary>
/// Emits direct Excel record writer delegates and template registrations.
/// </summary>
internal readonly struct CsvExcelWriterEmitter
{
    internal static void EmitExcelWriterRegistration(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<CsvMemberDescriptor> members, ref bool needsExcelSpanHelper)
    {
        // Emit the templates array
        builder.AppendLine($"var excelTemplates_{fullyQualifiedName.Replace(".", "_").Replace("::", "_")} = new {CsvGeneratorTypes.EXCEL_WRITER_TYPE}<{fullyQualifiedName}>.WriterTemplate[]");
        builder.AppendLine("{");
        builder.Indent();

        foreach (var member in members)
        {
            builder.AppendLine($"new {CsvGeneratorTypes.EXCEL_WRITER_TYPE}<{fullyQualifiedName}>.WriterTemplate(");
            builder.Indent();
            builder.AppendLine($"\"{member.MemberName}\",");
            builder.AppendLine($"typeof({member.TypeofTypeName}),");
            builder.AppendLine($"\"{member.HeaderName}\",");
            var writerFormat = member.WriteFormat ?? member.Format;
            builder.AppendLine(writerFormat is null ? "null," : $"\"{writerFormat}\",");
            builder.AppendLine($"{member.GetterFactory},");
            member.Validation.EmitWriteValidationArgument(builder);
            builder.Unindent();
        }

        builder.Unindent();
        builder.AppendLine("};");

        // Register with both templates and direct writer
        builder.AppendLine($"{CsvGeneratorTypes.EXCEL_WRITER_FACTORY_TYPE}.RegisterGeneratedWriter(typeof({fullyQualifiedName}), options => {CsvGeneratorTypes.EXCEL_WRITER_TYPE}<{fullyQualifiedName}>.CreateFromTemplates(options, excelTemplates_{fullyQualifiedName.Replace(".", "_").Replace("::", "_")},");
        builder.Indent();
        EmitExcelDirectWriter(builder, fullyQualifiedName, members, ref needsExcelSpanHelper);
        builder.Unindent();
        builder.AppendLine("));");
        builder.AppendLine();
    }

    private static void EmitExcelDirectWriter(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<CsvMemberDescriptor> members, ref bool needsExcelSpanHelper)
    {
        // Emit a lambda that writes each property directly without boxing
        builder.AppendLine($"(global::HeroParser.Excels.Xlsx.XlsxWriter.SheetWriter sw, {fullyQualifiedName} record, int rowNumber, global::HeroParser.Excels.Core.ExcelWriteOptions opts) =>");
        builder.AppendLine("{");
        builder.Indent();

        builder.AppendLine("var culture = opts.Culture ?? System.Globalization.CultureInfo.InvariantCulture;");
        builder.AppendLine();

        // Validation is handled by ExcelRecordWriter before invoking this delegate

        builder.AppendLine("sw.StartRow(rowNumber);");

        for (int i = 0; i < members.Count; i++)
        {
            var member = members[i];
            int colIndex = i + 1;
            var writerFormat = member.WriteFormat ?? member.Format;
            EmitExcelDirectCellWrite(builder, member, colIndex, writerFormat, ref needsExcelSpanHelper);
        }

        builder.AppendLine("sw.EndRow();");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static void EmitExcelDirectCellWrite(SourceBuilder builder, CsvMemberDescriptor member, int colIndex, string? format, ref bool needsExcelSpanHelper)
    {
        var propExpr = $"record.{member.MemberName}";
        var baseType = member.BaseTypeName;

        // Handle nullable value types vs reference types vs non-nullable value types
        if (member.IsNullable && !member.IsReferenceType)
        {
            builder.AppendLine($"if ({propExpr}.HasValue)");
            builder.AppendLine("{");
            builder.Indent();
            EmitExcelDirectCellWriteCore(builder, $"{propExpr}.Value", baseType, member.IsEnum, member.IsSpanFormattable, member.IsFormattable, colIndex, format, ref needsExcelSpanHelper);
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine($"    sw.WriteCellEmpty({colIndex});");
            return;
        }

        if (baseType == "string")
        {
            builder.AppendLine($"var v{colIndex} = {propExpr};");
            builder.AppendLine($"if (v{colIndex} is null || v{colIndex}.Length == 0 || v{colIndex} == opts.NullValue)");
            builder.AppendLine($"    sw.WriteCellEmpty({colIndex});");
            builder.AppendLine("else");
            builder.AppendLine($"    sw.WriteCellString({colIndex}, v{colIndex});");
            return;
        }

        if (member.IsReferenceType)
        {
            builder.AppendLine($"var v{colIndex} = {propExpr};");
            builder.AppendLine($"if (v{colIndex} is null)");
            builder.AppendLine($"    sw.WriteCellEmpty({colIndex});");
            builder.AppendLine("else");
            builder.AppendLine("{");
            builder.Indent();
            EmitExcelDirectCellWriteCore(builder, $"v{colIndex}", baseType, member.IsEnum, member.IsSpanFormattable, member.IsFormattable, colIndex, format, ref needsExcelSpanHelper);
            builder.Unindent();
            builder.AppendLine("}");
            return;
        }

        EmitExcelDirectCellWriteCore(builder, propExpr, baseType, member.IsEnum, member.IsSpanFormattable, member.IsFormattable, colIndex, format, ref needsExcelSpanHelper);
    }

    private static void EmitExcelDirectCellWriteCore(SourceBuilder builder, string valueExpr, string baseType, bool isEnum, bool isSpanFormattable, bool isFormattable, int colIndex, string? format, ref bool needsExcelSpanHelper)
    {
        // For types that support runtime format options, check both the attribute format and the options format.
        // Attribute format takes precedence, then options format, then default behavior.
        var fmtExpr = format != null ? $"\"{format}\"" : null;

        switch (baseType)
        {
            case "int" or "System.Int32" or "short" or "System.Int16"
                or "byte" or "System.Byte" or "uint" or "System.UInt32"
                or "ushort" or "System.UInt16" or "sbyte" or "System.SByte":
                needsExcelSpanHelper = true;
                if (format != null)
                {
                    // Attribute format is known at compile time — always use it
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                }
                else
                {
                    // Check runtime NumberFormat option
                    builder.AppendLine("if (opts.NumberFormat is not null)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.NumberFormat, culture);");
                    builder.AppendLine("else");
                    builder.AppendLine($"    sw.WriteCellNumber({colIndex}, (double){valueExpr});");
                }
                break;

            case "double" or "System.Double" or "float" or "System.Single":
                needsExcelSpanHelper = true;
                if (format != null)
                {
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                }
                else
                {
                    builder.AppendLine("if (opts.NumberFormat is not null)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.NumberFormat, culture);");
                    builder.AppendLine($"else if ((double){valueExpr} == 0d || global::System.Double.IsNormal((double){valueExpr}))");
                    builder.AppendLine($"    sw.WriteCellNumber({colIndex}, (double){valueExpr});");
                    builder.AppendLine("else");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, null, culture);");
                }
                break;

            case "long" or "System.Int64":
                needsExcelSpanHelper = true;
                if (format != null)
                {
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                }
                else
                {
                    // Excel only preserves up to 15 significant digits in numeric cells (10^15 - 1)
                    builder.AppendLine($"if (opts.NumberFormat is not null)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.NumberFormat, culture);");
                    builder.AppendLine($"else if ({valueExpr} is < -999_999_999_999_999L or > 999_999_999_999_999L)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, null, global::System.Globalization.CultureInfo.InvariantCulture);");
                    builder.AppendLine("else");
                    builder.AppendLine($"    sw.WriteCellNumber({colIndex}, (double){valueExpr});");
                }
                break;

            case "ulong" or "System.UInt64":
                needsExcelSpanHelper = true;
                if (format != null)
                {
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                }
                else
                {
                    builder.AppendLine($"if (opts.NumberFormat is not null)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.NumberFormat, culture);");
                    builder.AppendLine($"else if ({valueExpr} > 999_999_999_999_999UL)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, null, global::System.Globalization.CultureInfo.InvariantCulture);");
                    builder.AppendLine("else");
                    builder.AppendLine($"    sw.WriteCellNumber({colIndex}, (double){valueExpr});");
                }
                break;

            case "decimal" or "System.Decimal":
                needsExcelSpanHelper = true;
                // Always write decimal as span-formatted string to preserve precision
                builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr ?? "opts.NumberFormat"}, culture);");
                break;

            case "bool" or "System.Boolean":
                if (format != null)
                    builder.AppendLine($"sw.WriteCellString({colIndex}, {valueExpr}.ToString(culture));");
                else
                    builder.AppendLine($"sw.WriteCellBoolean({colIndex}, {valueExpr});");
                break;

            case "System.DateTime":
                needsExcelSpanHelper = true;
                if (format != null)
                {
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                }
                else
                {
                    builder.AppendLine("if (opts.DateTimeFormat is not null)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.DateTimeFormat, culture);");
                    builder.AppendLine($"else if ({valueExpr} < new global::System.DateTime(1900, 3, 1) || {valueExpr}.Ticks % global::System.TimeSpan.TicksPerSecond != 0)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, \"yyyy-MM-ddTHH:mm:ss.fffffff\", global::System.Globalization.CultureInfo.InvariantCulture);");
                    builder.AppendLine("else");
                    builder.AppendLine($"    sw.WriteCellDate({colIndex}, {valueExpr});");
                }
                break;

            case "System.DateTimeOffset":
                needsExcelSpanHelper = true;
                // Write as ISO 8601 by default to preserve offset
                if (format != null)
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                else
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.DateTimeFormat ?? \"O\", culture);");
                break;

            case "System.DateOnly":
                needsExcelSpanHelper = true;
                if (format != null)
                {
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                }
                else
                {
                    builder.AppendLine("if (opts.DateOnlyFormat is not null)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.DateOnlyFormat, culture);");
                    builder.AppendLine($"else if ({valueExpr} < new global::System.DateOnly(1900, 3, 1))");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, \"yyyy-MM-dd\", global::System.Globalization.CultureInfo.InvariantCulture);");
                    builder.AppendLine("else");
                    builder.AppendLine($"    sw.WriteCellDate({colIndex}, {valueExpr}.ToDateTime(System.TimeOnly.MinValue));");
                }
                break;

            case "System.TimeOnly":
                needsExcelSpanHelper = true;
                if (format != null)
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                else
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.TimeOnlyFormat ?? ({valueExpr}.Ticks % global::System.TimeSpan.TicksPerSecond == 0 ? \"HH:mm:ss\" : \"O\"), culture);");
                break;

            case "System.TimeSpan":
                needsExcelSpanHelper = true;
                if (format != null)
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                else
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.TimeSpanFormat ?? \"c\", culture);");
                break;

            case "char" or "System.Char":
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("global::System.Span<char> ch = stackalloc char[1];");
                builder.AppendLine($"ch[0] = {valueExpr};");
                builder.AppendLine($"sw.WriteCellLiteralString({colIndex}, ch);");
                builder.Unindent();
                builder.AppendLine("}");
                break;

            case "System.Half":
                needsExcelSpanHelper = true;
                if (format != null)
                {
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr}, culture);");
                }
                else
                {
                    builder.AppendLine("if (opts.NumberFormat is not null)");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, opts.NumberFormat, culture);");
                    builder.AppendLine($"else if (global::System.Half.IsFinite({valueExpr}))");
                    builder.AppendLine($"    sw.WriteCellNumber({colIndex}, (double){valueExpr});");
                    builder.AppendLine("else");
                    builder.AppendLine($"    WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, null, culture);");
                }
                break;

            case "System.Int128" or "System.UInt128" or "System.Numerics.BigInteger":
                needsExcelSpanHelper = true;
                builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr ?? "opts.NumberFormat"}, culture);");
                break;

            case "System.Uri":
                builder.AppendLine($"sw.WriteCellString({colIndex}, {valueExpr}.OriginalString);");
                break;

            case "byte[]" or "System.Byte[]":
                builder.AppendLine($"sw.WriteCellLiteralString({colIndex}, {valueExpr}.Length == 0 ? \"base64:\" : global::System.Convert.ToBase64String({valueExpr}));");
                break;

            case "System.Guid":
                needsExcelSpanHelper = true;
                builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, null, culture);");
                break;

            default:
                if (isEnum)
                {
                    builder.AppendLine($"sw.WriteCellString({colIndex}, {valueExpr}.ToString());");
                }
                else if (isSpanFormattable)
                {
                    needsExcelSpanHelper = true;
                    builder.AppendLine($"WriteExcelSpanFormattable(sw, {colIndex}, {valueExpr}, {fmtExpr ?? "null"}, culture);");
                }
                else if (isFormattable)
                {
                    builder.AppendLine($"sw.WriteCellString({colIndex}, ((global::System.IFormattable){valueExpr}).ToString({fmtExpr ?? "null"}, culture));");
                }
                else
                {
                    builder.AppendLine($"sw.WriteCellString({colIndex}, {valueExpr}.ToString() ?? \"\");");
                }
                break;
        }
    }
}
