using HeroParser.Generators;
using Xunit;

namespace HeroParser.Generators.Tests;

[Trait("Category", "Unit")]
public class CsvGeneratorEmittersTests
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

    private static CsvMemberDescriptor CreateMember(
        string memberName = "Id",
        string baseTypeName = "int",
        string typeName = "int",
        string? setterFactory = "(obj, val) => obj.Id = val",
        string? getterFactory = "obj => obj.Id",
        bool isNullable = false,
        bool isReferenceType = false,
        bool isSpanFormattable = false,
        ParsedValidationRules? rules = null,
        string? format = null)
        => new(
            MemberName: memberName,
            HeaderName: memberName,
            AttributeIndex: null,
            TypeName: typeName,
            TypeofTypeName: typeName,
            Format: format,
            SetterFactory: setterFactory,
            GetterFactory: getterFactory,
            BaseTypeName: baseTypeName,
            IsNullable: isNullable,
            IsEnum: false,
            IsReferenceType: isReferenceType,
            UnderlyingTypeName: baseTypeName,
            IsSpanParsable: false,
            IsUtf8SpanParsable: false,
            IsSpanFormattable: isSpanFormattable,
            IsFormattable: false,
            IsReadOnlyMemoryChar: false,
            Validation: rules ?? emptyRules,
            WriteFormat: null,
            ExcludeIfAllEmpty: false);

    [Fact]
    public void CharAndByteParsingEmitters_GenerateExpectedScalarCalls()
    {
        var intMember = CreateMember();
        var charBuilder = new SourceBuilder(256);
        CsvCharParsingEmitter.EmitCharInlineParsingLogic(charBuilder, intMember, useLocalForValidation: false);
        Assert.Contains("column.TryParseInt32(out var parsed_Id)", charBuilder.ToString());

        var byteBuilder = new SourceBuilder(256);
        CsvByteParsingEmitter.EmitByteInlineParsingLogic(byteBuilder, intMember, useLocalForValidation: false);
        Assert.Contains("column.TryParseInt32(out var parsed_Id)", byteBuilder.ToString());

        var decimalMember = CreateMember("Amount", "decimal", "decimal");
        var decimalBuilder = new SourceBuilder(256);
        CsvByteParsingEmitter.EmitByteInlineParsingLogic(decimalBuilder, decimalMember, useLocalForValidation: false);
        Assert.Contains("column.TryParseDecimal(out var parsed_Amount, _culture)", decimalBuilder.ToString());
    }

    [Fact]
    public void BinderAndWriterEmitters_EmitExpectedClassSignatures()
    {
        var members = new[]
        {
            CreateMember("Id", "int", "int"),
            CreateMember("Name", "string", "string", "(obj, val) => obj.Name = val", "obj => obj.Name", isReferenceType: true)
        };

        var byteBinder = new SourceBuilder(1024);
        CsvByteBinderEmitter.EmitInlineByteBinderClass(byteBinder, "global::Sample.Person", "Sample_Person", members);
        string byteCode = byteBinder.ToString();
        Assert.Contains("internal sealed class CsvInlineByteSourceBinder_Sample_Person", byteCode);
        Assert.Contains("BindHeader", byteCode);

        var charBinder = new SourceBuilder(1024);
        CsvCharBinderEmitter.EmitInlineCharBinderClass(charBinder, "global::Sample.Person", "Sample_Person", members);
        string charCode = charBinder.ToString();
        Assert.Contains("internal sealed class CsvInlineCharSourceBinder_Sample_Person", charCode);

        var writer = new SourceBuilder(1024);
        CsvWriterEmitter.EmitInlineSourceWriterClass(writer, "global::Sample.Person", "Sample_Person", members, isValueType: false);
        Assert.Contains("internal sealed class CsvInlineSourceWriter_Sample_Person", writer.ToString());
        Assert.True(CsvWriterEmitter.IsBuiltInCsvWriteType("System.Int128"));
        Assert.False(CsvWriterEmitter.IsBuiltInCsvWriteType("global::Sample.Custom"));
    }

    [Fact]
    public void RegistrationAndExcelEmitters_RegisterBindersAndDirectWriters()
    {
        var members = new[] { CreateMember() };
        var builder = new SourceBuilder(1024);
        bool needsHelper = false;

        CsvRegistrationEmitter.EmitTypedBinderRegistration(builder, "global::Sample.Person", "Sample_Person");
        CsvRegistrationEmitter.EmitWriterRegistration(builder, "global::Sample.Person", members);
        CsvExcelWriterEmitter.EmitExcelWriterRegistration(builder, "global::Sample.Person", members, ref needsHelper);

        string code = builder.ToString();
        Assert.True(needsHelper);
        Assert.Contains("RegisterByteBinder<global::Sample.Person>", code);
        Assert.Contains("RegisterCharBinder<global::Sample.Person>", code);
        Assert.Contains("CsvRecordWriterFactory.RegisterGeneratedWriter", code);
        Assert.Contains("ExcelRecordWriterFactory.RegisterGeneratedWriter", code);
        Assert.Contains("WriteExcelSpanFormattable", code);
    }
}
