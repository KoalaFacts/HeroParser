using HeroParser.Generators;
using Xunit;

namespace HeroParser.Generators.Tests;

[Trait("Category", "Unit")]
public class FixedWidthGeneratorEmittersTests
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

    private static FixedWidthMemberDescriptor CreateMember(
        string memberName = "Code",
        int start = 0,
        int length = 6,
        string baseTypeName = "int",
        string typeName = "int",
        bool isNullable = false,
        bool isReferenceType = false,
        ParsedValidationRules? rules = null)
        => new(
            MemberName: memberName,
            Start: start,
            Length: length,
            PadChar: ' ',
            Alignment: "Left",
            TypeName: typeName,
            TypeofTypeName: typeName,
            Format: null,
            WriteFormat: null,
            SetterFactory: "(obj, val) => obj." + memberName + " = val",
            GetterFactory: "obj => obj." + memberName,
            BaseTypeName: baseTypeName,
            IsNullable: isNullable,
            IsEnum: false,
            IsReferenceType: isReferenceType,
            UnderlyingTypeName: baseTypeName,
            IsSpanParsable: false,
            IsUtf8SpanParsable: false,
            IsSpanFormattable: false,
            IsFormattable: false,
            Validation: rules ?? emptyRules);

    [Fact]
    public void DescriptorHelpers_MapAlignmentsAndBuiltInTypes()
    {
        Assert.Equal("Left", FixedWidthGeneratorTypes.GetAlignmentName(0));
        Assert.Equal("Right", FixedWidthGeneratorTypes.GetAlignmentName(1));
        Assert.Equal("Center", FixedWidthGeneratorTypes.GetAlignmentName(2));
        Assert.Equal("None", FixedWidthGeneratorTypes.GetAlignmentName(3));
        Assert.Equal("Left", FixedWidthGeneratorTypes.GetAlignmentName(99));

        Assert.True(FixedWidthGeneratorTypes.IsBuiltInFixedWidthType(CreateMember(baseTypeName: "System.Int128")));
        Assert.False(FixedWidthGeneratorTypes.IsBuiltInFixedWidthType(CreateMember(baseTypeName: "global::Custom.Id")));
    }

    [Fact]
    public void CharAndByteParsingEmitters_EmitExpectedParsingStatements()
    {
        var member = CreateMember("Count", 0, 5, "int", "int");

        var charBuilder = new SourceBuilder(256);
        FixedWidthCharParsingEmitter.EmitInlineParsingLogic(charBuilder, member);
        Assert.Contains("FixedWidthUtf8BindingHelper.TryParseNumber(span, NumberStyles.Integer, cultureLocal", charBuilder.ToString());

        var byteBuilder = new SourceBuilder(256);
        FixedWidthByteParsingEmitter.EmitByteInlineParsingLogic(byteBuilder, member);
        Assert.Contains("FixedWidthUtf8BindingHelper.TryParseInt32(utf8, cultureLocal", byteBuilder.ToString());
    }

    [Fact]
    public void BinderAndWriterEmitters_EmitDescriptorBindersAndWriterClass()
    {
        var members = new[]
        {
            CreateMember("Id", 0, 4, "int", "int"),
            CreateMember("Label", 6, 10, "string", "string", isReferenceType: true)
        };

        var descriptorBuilder = new SourceBuilder(1024);
        FixedWidthCharBinderEmitter.EmitDescriptorClass(descriptorBuilder, "global::Sample.Row", "Sample_Row", members);
        FixedWidthCharBinderEmitter.EmitGeneratedBinderClass(descriptorBuilder, "global::Sample.Row", "Sample_Row", members);
        FixedWidthByteBinderEmitter.EmitGeneratedByteBinderClass(descriptorBuilder, "global::Sample.Row", "Sample_Row", members);

        string binderCode = descriptorBuilder.ToString();
        Assert.Contains("internal static class FixedWidthDescriptor_Sample_Row", binderCode);
        Assert.Contains("internal sealed class FixedWidthInlineCharSourceBinder_Sample_Row", binderCode);
        Assert.Contains("internal sealed class FixedWidthInlineByteSourceBinder_Sample_Row", binderCode);

        var writerBuilder = new SourceBuilder(1024);
        FixedWidthWriterEmitter.EmitInlineSourceWriterClass(writerBuilder, "global::Sample.Row", "Sample_Row", members, isValueType: false);
        string writerCode = writerBuilder.ToString();
        Assert.Contains("internal sealed class FixedWidthInlineSourceWriter_Sample_Row", writerCode);
        Assert.Contains("ReadOnlySpan<char>.Empty, 2,", writerCode);
    }
}
