using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class CsvWriterQuotingTests
{
    public static TheoryData<int> FieldLengthsAcrossSimdTiers =>
    [
        1, 3, 4, 7, 8, 15, 16, 31, 32, 64, 79
    ];

    [Theory]
    [MemberData(nameof(FieldLengthsAcrossSimdTiers))]
    public void AnalyzeFieldForQuoting_PlainDelimiterQuoteAndNewline_AllVectorWidthsAgree(int length)
    {
        var quoting = new CsvWriterQuoting(',', '"');

        var plain = new string('a', length);
        Assert.Equal((false, 0), quoting.AnalyzeFieldForQuoting(plain));

        var withDelim = string.Concat(new string('a', length - 1), ",");
        Assert.Equal((true, 0), quoting.AnalyzeFieldForQuoting(withDelim));

        var chars = plain.ToCharArray();
        chars[0] = '"';
        chars[^1] = '"';
        int expectedQuotes = length == 1 ? 1 : 2;
        Assert.Equal((true, expectedQuotes), quoting.AnalyzeFieldForQuoting(chars));
        Assert.Equal(expectedQuotes, quoting.CountQuotes(chars));

        var withNewline = string.Concat(new string('x', length - 1), "\n");
        Assert.Equal((true, 0), quoting.AnalyzeFieldForQuoting(withNewline));
    }

    [Theory]
    [InlineData("=SUM(A1)", true)]
    [InlineData("@cmd", true)]
    [InlineData("\tvalue", true)]
    [InlineData("\rvalue", true)]
    [InlineData("-SUM(A1)", true)]
    [InlineData("+CMD", true)]
    [InlineData("-123", false)]
    [InlineData("+.5", false)]
    [InlineData("-", false)]
    [InlineData("normal", false)]
    [InlineData("", false)]
    public void IsDangerousField_RespectsDefaultAndNumericSignRules(string input, bool expected)
    {
        var quoting = new CsvWriterQuoting(',', '"');
        Assert.Equal(expected, quoting.IsDangerousField(input));
    }

    [Fact]
    public void AdditionalDangerousCharsAndStripDangerousPrefix_BehaveAsExpected()
    {
        var quoting = new CsvWriterQuoting(',', '"', new HashSet<char> { '!' });

        Assert.True(quoting.IsDangerousField("!alert"));
        Assert.Equal("SUM(A1)", quoting.StripDangerousPrefix("=@!+SUM(A1)").ToString());
        Assert.Equal("-42", quoting.StripDangerousPrefix("=-42").ToString());
    }
}
