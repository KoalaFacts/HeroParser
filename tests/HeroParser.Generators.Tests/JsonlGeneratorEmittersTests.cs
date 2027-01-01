using HeroParser.Generators;
using Xunit;

namespace HeroParser.Generators.Tests;

[Trait("Category", "Unit")]
public class JsonlGeneratorEmittersTests
{
    private static readonly ParsedValidationRules emptyRules = new(
        NotNull: false,
        NotEmpty: false,
        MaxLength: -1,
        MinLength: -1,
        RangeMin: double.NaN,
        RangeMax: double.NaN,
        Pattern: null,
        PatternTimeoutMs: 1000);

    private static JsonlMemberDescriptor CreateMember(
        string memberName = "Id",
        string baseTypeName = "int",
        string typeName = "int",
        bool isNullable = false,
        bool isReferenceType = false,
        string? customJsonName = null,
        string? headerName = null,
        ParsedValidationRules? rules = null)
        => new(
            MemberName: memberName,
            HeaderName: headerName,
            TypeName: typeName,
            TypeOfTypeName: typeName,
            BaseTypeName: baseTypeName,
            IsNullable: isNullable,
            IsEnum: false,
            EnumUnderlyingReaderMethod: null,
            IsReferenceType: isReferenceType,
            UnderlyingTypeName: baseTypeName,
            IsSpanParsable: false,
            IsUtf8SpanParsable: false,
            CustomJsonName: customJsonName,
            HasSetter: true,
            HasGetter: true,
            ParseFormat: null,
            Validation: rules ?? emptyRules);

    [Fact]
    public void PropertyParsingEmitter_GeneratesExpectedPrimitiveAndExtendedStatements()
    {
        var intBuilder = new SourceBuilder(256);
        JsonlPropertyParsingEmitter.EmitPropertyParsing(intBuilder, CreateMember(), useLocalForValidation: false);
        Assert.Contains("record.Id = reader.GetInt32();", intBuilder.ToString());

        var floatArrayBuilder = new SourceBuilder(512);
        JsonlSpecializedTypeParsingEmitter.EmitFloatArrayPropertyParsing(floatArrayBuilder, "record.Embedding", handlesNullUpfront: true);
        Assert.Contains("ArrayPool<float>.Shared", floatArrayBuilder.ToString());

        var i128Builder = new SourceBuilder(512);
        JsonlSpecializedTypeParsingEmitter.EmitExtendedNumericPropertyParsing(i128Builder, "record.BigId", "System.Int128");
        Assert.Contains("global::System.Int128.TryParse", i128Builder.ToString());
    }

    [Fact]
    public void ValidationEmitter_GeneratesValidatorClassAndMethod()
    {
        var rules = emptyRules with { NotNull = true, MinLength = 2 };
        var member = CreateMember("Title", "string", "string", isReferenceType: true, rules: rules);
        var descriptor = new JsonlTypeDescriptor(
            "global::Sample.Item",
            "Sample_Item",
            IsValueType: false,
            CanGenerateBinder: true,
            CanRegisterValidator: true,
            CanGenerateWriter: true,
            Members: [member],
            Diagnostics: []);

        Assert.True(JsonlValidationEmitter.HasAnyValidation(member));

        var builder = new SourceBuilder(1024);
        JsonlValidationEmitter.EmitRecordValidatorClass(builder, descriptor, [member]);
        string code = builder.ToString();
        Assert.Contains("internal sealed class JsonlRecordValidator_Sample_Item", code);
        Assert.Contains("\"NotNull\"", code);
        Assert.Contains("\"MinLength\"", code);
    }

    [Fact]
    public void BinderCodeEmitter_ResolvesKeyCandidatesWithoutCollision()
    {
        var members = new[]
        {
            CreateMember("UserId", headerName: "user_id"),
            CreateMember("userId", customJsonName: "userId")
        };

        var keys = JsonlBinderCodeEmitter.ResolveKeyCandidates(members, members);

        Assert.Equal(["UserId", "userid", "user_id"], keys[0]);
        Assert.Equal(["userId"], keys[1]);
        Assert.True(JsonlGeneratorTypes.NeedsCharDecodeHelper([CreateMember("When", "System.DateOnly", "System.DateOnly")]));
    }
}
