using HeroParser.Generators;
using Xunit;

namespace HeroParser.Generators.Tests;

[Trait("Category", "Unit")]
public sealed class PrimitiveParseDescriptorTests
{
    [Theory]
    [InlineData("string", nameof(PrimitiveParseCategory.String), "", "string", false, false)]
    [InlineData("System.String", nameof(PrimitiveParseCategory.String), "", "string", false, false)]
    [InlineData("int", nameof(PrimitiveParseCategory.Integer), "TryParseInt32", "int", false, false)]
    [InlineData("System.Int32", nameof(PrimitiveParseCategory.Integer), "TryParseInt32", "int", false, false)]
    [InlineData("long", nameof(PrimitiveParseCategory.Integer), "TryParseInt64", "long", false, false)]
    [InlineData("System.Int64", nameof(PrimitiveParseCategory.Integer), "TryParseInt64", "long", false, false)]
    [InlineData("short", nameof(PrimitiveParseCategory.Integer), "TryParseInt16", "short", false, false)]
    [InlineData("byte", nameof(PrimitiveParseCategory.Integer), "TryParseByte", "byte", false, false)]
    [InlineData("sbyte", nameof(PrimitiveParseCategory.Integer), "TryParseSByte", "sbyte", false, false)]
    [InlineData("uint", nameof(PrimitiveParseCategory.Integer), "TryParseUInt32", "uint", false, false)]
    [InlineData("ulong", nameof(PrimitiveParseCategory.Integer), "TryParseUInt64", "ulong", false, false)]
    [InlineData("ushort", nameof(PrimitiveParseCategory.Integer), "TryParseUInt16", "ushort", false, false)]
    [InlineData("decimal", nameof(PrimitiveParseCategory.Decimal), "TryParseDecimal", "decimal", true, false)]
    [InlineData("System.Decimal", nameof(PrimitiveParseCategory.Decimal), "TryParseDecimal", "decimal", true, false)]
    [InlineData("double", nameof(PrimitiveParseCategory.Float), "TryParseDouble", "double", true, false)]
    [InlineData("float", nameof(PrimitiveParseCategory.Float), "TryParseSingle", "float", true, false)]
    [InlineData("System.Half", nameof(PrimitiveParseCategory.Float), "TryParseHalf", "Half", true, false)]
    [InlineData("System.Int128", nameof(PrimitiveParseCategory.Integer), "TryParseInt128", "Int128", true, false)]
    [InlineData("System.UInt128", nameof(PrimitiveParseCategory.Integer), "TryParseUInt128", "UInt128", true, false)]
    [InlineData("System.Numerics.BigInteger", nameof(PrimitiveParseCategory.Integer), "TryParseBigInteger", "BigInteger", true, false)]
    [InlineData("bool", nameof(PrimitiveParseCategory.Boolean), "TryParseBoolean", "bool", false, false)]
    [InlineData("char", nameof(PrimitiveParseCategory.Char), "TryParseChar", "char", false, false)]
    [InlineData("System.DateTime", nameof(PrimitiveParseCategory.DateTime), "TryParseDateTime", "DateTime", false, false)]
    [InlineData("System.DateTimeOffset", nameof(PrimitiveParseCategory.DateTime), "TryParseDateTimeOffset", "DateTimeOffset", false, false)]
    [InlineData("System.DateOnly", nameof(PrimitiveParseCategory.DateTime), "TryParseDateOnly", "DateOnly", false, false)]
    [InlineData("System.TimeOnly", nameof(PrimitiveParseCategory.DateTime), "TryParseTimeOnly", "TimeOnly", false, false)]
    [InlineData("System.TimeSpan", nameof(PrimitiveParseCategory.TimeSpan), "TryParseTimeSpan", "TimeSpan", false, false)]
    [InlineData("System.Guid", nameof(PrimitiveParseCategory.Guid), "TryParseGuid", "Guid", false, false)]
    [InlineData("System.Uri", nameof(PrimitiveParseCategory.Uri), "TryParseUri", "Uri", false, true)]
    [InlineData("byte[]", nameof(PrimitiveParseCategory.ByteArray), "TryParseBase64Chars", "byte[]", false, true)]
    [InlineData("System.Byte[]", nameof(PrimitiveParseCategory.ByteArray), "TryParseBase64Chars", "byte[]", false, true)]
    public void TryResolve_KnownTypes_ReturnsExpectedMetadata(
        string baseTypeName,
        string expectedCategoryName,
        string expectedMethod,
        string expectedErrorType,
        bool expectedCsvCulture,
        bool expectedFwNullableDefault)
    {
        var expectedCategory = Enum.Parse<PrimitiveParseCategory>(expectedCategoryName);
        Assert.True(PrimitiveParseDescriptor.TryResolve(baseTypeName, out var descriptor));
        Assert.Equal(expectedCategory, descriptor.Category);
        Assert.Equal(expectedMethod, descriptor.TryParseMethod);
        Assert.Equal(expectedErrorType, descriptor.ErrorTypeName);
        Assert.Equal(expectedCsvCulture, descriptor.CsvPassesCulture);
        Assert.Equal(expectedFwNullableDefault, descriptor.FixedWidthByteNullableAssignsDefault);
    }

    [Theory]
    [InlineData("MyNamespace.MyEnum")]
    [InlineData("MyNamespace.CustomStruct")]
    [InlineData("float[]")]
    [InlineData("System.Object")]
    public void TryResolve_NonPrimitiveTypes_ReturnsFalse(string baseTypeName)
    {
        Assert.False(PrimitiveParseDescriptor.TryResolve(baseTypeName, out _));
    }
}
