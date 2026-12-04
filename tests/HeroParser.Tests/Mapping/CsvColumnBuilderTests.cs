using HeroParser.Mapping;
using Xunit;

namespace HeroParser.Tests.Mapping;

[Trait("Category", "Unit")]
public class TabularColumnBuilderTests
{
    [Fact]
    public void Name_SetsHeaderName()
    {
        var builder = new TabularColumnBuilder();
        builder.Name("Ticker");
        Assert.Equal("Ticker", builder.HeaderName);
    }

    [Fact]
    public void Index_SetsColumnIndex()
    {
        var builder = new TabularColumnBuilder();
        builder.Index(3);
        Assert.Equal(3, builder.ColumnIndex);
    }

    [Fact]
    public void Format_SetsFormatString()
    {
        var builder = new TabularColumnBuilder();
        builder.Format("yyyy-MM-dd");
        Assert.Equal("yyyy-MM-dd", builder.FormatString);
    }

    [Fact]
    public void NotNull_SetsFlag()
    {
        var builder = new TabularColumnBuilder();
        builder.NotNull();
        Assert.True(builder.IsNotNull);
    }

    [Fact]
    public void Validation_BuildsCorrectly()
    {
        var builder = new TabularColumnBuilder();
        builder.NotEmpty().MaxLength(50).MinLength(1).Range(0, 100).Pattern(@"^\d+$", 500);
        var validation = builder.BuildValidation();
        Assert.NotNull(validation);
        Assert.True(validation.NotEmpty);
        Assert.Equal(50, validation.MaxLength);
        Assert.Equal(1, validation.MinLength);
        Assert.Equal(0, validation.RangeMin);
        Assert.Equal(100, validation.RangeMax);
        Assert.NotNull(validation.Pattern);
    }

    [Fact]
    public void BuildValidation_ReturnsNull_WhenNoRulesConfigured()
    {
        var builder = new TabularColumnBuilder();
        builder.Name("Col");
        Assert.Null(builder.BuildValidation());
    }

    [Fact]
    public void FluentChaining_ReturnsThis()
    {
        var builder = new TabularColumnBuilder();
        var result = builder.Name("A").Index(0).Format("F2").NotNull().NotEmpty()
            .MaxLength(10).MinLength(1).Range(0, 99).Pattern(@"\w+");
        Assert.Same(builder, result);
    }
}
