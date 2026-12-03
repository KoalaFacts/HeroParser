using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class FixedWidthRecordBinderGenerator
{
    private static void EmitByteValidationChecks(SourceBuilder builder, MemberDescriptor member, bool excludeNotNull = false)
    {
        if (member.Validation.NotNull && !excludeNotNull)
        {
            builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            builder.AppendLine("{");
            builder.Indent();
            EmitByteAddValidationError(builder, member, "NotNull", "Value is required");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (member.Validation.NotEmpty)
        {
            builder.AppendLine($"if (!utf8.IsEmpty && string.IsNullOrWhiteSpace(instance.{member.MemberName}))");
            builder.AppendLine("{");
            builder.Indent();
            EmitByteAddValidationError(builder, member, "NotEmpty", "Value must not be empty or whitespace");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (member.Validation.MaxLength >= 0)
        {
            builder.AppendLine($"if (instance.{member.MemberName} != null && instance.{member.MemberName}.Length > {member.Validation.MaxLength})");
            builder.AppendLine("{");
            builder.Indent();
            EmitByteAddValidationError(builder, member, "MaxLength", $"Value exceeds maximum length of {member.Validation.MaxLength}");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (member.Validation.MinLength >= 0)
        {
            builder.AppendLine($"if (instance.{member.MemberName} != null && instance.{member.MemberName}.Length < {member.Validation.MinLength})");
            builder.AppendLine("{");
            builder.Indent();
            EmitByteAddValidationError(builder, member, "MinLength", $"Value is shorter than minimum length of {member.Validation.MinLength}");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (member.Validation.HasRange)
        {
            var valueExpr = $"instance.{member.MemberName}";
            if (member.Validation.BuildRangeViolationCondition(valueExpr, member.BaseTypeName) is { } rangeCondition)
            {
                builder.AppendLine(rangeCondition == "true"
                    ? "if (!utf8.IsEmpty)"
                    : $"if (!utf8.IsEmpty && ({rangeCondition}))");
                builder.AppendLine("{");
                builder.Indent();
                var rangeMsg = member.Validation.FormatRangeMessage();
                EmitByteAddValidationError(builder, member, "Range", rangeMsg);
                builder.AppendLine("valid = false;");
                builder.Unindent();
                builder.AppendLine("}");
            }
        }

        if (member.Validation.Pattern != null)
        {
            builder.AppendLine($"if (instance.{member.MemberName} != null && !_byte_pattern_{member.MemberName}.IsMatch(instance.{member.MemberName}))");
            builder.AppendLine("{");
            builder.Indent();
            EmitByteAddValidationError(builder, member, "Pattern", "Value does not match pattern");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }
    }

    private static void EmitByteAddValidationError(SourceBuilder builder, MemberDescriptor member, string rule, string message)
    {
        builder.AppendLine("errors?.Add(new global::HeroParser.Validation.ValidationError");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("RowNumber = rowNumber,");
        builder.AppendLine($"ColumnIndex = {member.Start},");
        builder.AppendLine("ColumnName = null,");
        builder.AppendLine($"PropertyName = \"{member.MemberName}\",");
        builder.AppendLine($"Rule = \"{rule}\",");
        builder.AppendLine($"Message = \"{new CSharpStringLiteral(message).Escaped}\",");
        builder.AppendLine("RawValue = FixedWidthUtf8BindingHelper.Decode(utf8)");
        builder.Unindent();
        builder.AppendLine("});");
    }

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
        // NotNull validation
        if (member.Validation.NotNull && !excludeNotNull)
        {
            builder.AppendLine($"if (span.IsEmpty || span.IsWhiteSpace())");
            builder.AppendLine("{");
            builder.Indent();
            EmitAddValidationError(builder, member, "NotNull", "Value is required");
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        // NotEmpty validation (string only)
        if (member.Validation.NotEmpty)
        {
            builder.AppendLine($"if (!span.IsEmpty && string.IsNullOrWhiteSpace(instance.{member.MemberName}))");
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
            builder.AppendLine($"if (instance.{member.MemberName} != null && instance.{member.MemberName}.Length > {member.Validation.MaxLength})");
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
            builder.AppendLine($"if (instance.{member.MemberName} != null && instance.{member.MemberName}.Length < {member.Validation.MinLength})");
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
            var valueExpr = $"instance.{member.MemberName}";
            if (member.Validation.BuildRangeViolationCondition(valueExpr, member.BaseTypeName) is { } rangeCondition)
            {
                builder.AppendLine(rangeCondition == "true"
                    ? "if (!span.IsEmpty)"
                    : $"if (!span.IsEmpty && ({rangeCondition}))");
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
            builder.AppendLine($"if (instance.{member.MemberName} != null && !_pattern_{member.MemberName}.IsMatch(instance.{member.MemberName}))");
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
        builder.AppendLine($"errors?.Add(new global::HeroParser.Validation.ValidationError");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"RowNumber = rowNumber,");
        builder.AppendLine($"ColumnIndex = {member.Start},");
        builder.AppendLine($"ColumnName = null,");
        builder.AppendLine($"PropertyName = \"{member.MemberName}\",");
        builder.AppendLine($"Rule = \"{rule}\",");
        builder.AppendLine($"Message = \"{new CSharpStringLiteral(message).Escaped}\",");
        builder.AppendLine($"RawValue = new string(span)");
        builder.Unindent();
        builder.AppendLine("});");
    }
}
