using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class CsvRecordBinderGenerator
{
    private static bool HasAnyValidation(MemberDescriptor member, bool excludeNotNull = false)
    {
        return (!excludeNotNull && member.Validation.NotNull) || member.Validation.NotEmpty
            || member.Validation.MaxLength >= 0 || member.Validation.MinLength >= 0
            || member.Validation.HasRange
            || member.Validation.Pattern != null;
    }

    private static bool HasAnyValidation(IReadOnlyList<MemberDescriptor> members)
    {
        foreach (var m in members) if (HasAnyValidation(m)) return true;
        return false;
    }

    private static void EmitValidationChecks(SourceBuilder builder, MemberDescriptor member, bool excludeNotNull = false)
    {
        // NotNull validation — catches both empty and whitespace-only values
        if (member.Validation.NotNull && !excludeNotNull)
        {
            builder.AppendLine("if (IsAllAsciiWhiteSpace(utf8))");
            builder.AppendLine("{");
            builder.Indent();
            EmitAddValidationError(builder, member, "NotNull", "Value is required");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        string memberExpr = member.GetterFactory is null ? $"_val_{member.MemberName}" : $"instance.{member.MemberName}";

        // NotEmpty validation (string only)
        if (member.Validation.NotEmpty)
        {
            builder.AppendLine($"if (!utf8.IsEmpty && string.IsNullOrWhiteSpace({memberExpr}))");
            builder.AppendLine("{");
            builder.Indent();
            EmitAddValidationError(builder, member, "NotEmpty", "Value must not be empty or whitespace");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        // MaxLength validation (string only)
        if (member.Validation.MaxLength >= 0)
        {
            builder.AppendLine($"if ({memberExpr} != null && {memberExpr}.Length > {member.Validation.MaxLength})");
            builder.AppendLine("{");
            builder.Indent();
            EmitAddValidationError(builder, member, "MaxLength", $"Value exceeds maximum length of {member.Validation.MaxLength}");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        // MinLength validation (string only)
        if (member.Validation.MinLength >= 0)
        {
            builder.AppendLine($"if ({memberExpr} != null && {memberExpr}.Length < {member.Validation.MinLength})");
            builder.AppendLine("{");
            builder.Indent();
            EmitAddValidationError(builder, member, "MinLength", $"Value is shorter than minimum length of {member.Validation.MinLength}");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        // Range validation (numeric only)
        if (member.Validation.HasRange)
        {
            var valueExpr = memberExpr;
            if (member.Validation.BuildRangeViolationCondition(valueExpr, member.BaseTypeName) is { } rangeCondition)
            {
                builder.AppendLine(rangeCondition == "true"
                    ? "if (!utf8.IsEmpty)"
                    : $"if (!utf8.IsEmpty && ({rangeCondition}))");
                builder.AppendLine("{");
                builder.Indent();
                var rangeMsg = member.Validation.FormatRangeMessage();
                EmitAddValidationError(builder, member, "Range", rangeMsg);
                builder.AppendLine("valid = false;");
                builder.Unindent();
                builder.AppendLine("}");
            }
        }

        // Pattern validation (string only)
        if (member.Validation.Pattern != null)
        {
            builder.AppendLine($"if ({memberExpr} != null && !_pattern_{member.MemberName}.IsMatch({memberExpr}))");
            builder.AppendLine("{");
            builder.Indent();
            EmitAddValidationError(builder, member, "Pattern", "Value does not match pattern");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }
    }

    private static void EmitAddValidationError(SourceBuilder builder, MemberDescriptor member, string rule, string message)
    {
        var columnName = member.AttributeIndex.HasValue ? "null" : $"\"{member.HeaderName}\"";
        var indexField = $"_{member.MemberName}Index";
        builder.AppendLine($"errors?.Add(new global::HeroParser.Validation.ValidationError");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"RowNumber = rowNumber,");
        builder.AppendLine($"ColumnIndex = {indexField},");
        builder.AppendLine($"ColumnName = {columnName},");
        builder.AppendLine($"PropertyName = \"{member.MemberName}\",");
        builder.AppendLine($"Rule = \"{rule}\",");
        builder.AppendLine($"Message = \"{new CSharpStringLiteral(message).Escaped}\",");
        builder.AppendLine($"RawValue = row[{indexField}].ToString()");
        builder.Unindent();
        builder.AppendLine("});");
    }

    private static void EmitCharValidationChecks(SourceBuilder builder, MemberDescriptor member, bool excludeNotNull = false)
    {
        if (member.Validation.NotNull && !excludeNotNull)
        {
            builder.AppendLine("if (IsAllAsciiWhiteSpace(span))");
            builder.AppendLine("{");
            builder.Indent();
            EmitCharAddValidationError(builder, member, "NotNull", "Value is required");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        string memberExpr = member.GetterFactory is null ? $"_val_{member.MemberName}" : $"instance.{member.MemberName}";

        if (member.Validation.NotEmpty)
        {
            builder.AppendLine($"if (!span.IsEmpty && string.IsNullOrWhiteSpace({memberExpr}))");
            builder.AppendLine("{");
            builder.Indent();
            EmitCharAddValidationError(builder, member, "NotEmpty", "Value must not be empty or whitespace");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (member.Validation.MaxLength >= 0)
        {
            builder.AppendLine($"if ({memberExpr} != null && {memberExpr}.Length > {member.Validation.MaxLength})");
            builder.AppendLine("{");
            builder.Indent();
            EmitCharAddValidationError(builder, member, "MaxLength", $"Value exceeds maximum length of {member.Validation.MaxLength}");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (member.Validation.MinLength >= 0)
        {
            builder.AppendLine($"if ({memberExpr} != null && {memberExpr}.Length < {member.Validation.MinLength})");
            builder.AppendLine("{");
            builder.Indent();
            EmitCharAddValidationError(builder, member, "MinLength", $"Value is shorter than minimum length of {member.Validation.MinLength}");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (member.Validation.HasRange)
        {
            var valueExpr = memberExpr;
            if (member.Validation.BuildRangeViolationCondition(valueExpr, member.BaseTypeName) is { } rangeCondition)
            {
                builder.AppendLine(rangeCondition == "true"
                    ? "if (!span.IsEmpty)"
                    : $"if (!span.IsEmpty && ({rangeCondition}))");
                builder.AppendLine("{");
                builder.Indent();
                var rangeMsg = member.Validation.FormatRangeMessage();
                EmitCharAddValidationError(builder, member, "Range", rangeMsg);
                builder.AppendLine("valid = false;");
                builder.Unindent();
                builder.AppendLine("}");
            }
        }

        if (member.Validation.Pattern != null)
        {
            builder.AppendLine($"if ({memberExpr} != null && !_pattern_{member.MemberName}.IsMatch({memberExpr}))");
            builder.AppendLine("{");
            builder.Indent();
            EmitCharAddValidationError(builder, member, "Pattern", "Value does not match pattern");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }
    }

    private static void EmitCharAddValidationError(SourceBuilder builder, MemberDescriptor member, string rule, string message)
    {
        var columnName = member.AttributeIndex.HasValue ? "null" : $"\"{member.HeaderName}\"";
        var indexField = $"_{member.MemberName}Index";
        builder.AppendLine($"errors?.Add(new global::HeroParser.Validation.ValidationError");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"RowNumber = rowNumber,");
        builder.AppendLine($"ColumnIndex = {indexField},");
        builder.AppendLine($"ColumnName = {columnName},");
        builder.AppendLine($"PropertyName = \"{member.MemberName}\",");
        builder.AppendLine($"Rule = \"{rule}\",");
        builder.AppendLine($"Message = \"{new CSharpStringLiteral(message).Escaped}\",");
        builder.AppendLine($"RawValue = row[{indexField}].ToString()");
        builder.Unindent();
        builder.AppendLine("});");
    }
}
