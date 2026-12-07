using System.Collections.Generic;

namespace HeroParser.Generators;

/// <summary>
/// Emits generated record validation methods and standalone validator classes for JSONL types.
/// </summary>
internal readonly struct JsonlValidationEmitter
{
    internal static bool HasAnyValidation(JsonlMemberDescriptor member)
        => member.Validation.NotNull
            || (member.Validation.NotEmpty && IsStringMember(member))
            || ((member.Validation.MaxLength >= 0 || member.Validation.MinLength >= 0) && IsLengthMember(member))
            || (member.Validation.HasRange && ParsedValidationRules.IsNumericType(member.BaseTypeName))
            || (member.Validation.Pattern != null && IsStringMember(member));

    internal static bool HasAnyValidation(IReadOnlyList<JsonlMemberDescriptor> members)
    {
        foreach (var m in members)
        {
            if (HasAnyValidation(m))
                return true;
        }
        return false;
    }

    internal static bool RequiresValueTypePresenceFlag(JsonlMemberDescriptor member)
        => member.Validation.NotNull && !member.IsNullable && !member.IsReferenceType;

    internal static List<JsonlMemberDescriptor> GetInaccessibleGetterValidatedMembers(IReadOnlyList<JsonlMemberDescriptor> members)
    {
        var list = new List<JsonlMemberDescriptor>();
        foreach (var m in members)
        {
            if (!m.HasGetter && HasAnyValidation(m))
                list.Add(m);
        }
        return list;
    }

    internal static List<JsonlMemberDescriptor> GetValueTypePresenceMembers(IReadOnlyList<JsonlMemberDescriptor> members)
    {
        var list = new List<JsonlMemberDescriptor>();
        foreach (var m in members)
        {
            if (RequiresValueTypePresenceFlag(m))
                list.Add(m);
        }
        return list;
    }

    internal static bool IsStringMember(JsonlMemberDescriptor member)
        => member.BaseTypeName is "string" or "System.String";

    internal static bool IsLengthMember(JsonlMemberDescriptor member)
        => IsStringMember(member) || member.BaseTypeName is "float[]" or "System.Single[]";

    internal static void EmitValidateMethod(
        SourceBuilder builder,
        JsonlTypeDescriptor descriptor,
        IReadOnlyList<JsonlMemberDescriptor> members,
        IReadOnlyList<JsonlMemberDescriptor> valueTypePresenceFlags,
        IReadOnlyList<JsonlMemberDescriptor> inaccessibleGetterValidatedMembers)
    {
        builder.AppendLine();
        var paramList = new List<string> { $"{descriptor.FullyQualifiedName} record" };
        foreach (var m in valueTypePresenceFlags)
            paramList.Add($"bool has_{m.MemberName}");
        foreach (var m in inaccessibleGetterValidatedMembers)
            paramList.Add($"{m.TypeName} _val_{m.MemberName}");
        builder.AppendLine($"private static void ValidateRecord({string.Join(", ", paramList)})");
        builder.AppendLine("{");
        builder.Indent();
        EmitValidationBody(builder, members, hasPresenceFlags: true, useLocalForInaccessibleGetters: true, rowNumberExpr: "0");
        builder.Unindent();
        builder.AppendLine("}");
    }

    internal static void EmitRecordValidatorClass(
        SourceBuilder builder,
        JsonlTypeDescriptor descriptor,
        IReadOnlyList<JsonlMemberDescriptor> validatorMembers)
    {
        builder.AppendLine();
        builder.AppendLine($"internal sealed class JsonlRecordValidator_{descriptor.SafeClassName} : global::HeroParser.JsonLines.Reading.Binders.IJsonlRecordValidator<{descriptor.FullyQualifiedName}>");
        builder.AppendLine("{");
        builder.Indent();

        foreach (var member in validatorMembers)
        {
            if (member.Validation.Pattern != null && IsStringMember(member))
            {
                var escapedPattern = new CSharpStringLiteral(member.Validation.Pattern).Escaped;
                builder.AppendLine($"private static readonly global::System.Text.RegularExpressions.Regex _pattern_{member.MemberName} = new(\"{escapedPattern}\", global::System.Text.RegularExpressions.RegexOptions.None, global::System.TimeSpan.FromMilliseconds({member.Validation.PatternTimeoutMs}));");
            }
        }

        builder.AppendLine($"internal static global::HeroParser.JsonLines.Reading.Binders.IJsonlRecordValidator<{descriptor.FullyQualifiedName}> Instance {{ get; }} = new JsonlRecordValidator_{descriptor.SafeClassName}();");
        builder.AppendLine();
        builder.AppendLine($"public void Validate({descriptor.FullyQualifiedName} record, int rowNumber = 0)");
        builder.AppendLine("{");
        builder.Indent();
        if (!descriptor.IsValueType)
        {
            builder.AppendLine("if (record is null)");
            builder.AppendLine("    return;");
            builder.AppendLine();
        }
        EmitValidationBody(builder, validatorMembers, hasPresenceFlags: false, useLocalForInaccessibleGetters: false, rowNumberExpr: "rowNumber");
        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static void EmitValidationBody(
        SourceBuilder builder,
        IReadOnlyList<JsonlMemberDescriptor> members,
        bool hasPresenceFlags,
        bool useLocalForInaccessibleGetters,
        string rowNumberExpr)
    {
        builder.AppendLine("global::System.Collections.Generic.List<global::HeroParser.Validation.ValidationError>? errors = null;");

        foreach (var member in members)
        {
            if (!HasAnyValidation(member))
                continue;

            var colName = member.CustomJsonName ?? member.HeaderName ?? member.MemberName;
            string memberExpr = (!member.HasGetter && useLocalForInaccessibleGetters)
                ? $"_val_{member.MemberName}"
                : $"record.{member.MemberName}";

            if (member.Validation.NotNull)
            {
                if (IsStringMember(member))
                {
                    builder.AppendLine($"if (string.IsNullOrWhiteSpace({memberExpr}))");
                    builder.AppendLine("{");
                    builder.Indent();
                    EmitAddJsonlValidationError(builder, member.MemberName, colName, "NotNull", "Value is required", memberExpr, rowNumberExpr);
                    builder.Unindent();
                    builder.AppendLine("}");
                }
                else if (member.IsNullable || member.IsReferenceType)
                {
                    builder.AppendLine($"if ({memberExpr} is null)");
                    builder.AppendLine("{");
                    builder.Indent();
                    EmitAddJsonlValidationError(builder, member.MemberName, colName, "NotNull", "Value is required", "null", rowNumberExpr);
                    builder.Unindent();
                    builder.AppendLine("}");
                }
                else if (hasPresenceFlags)
                {
                    builder.AppendLine($"if (!has_{member.MemberName})");
                    builder.AppendLine("{");
                    builder.Indent();
                    EmitAddJsonlValidationError(builder, member.MemberName, colName, "NotNull", "Value is required", "null", rowNumberExpr);
                    builder.Unindent();
                    builder.AppendLine("}");
                }
            }

            if (member.Validation.NotEmpty && IsStringMember(member))
            {
                builder.AppendLine($"if ({memberExpr} is string strEmpty_{member.MemberName} && string.IsNullOrWhiteSpace(strEmpty_{member.MemberName}))");
                builder.AppendLine("{");
                builder.Indent();
                EmitAddJsonlValidationError(builder, member.MemberName, colName, "NotEmpty", "Value must not be empty or whitespace", $"strEmpty_{member.MemberName}", rowNumberExpr);
                builder.Unindent();
                builder.AppendLine("}");
            }

            if (member.Validation.MaxLength >= 0 && IsLengthMember(member))
            {
                builder.AppendLine($"if ({memberExpr} is not null && {memberExpr}.Length > {member.Validation.MaxLength})");
                builder.AppendLine("{");
                builder.Indent();
                var rawExpr = IsStringMember(member) ? memberExpr : "null";
                EmitAddJsonlValidationError(builder, member.MemberName, colName, "MaxLength", $"Value exceeds maximum length of {member.Validation.MaxLength}", rawExpr, rowNumberExpr);
                builder.Unindent();
                builder.AppendLine("}");
            }

            if (member.Validation.MinLength >= 0 && IsLengthMember(member))
            {
                builder.AppendLine($"if ({memberExpr} is not null && {memberExpr}.Length < {member.Validation.MinLength})");
                builder.AppendLine("{");
                builder.Indent();
                var rawExpr = IsStringMember(member) ? memberExpr : "null";
                EmitAddJsonlValidationError(builder, member.MemberName, colName, "MinLength", $"Value is shorter than minimum length of {member.Validation.MinLength}", rawExpr, rowNumberExpr);
                builder.Unindent();
                builder.AppendLine("}");
            }

            if (member.Validation.HasRange && ParsedValidationRules.IsNumericType(member.BaseTypeName))
            {
                var valueExpr = member.IsNullable ? $"val_{member.MemberName}" : memberExpr;
                if (member.Validation.BuildRangeViolationCondition(valueExpr, member.BaseTypeName) is { } rangeCondition)
                {
                    bool wrapBlock = true;
                    if (member.IsNullable)
                    {
                        builder.AppendLine(rangeCondition == "true"
                            ? $"if ({memberExpr} is {{ }} {valueExpr})"
                            : $"if ({memberExpr} is {{ }} {valueExpr} && ({rangeCondition}))");
                    }
                    else if (hasPresenceFlags && RequiresValueTypePresenceFlag(member))
                    {
                        builder.AppendLine(rangeCondition == "true"
                            ? $"if (has_{member.MemberName})"
                            : $"if (has_{member.MemberName} && ({rangeCondition}))");
                    }
                    else if (rangeCondition != "true")
                    {
                        builder.AppendLine($"if ({rangeCondition})");
                    }
                    else
                    {
                        wrapBlock = false;
                    }

                    if (wrapBlock)
                    {
                        builder.AppendLine("{");
                        builder.Indent();
                    }
                    var rangeMsg = member.Validation.FormatRangeMessage();
                    EmitAddJsonlValidationError(builder, member.MemberName, colName, "Range", rangeMsg, $"{valueExpr}.ToString(global::System.Globalization.CultureInfo.InvariantCulture)", rowNumberExpr);
                    if (wrapBlock)
                    {
                        builder.Unindent();
                        builder.AppendLine("}");
                    }
                }
            }

            if (member.Validation.Pattern != null && IsStringMember(member))
            {
                builder.AppendLine($"if ({memberExpr} is string strPat_{member.MemberName} && !_pattern_{member.MemberName}.IsMatch(strPat_{member.MemberName}))");
                builder.AppendLine("{");
                builder.Indent();
                EmitAddJsonlValidationError(builder, member.MemberName, colName, "Pattern", "Value does not match pattern", $"strPat_{member.MemberName}", rowNumberExpr);
                builder.Unindent();
                builder.AppendLine("}");
            }
        }

        builder.AppendLine("if (errors is { Count: > 0 })");
        builder.AppendLine("    throw new global::HeroParser.Validation.ValidationException(errors);");
    }

    private static void EmitAddJsonlValidationError(
        SourceBuilder builder,
        string memberName,
        string columnName,
        string rule,
        string message,
        string rawValueExpr,
        string rowNumberExpr)
    {
        builder.AppendLine("(errors ??= new global::System.Collections.Generic.List<global::HeroParser.Validation.ValidationError>()).Add(new global::HeroParser.Validation.ValidationError");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"RowNumber = {rowNumberExpr},");
        builder.AppendLine("ColumnIndex = 0,");
        builder.AppendLine($"ColumnName = \"{new CSharpStringLiteral(columnName).Escaped}\",");
        builder.AppendLine($"PropertyName = \"{memberName}\",");
        builder.AppendLine($"Rule = \"{rule}\",");
        builder.AppendLine($"Message = \"{new CSharpStringLiteral(message).Escaped}\",");
        builder.AppendLine($"RawValue = {rawValueExpr}");
        builder.Unindent();
        builder.AppendLine("});");
    }
}
