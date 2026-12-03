using HeroParser.Generators;
using Xunit;

namespace HeroParser.Generators.Tests;

[Trait("Category", "Unit")]
public sealed class SpanValidationCodeEmitterTests
{
    private static SpanValidationEmitSpec CreateSpec(
        ParsedValidationRules rules,
        string memberName = "Name",
        string baseTypeName = "string",
        string memberExpr = "instance.Name",
        string spanVar = "span",
        string nullOrWs = "span.IsEmpty || span.IsWhiteSpace()",
        string patternField = "_pattern_Name",
        string columnIndex = "_NameIndex",
        string columnName = "\"Name\"",
        string rawValue = "row[_NameIndex].ToString()")
        => new(rules, memberName, baseTypeName, memberExpr, spanVar, nullOrWs, patternField, columnIndex, columnName, rawValue);

    private static ParsedValidationRules EmptyRules()
        => new(false, false, -1, -1, double.NaN, double.NaN, null, 1000);

    [Fact]
    public void EmitChecks_NotNullIncludedVsExcluded()
    {
        var rules = EmptyRules() with { NotNull = true };
        var emitter = new SpanValidationCodeEmitter(CreateSpec(rules));

        var withNotNull = new SourceBuilder();
        emitter.EmitChecks(withNotNull, excludeNotNull: false);
        Assert.Contains("if (span.IsEmpty || span.IsWhiteSpace())", withNotNull.ToString());
        Assert.Contains("Rule = \"NotNull\"", withNotNull.ToString());

        var withoutNotNull = new SourceBuilder();
        emitter.EmitChecks(withoutNotNull, excludeNotNull: true);
        Assert.Equal("", withoutNotNull.ToString());
    }

    [Fact]
    public void EmitChecks_StringRules_UsesMemberExprAndEscapesMessage()
    {
        var rules = EmptyRules() with
        {
            NotEmpty = true,
            MinLength = 2,
            MaxLength = 10,
            Pattern = @"^[A-Z]+\d+$"
        };
        var emitter = new SpanValidationCodeEmitter(CreateSpec(
            rules,
            memberName: "Code",
            memberExpr: "_val_Code",
            spanVar: "utf8",
            nullOrWs: "IsAllAsciiWhiteSpace(utf8)",
            patternField: "_byte_pattern_Code",
            columnIndex: "4",
            columnName: "null",
            rawValue: "FixedWidthUtf8BindingHelper.Decode(utf8)"));

        var builder = new SourceBuilder();
        emitter.EmitChecks(builder);
        var code = builder.ToString();

        Assert.Contains("if (!utf8.IsEmpty && string.IsNullOrWhiteSpace(_val_Code))", code);
        Assert.Contains("if (_val_Code != null && _val_Code.Length > 10)", code);
        Assert.Contains("if (_val_Code != null && _val_Code.Length < 2)", code);
        Assert.Contains("if (_val_Code != null && !_byte_pattern_Code.IsMatch(_val_Code))", code);
        Assert.Contains("ColumnIndex = 4,", code);
        Assert.Contains("ColumnName = null,", code);
        Assert.Contains("RawValue = FixedWidthUtf8BindingHelper.Decode(utf8)", code);
    }

    [Fact]
    public void EmitChecks_Range_HandlesConditionalAlwaysTrueAndUnreachable()
    {
        var bounded = new SpanValidationCodeEmitter(CreateSpec(
            EmptyRules() with { RangeMin = 1, RangeMax = 100 },
            memberName: "Age",
            baseTypeName: "int",
            memberExpr: "instance.Age"));
        var boundedCode = new SourceBuilder();
        bounded.EmitChecks(boundedCode);
        Assert.Contains("if (!span.IsEmpty && (instance.Age < 1 || instance.Age > 100))", boundedCode.ToString());
        Assert.Contains("Message = \"Value must be between 1 and 100\"", boundedCode.ToString());

        var alwaysViolated = new SpanValidationCodeEmitter(CreateSpec(
            EmptyRules() with { RangeMin = 300 },
            memberName: "FlagByte",
            baseTypeName: "byte",
            memberExpr: "instance.FlagByte"));
        var alwaysCode = new SourceBuilder();
        alwaysViolated.EmitChecks(alwaysCode);
        Assert.Contains("if (!span.IsEmpty)\n", alwaysCode.ToString().Replace("\r\n", "\n"));
        Assert.Contains("Message = \"Value must be >= 300\"", alwaysCode.ToString());

        var unreachable = new SpanValidationCodeEmitter(CreateSpec(
            EmptyRules() with { RangeMin = -5, RangeMax = 300 },
            memberName: "FlagByte",
            baseTypeName: "byte",
            memberExpr: "instance.FlagByte"));
        var unreachableCode = new SourceBuilder();
        unreachable.EmitChecks(unreachableCode);
        Assert.Equal("", unreachableCode.ToString());
    }

    [Fact]
    public void EmitAddError_EmitsExpectedValidationErrorObjectInitializer()
    {
        var emitter = new SpanValidationCodeEmitter(CreateSpec(EmptyRules()));
        var builder = new SourceBuilder();

        emitter.EmitAddError(builder, "NotEmpty", "Line \"1\"\nInvalid");
        var code = builder.ToString();

        Assert.Contains("errors?.Add(new global::HeroParser.Validation.ValidationError", code);
        Assert.Contains("PropertyName = \"Name\",", code);
        Assert.Contains("Rule = \"NotEmpty\",", code);
        Assert.Contains("Message = \"Line \\\"1\\\"\\nInvalid\",", code);
    }
}
