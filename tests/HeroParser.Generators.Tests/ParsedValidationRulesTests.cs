using HeroParser.Generators;
using Xunit;

namespace HeroParser.Generators.Tests;

[Trait("Category", "Unit")]
public sealed class ParsedValidationRulesTests
{
    private static ParsedValidationRules Empty()
        => new(false, false, -1, -1, double.NaN, double.NaN, null, 1000);

    [Fact]
    public void HasAnyRuleAndExcludeNotNull_BehaveAsExpected()
    {
        var onlyNotNull = Empty() with { NotNull = true };
        Assert.True(onlyNotNull.HasAnyRule);
        Assert.True(onlyNotNull.HasAny(excludeNotNull: false));
        Assert.False(onlyNotNull.HasAny(excludeNotNull: true));

        var notNullAndMinLength = onlyNotNull with { MinLength = 3 };
        Assert.True(notNullAndMinLength.HasAny(excludeNotNull: true));
    }

    [Theory]
    [InlineData("int", true)]
    [InlineData("System.Int128", true)]
    [InlineData("System.UInt128", true)]
    [InlineData("System.Half", true)]
    [InlineData("System.Numerics.BigInteger", true)]
    [InlineData("string", false)]
    [InlineData("System.Guid", false)]
    public void IsNumericType_IdentifiesSupportedNumericTypes(string baseTypeName, bool expected)
    {
        Assert.Equal(expected, ParsedValidationRules.IsNumericType(baseTypeName));
    }

    [Fact]
    public void BuildRangeViolationCondition_HandlesExtremeAndFractionalBounds()
    {
        var intFrac = Empty() with { RangeMin = 1.5, RangeMax = 9.5 };
        Assert.Equal("v < 2 || v > 9", intFrac.BuildRangeViolationCondition("v", "int"));

        var alwaysOutOfRange = Empty() with { RangeMin = 500 };
        Assert.Equal("true", alwaysOutOfRange.BuildRangeViolationCondition("v", "byte"));

        var alwaysInRange = Empty() with { RangeMin = -1, RangeMax = 256 };
        Assert.Null(alwaysInRange.BuildRangeViolationCondition("v", "byte"));
    }

    [Fact]
    public void FormatRangeMessage_UsesInvariantFormatting()
    {
        Assert.Equal("Value must be between 1.5 and 2.5", (Empty() with { RangeMin = 1.5, RangeMax = 2.5 }).FormatRangeMessage());
        Assert.Equal("Value must be >= 10", (Empty() with { RangeMin = 10 }).FormatRangeMessage());
        Assert.Equal("Value must be <= 20", (Empty() with { RangeMax = 20 }).FormatRangeMessage());
    }
}
