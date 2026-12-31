using System.Collections.Generic;

namespace HeroParser.Generators;

/// <summary>
/// Emits compile-time <c>[Validate]</c> enforcement code for generated HTB binders.
/// </summary>
internal readonly struct HtbValidationEmitter
{
    internal static bool HasAnyValidation(HtbMemberDescriptor member)
        => member.Validation.NotNull
        || (member.Validation.NotEmpty && IsString(member))
        || ((member.Validation.MinLength > 0 || member.Validation.MaxLength > 0) && HasLength(member))
        || (member.Validation.HasRange && ParsedValidationRules.IsNumericType(member.BaseTypeName))
        || (member.Validation.Pattern != null && IsString(member));

    internal void EmitValidateRecordMethod(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<HtbMemberDescriptor> readMembers)
    {
        builder.AppendLine($"public void ValidateRecord({fullyQualifiedName} instance)");
        builder.AppendLine("{");
        builder.Indent();
        foreach (var member in readMembers)
        {
            if (!member.HasGetter || !HasAnyValidation(member))
                continue;

            builder.AppendLine($"if (_{member.MemberName}Index >= 0)");
            builder.AppendLine("{");
            builder.Indent();

            if (member.Validation.NotNull && (member.IsNullable || member.IsReferenceType))
            {
                if (member.IsNullable && !member.IsReferenceType)
                    builder.AppendLine($"if (!instance.{member.MemberName}.HasValue)");
                else
                    builder.AppendLine($"if (instance.{member.MemberName} == null)");

                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, \"Property '{member.MemberName}' violated validation constraint: value cannot be null.\");");
                builder.Unindent();
                builder.AppendLine("}");
            }

            if (member.IsNullable && !member.IsReferenceType && member.Validation.HasRange && ParsedValidationRules.IsNumericType(member.BaseTypeName))
            {
                builder.AppendLine($"if (instance.{member.MemberName}.HasValue)");
                builder.AppendLine("{");
                builder.Indent();
                EmitValidationChecks(builder, member);
                builder.Unindent();
                builder.AppendLine("}");
            }
            else
            {
                EmitValidationChecks(builder, member);
            }

            builder.Unindent();
            builder.AppendLine("}");
        }
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    internal void EmitValidationChecks(SourceBuilder builder, HtbMemberDescriptor member)
    {
        // 1. NotNull validation (already handled for null reads in BindField/BindFieldAsync before calling this helper)

        // 2. NotEmpty validation
        if (member.Validation.NotEmpty && IsString(member))
        {
            builder.AppendLine($"if (instance.{member.MemberName} is string s && string.IsNullOrWhiteSpace(s))");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, \"Property '{member.MemberName}' violated validation constraint: value cannot be empty.\");");
            builder.Unindent();
            builder.AppendLine("}");
        }

        // 3. MinLength validation
        if (member.Validation.MinLength > 0 && HasLength(member))
        {
            builder.AppendLine($"if (instance.{member.MemberName} is {{ }} sMin && sMin.Length < {member.Validation.MinLength})");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, \"Property '{member.MemberName}' violated validation constraint: length must be at least {member.Validation.MinLength}.\");");
            builder.Unindent();
            builder.AppendLine("}");
        }

        // 4. MaxLength validation
        if (member.Validation.MaxLength > 0 && HasLength(member))
        {
            builder.AppendLine($"if (instance.{member.MemberName} is {{ }} sMax && sMax.Length > {member.Validation.MaxLength})");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, \"Property '{member.MemberName}' violated validation constraint: length cannot exceed {member.Validation.MaxLength}.\");");
            builder.Unindent();
            builder.AppendLine("}");
        }

        // 5 & 6. Range validation
        if (member.Validation.HasRange && ParsedValidationRules.IsNumericType(member.BaseTypeName))
        {
            var valueExpr = member.IsNullable && !member.IsReferenceType
                ? $"instance.{member.MemberName}!.Value"
                : $"instance.{member.MemberName}";
            if (member.Validation.HasRangeMin)
            {
                string minCondition = member.Validation.FormatRangeMinViolationCondition(valueExpr, member.BaseTypeName);
                if (minCondition == "true")
                {
                    builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, global::System.FormattableString.Invariant($\"Property '{member.MemberName}' violated validation constraint: value {{{valueExpr}}} must be at least {member.Validation.FormatRangeMinInvariant()}.\"));");
                    return;
                }
                if (minCondition != "false")
                {
                    builder.AppendLine($"if ({minCondition})");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, global::System.FormattableString.Invariant($\"Property '{member.MemberName}' violated validation constraint: value {{{valueExpr}}} must be at least {member.Validation.FormatRangeMinInvariant()}.\"));");
                    builder.Unindent();
                    builder.AppendLine("}");
                }
            }
            if (member.Validation.HasRangeMax)
            {
                string maxCondition = member.Validation.FormatRangeMaxViolationCondition(valueExpr, member.BaseTypeName);
                if (maxCondition == "true")
                {
                    builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, global::System.FormattableString.Invariant($\"Property '{member.MemberName}' violated validation constraint: value {{{valueExpr}}} cannot exceed {member.Validation.FormatRangeMaxInvariant()}.\"));");
                    return;
                }
                if (maxCondition != "false")
                {
                    builder.AppendLine($"if ({maxCondition})");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, global::System.FormattableString.Invariant($\"Property '{member.MemberName}' violated validation constraint: value {{{valueExpr}}} cannot exceed {member.Validation.FormatRangeMaxInvariant()}.\"));");
                    builder.Unindent();
                    builder.AppendLine("}");
                }
            }
        }

        // 7. Pattern validation
        if (member.Validation.Pattern != null && IsString(member))
        {
            builder.AppendLine($"if (instance.{member.MemberName} is string sPat && !_pattern_{member.MemberName}.IsMatch(sPat))");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"throw new global::HeroParser.Htbs.HtbException(global::HeroParser.Htbs.HtbErrorCode.DeserializationError, \"Property '{member.MemberName}' violated validation constraint: value must match pattern '{new CSharpStringLiteral(member.Validation.Pattern).Escaped}'.\");");
            builder.Unindent();
            builder.AppendLine("}");
        }
    }

    // A type pattern that can never match does not compile, so text rules are emitted only for strings.
    private static bool IsString(HtbMemberDescriptor member)
        => HtbSerializationEmitter.ResolveDataType(member.BaseTypeName) == HtbGeneratorDataType.String;

    private static bool HasLength(HtbMemberDescriptor member)
        => HtbSerializationEmitter.ResolveDataType(member.BaseTypeName)
            is HtbGeneratorDataType.String or HtbGeneratorDataType.FloatArray;
}
