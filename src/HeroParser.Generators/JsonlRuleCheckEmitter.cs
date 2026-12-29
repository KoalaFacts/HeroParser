using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>
/// Emits a check that says whether a record passes its <c>[Validate]</c> rules, without creating anything. A record that
/// fails goes to the runtime validator, which reports the errors, so the check may be stricter than it but never laxer.
/// </summary>
internal readonly struct JsonlRuleCheckEmitter
{
    /// <summary>Whether the check covers every rule that the runtime validator applies to these members.</summary>
    internal static bool CoversAllRules(IReadOnlyList<JsonlMemberDescriptor> members)
        => members.All(m => !m.Validation.HasAnyRule || Covers(m));

    internal static int CountRules(IReadOnlyList<JsonlMemberDescriptor> members)
        => members.Count(m => m.Validation.HasAnyRule);

    /// <summary>Emits the property that tells the runtime how many members have rules checked by generated code.</summary>
    internal static void EmitCheckedRuleCount(SourceBuilder builder, IReadOnlyList<JsonlMemberDescriptor> members)
        => builder.AppendLine($"public int CheckedRuleCount => {(CoversAllRules(members) ? CountRules(members) : -1)};");

    internal static void EmitMethod(
        SourceBuilder builder, string modifiers, string recordType, IReadOnlyList<JsonlMemberDescriptor> members)
    {
        var conditions = members.Where(m => m.Validation.HasAnyRule).SelectMany(GetConditions).ToArray();
        if (conditions.Length == 0 || !CoversAllRules(members))
        {
            builder.AppendLine($"{modifiers} bool PassesRules({recordType} record) => {(CoversAllRules(members) ? "true" : "false")};");
            return;
        }

        builder.AppendLine($"{modifiers} bool PassesRules({recordType} record)");
        builder.AppendLine("{");
        builder.Indent();
        foreach (string condition in conditions)
        {
            builder.AppendLine($"if (!({condition}))");
            builder.AppendLine("    return false;");
        }
        builder.AppendLine("return true;");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static bool Covers(JsonlMemberDescriptor member)
    {
        ParsedValidationRules rules = member.Validation;
        if (!member.HasGetter || member.IsEnum || rules.Pattern is not null)
            return false;
        if (JsonlValidationEmitter.IsLengthMember(member))
            return !rules.HasRange;
        return rules.MinLength < 0 && rules.MaxLength < 0
            && (ParsedValidationRules.IsNumericType(member.BaseTypeName)
                || (member.BaseTypeName is "bool" or "System.Boolean" && !rules.HasRange));
    }

    private static IEnumerable<string> GetConditions(JsonlMemberDescriptor member)
    {
        ParsedValidationRules rules = member.Validation;
        string value = $"record.{member.MemberName}";
        if (JsonlValidationEmitter.IsLengthMember(member))
        {
            if (JsonlValidationEmitter.IsStringMember(member))
            {
                if (rules.NotNull)
                    yield return $"!string.IsNullOrWhiteSpace({value})";
                else if (rules.NotEmpty)
                    yield return $"{value} is null || !string.IsNullOrWhiteSpace({value})";
            }
            else if (rules.NotNull)
            {
                yield return $"{value} is not null";
            }
            if (rules.MaxLength >= 0)
                yield return $"{value} is null || {value}.Length <= {rules.MaxLength}";
            if (rules.MinLength >= 0)
                yield return $"{value} is null || {value}.Length >= {rules.MinLength}";
            yield break;
        }

        if (rules.NotNull && member.IsNullable)
            yield return $"{value} is not null";
        if (!rules.HasRange)
            yield break;
        string number = member.IsNullable ? $"{value}.GetValueOrDefault()" : value;
        if (rules.BuildRangeViolationCondition(number, member.BaseTypeName) is { } violation)
            yield return member.IsNullable ? $"{value} is null || !({violation})" : $"!({violation})";
    }
}
