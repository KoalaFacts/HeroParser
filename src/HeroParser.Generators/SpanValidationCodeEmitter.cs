namespace HeroParser.Generators;

/// <summary>
/// Parameters describing how a single record member validates its parsed value and reports errors.
/// </summary>
internal readonly record struct SpanValidationEmitSpec(
    ParsedValidationRules Validation,
    string MemberName,
    string BaseTypeName,
    string MemberExpr,
    string SpanVar,
    string NullOrWhiteSpaceCheck,
    string PatternFieldName,
    string ColumnIndexExpr,
    string ColumnNameExpr,
    string RawValueExpr);

/// <summary>
/// Emits declarative <c>[Validate]</c> checks and <c>ValidationError</c> construction blocks
/// for span-based (CSV and fixed-width) generated binders.
/// </summary>
internal sealed class SpanValidationCodeEmitter(SpanValidationEmitSpec spec)
{
    internal void EmitChecks(SourceBuilder builder, bool excludeNotNull = false)
    {
        if (spec.Validation.NotNull && !excludeNotNull)
        {
            EmitFailedCheck(builder, spec.NullOrWhiteSpaceCheck, "NotNull", "Value is required");
        }

        if (spec.Validation.NotEmpty)
        {
            EmitFailedCheck(
                builder,
                $"!{spec.SpanVar}.IsEmpty && string.IsNullOrWhiteSpace({spec.MemberExpr})",
                "NotEmpty",
                "Value must not be empty or whitespace");
        }

        if (spec.Validation.MaxLength >= 0)
        {
            EmitFailedCheck(
                builder,
                $"{spec.MemberExpr} != null && {spec.MemberExpr}.Length > {spec.Validation.MaxLength}",
                "MaxLength",
                $"Value exceeds maximum length of {spec.Validation.MaxLength}");
        }

        if (spec.Validation.MinLength >= 0)
        {
            EmitFailedCheck(
                builder,
                $"{spec.MemberExpr} != null && {spec.MemberExpr}.Length < {spec.Validation.MinLength}",
                "MinLength",
                $"Value is shorter than minimum length of {spec.Validation.MinLength}");
        }

        if (spec.Validation.HasRange
            && spec.Validation.BuildRangeViolationCondition(spec.MemberExpr, spec.BaseTypeName) is { } rangeCondition)
        {
            var condition = rangeCondition == "true"
                ? $"!{spec.SpanVar}.IsEmpty"
                : $"!{spec.SpanVar}.IsEmpty && ({rangeCondition})";
            EmitFailedCheck(builder, condition, "Range", spec.Validation.FormatRangeMessage());
        }

        if (spec.Validation.Pattern != null)
        {
            EmitFailedCheck(
                builder,
                $"{spec.MemberExpr} != null && !{spec.PatternFieldName}.IsMatch({spec.MemberExpr})",
                "Pattern",
                "Value does not match pattern");
        }
    }

    internal void EmitAddError(SourceBuilder builder, string rule, string message)
    {
        builder.AppendLine("errors?.Add(new global::HeroParser.Validation.ValidationError");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("RowNumber = rowNumber,");
        builder.AppendLine($"ColumnIndex = {spec.ColumnIndexExpr},");
        builder.AppendLine($"ColumnName = {spec.ColumnNameExpr},");
        builder.AppendLine($"PropertyName = \"{spec.MemberName}\",");
        builder.AppendLine($"Rule = \"{rule}\",");
        builder.AppendLine($"Message = \"{new CSharpStringLiteral(message).Escaped}\",");
        builder.AppendLine($"RawValue = {spec.RawValueExpr}");
        builder.Unindent();
        builder.AppendLine("});");
    }

    private void EmitFailedCheck(SourceBuilder builder, string condition, string rule, string message)
    {
        builder.AppendLine($"if ({condition})");
        builder.AppendLine("{");
        builder.Indent();
        EmitAddError(builder, rule, message);
        builder.AppendLine("valid = false;");
        builder.Unindent();
        builder.AppendLine("}");
    }
}
