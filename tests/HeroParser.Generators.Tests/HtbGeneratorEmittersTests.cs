using HeroParser.Generators;
using Xunit;

namespace HeroParser.Generators.Tests;

[Trait("Category", "Unit")]
public class HtbGeneratorEmittersTests
{
    private static readonly ParsedValidationRules noValidation = new(
        NotNull: false,
        NotEmpty: false,
        MaxLength: -1,
        MinLength: -1,
        RangeMin: double.NaN,
        RangeMax: double.NaN,
        Pattern: null,
        PatternTimeoutMs: 1000);

    private static HtbMemberDescriptor CreateMember(
        string name,
        string baseTypeName,
        bool isNullable = false,
        bool isReferenceType = false,
        ParsedValidationRules? validation = null)
        => new(
            MemberName: name,
            HeaderName: name,
            AttributeIndex: null,
            TypeName: baseTypeName,
            TypeOfTypeName: baseTypeName,
            BaseTypeName: baseTypeName,
            IsNullable: isNullable,
            IsReferenceType: isReferenceType,
            HasSetter: true,
            HasGetter: true,
            Validation: validation ?? noValidation);

    [Theory]
    [InlineData("int", "Int32")]
    [InlineData("System.DateTimeOffset", "DateTimeOffset")]
    [InlineData("System.Half", "Half")]
    [InlineData("System.Int128", "Int128")]
    [InlineData("System.Numerics.BigInteger", "BigInteger")]
    [InlineData("System.Uri", "Uri")]
    [InlineData("byte[]", "ByteArray")]
    [InlineData("float[]", "FloatArray")]
    [InlineData("System.Collections.Generic.List<int>", "Unknown")]
    public void SerializationEmitter_MapsKnownTypesCorrectly(string baseTypeName, string expectedName)
    {
        var expectedType = System.Enum.Parse<HtbGeneratorDataType>(expectedName);
        Assert.Equal(expectedType, HtbSerializationEmitter.ResolveDataType(baseTypeName));
        Assert.Equal(expectedName, HtbSerializationEmitter.GetHtbDataTypeName(baseTypeName));
    }

    [Fact]
    public void SerializationEmitter_EmitsSyncAndAsyncReadAndWriteCalls()
    {
        var emitter = default(HtbSerializationEmitter);
        var builder = new SourceBuilder(1024);

        emitter.EmitReadCall(builder, CreateMember("Count", "int"), isAsync: false);
        emitter.EmitReadCall(builder, CreateMember("Amount", "System.Half", isNullable: true), isAsync: true);
        emitter.EmitReadCall(builder, CreateMember("Payload", "byte[]", isReferenceType: true), isAsync: false);
        emitter.EmitWriteCall(builder, CreateMember("Amount", "System.Half", isNullable: true), "value0.Value");
        emitter.EmitWriteCall(builder, CreateMember("Payload", "byte[]", isReferenceType: true), "value1");

        string generated = builder.ToString();
        Assert.Contains("instance.Count = reader.ReadInt32();", generated, StringComparison.Ordinal);
        Assert.Contains("instance.Amount = await reader.ReadHalfAsync();", generated, StringComparison.Ordinal);
        Assert.Contains("instance.Payload = reader.ReadByteArray();", generated, StringComparison.Ordinal);
        Assert.Contains("writer.WriteHalf(value0.Value);", generated, StringComparison.Ordinal);
        Assert.Contains("writer.WriteByteArray(value1);", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidationEmitter_EmitsRulesForNullableRangeAndStringConstraints()
    {
        var emitter = default(HtbValidationEmitter);
        var strValidation = new ParsedValidationRules(
            NotNull: true,
            NotEmpty: true,
            MaxLength: 20,
            MinLength: 2,
            RangeMin: double.NaN,
            RangeMax: double.NaN,
            Pattern: "^[a-z]+$",
            PatternTimeoutMs: 500);
        var numValidation = new ParsedValidationRules(
            NotNull: true,
            NotEmpty: false,
            MaxLength: -1,
            MinLength: -1,
            RangeMin: 1,
            RangeMax: 100,
            Pattern: null,
            PatternTimeoutMs: 1000);

        var strMember = CreateMember("Code", "string", isReferenceType: true, validation: strValidation);
        var numMember = CreateMember("Score", "int", isNullable: true, validation: numValidation);
        var plainMember = CreateMember("Plain", "int");

        Assert.True(HtbValidationEmitter.HasAnyValidation(strMember));
        Assert.True(HtbValidationEmitter.HasAnyValidation(numMember));
        Assert.False(HtbValidationEmitter.HasAnyValidation(plainMember));

        var builder = new SourceBuilder(2048);
        emitter.EmitValidateRecordMethod(builder, "global::Demo.Record", [strMember, numMember, plainMember]);
        string generated = builder.ToString();

        Assert.Contains("public void ValidateRecord(global::Demo.Record instance)", generated, StringComparison.Ordinal);
        Assert.Contains("if (instance.Code == null)", generated, StringComparison.Ordinal);
        Assert.Contains("string.IsNullOrWhiteSpace(s)", generated, StringComparison.Ordinal);
        Assert.Contains("sMin.Length < 2", generated, StringComparison.Ordinal);
        Assert.Contains("sMax.Length > 20", generated, StringComparison.Ordinal);
        Assert.Contains("_pattern_Code.IsMatch(sPat)", generated, StringComparison.Ordinal);
        Assert.Contains("if (!instance.Score.HasValue)", generated, StringComparison.Ordinal);
        Assert.Contains("if (instance.Score.HasValue)", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("_PlainIndex", generated, StringComparison.Ordinal);
    }
}
