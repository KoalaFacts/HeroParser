using System.Globalization;
using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

/// <summary>Numbers and ISO dates skip the search for quotes only where the options make that safe.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPlainNumberWritingTests
{
    private static readonly DateTime date = new(2024, 5, 6);

    [Theory]
    [InlineData(',', "-1,-2.50,2024-05-06,2024-05-06")]
    [InlineData(';', "-1;-2.50;2024-05-06;2024-05-06")]
    [InlineData('-', "\"-1\"-\"-2.50\"-\"2024-05-06\"-\"2024-05-06\"")]
    [InlineData('.', "-1.\"-2.50\".2024-05-06.2024-05-06")]
    [InlineData('5', "-15\"-2.50\"5\"2024-05-06\"5\"2024-05-06\"")]
    public void Delimiter_InsideNumbers_IsQuoted(char delimiter, string expected)
        => Assert.Equal(expected, WriteRow(new CsvWriteOptions { Delimiter = delimiter }));

    [Fact]
    public void Culture_WithItsOwnSigns_IsKept()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        culture.NumberFormat.NumberDecimalSeparator = ",";

        Assert.Equal("~1,\"~2,50\",2024-05-06,2024-05-06", WriteRow(new CsvWriteOptions { Culture = culture }));
    }

    [Fact]
    public void QuoteStyleAlways_QuotesNumbers()
        => Assert.Equal(
            "\"-1\",\"-2.50\",\"2024-05-06\",\"2024-05-06\"",
            WriteRow(new CsvWriteOptions { QuoteStyle = QuoteStyle.Always }));

    [Fact]
    public void AdditionalDangerousDigit_IsProtected()
        => Assert.Equal(
            "-1,-2.50,\"'2024-05-06\",\"'2024-05-06\"",
            WriteRow(new CsvWriteOptions
            {
                InjectionProtection = CsvInjectionProtection.EscapeWithQuote,
                AdditionalDangerousChars = new HashSet<char> { '2' }
            }));

    private static string WriteRow(CsvWriteOptions options)
    {
        using var text = new StringWriter();
        using (var writer = new CsvStreamWriter(
            text, options with { DateTimeFormat = "yyyy-MM-dd", DateOnlyFormat = "yyyy-MM-dd", NewLine = "\n" }, leaveOpen: true))
        {
            writer.WriteField(-1);
            writer.WriteField(-2.50m, null);
            writer.WriteField(date);
            writer.WriteField(DateOnly.FromDateTime(date));
            writer.EndRow();
        }

        return text.ToString().TrimEnd('\n');
    }
}
