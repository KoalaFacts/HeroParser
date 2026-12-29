using System.Globalization;
using System.Text;
using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests;

/// <summary>Whatever the shortcut handles must equal the framework's result, down to the number of decimal places.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class PlainDecimalTests
{
    public static TheoryData<string> Cultures => ["", "en-US", "de-DE", "fr-CH", "sv-SE", "fa-IR", "ar-SA", "he-IL"];

    [Theory]
    [MemberData(nameof(Cultures))]
    public void Parse_EqualsFramework(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        string[] texts =
        [
            "", "-", ".", "-.", "0", "-0", "0.0", "-0.00", "00", "000.500", "5.", ".5", "-.5", "1.2.3", "1,5", "1,234.5", "+1", "1-", "(1)", "1e5",
            " 1", "1 ", "--1", "\u22121", "\u0661", "1234567890123456789", "9999999999999999999", "-9999999999999999999", "999999999999999999.9",
            "12345678901234567890", "0.000000000000000001", "-1234.50", "abc", "1\0"
        ];

        foreach (string text in texts.Concat(RandomTexts()))
        {
            bool expected = decimal.TryParse(text, NumberStyles.Number, culture, out decimal value);
            if (new PlainDecimal(culture).TryParse(text.AsSpan(), out decimal fromChars))
                AssertSame(expected, value, fromChars, text);
            if (new PlainDecimal(culture).TryParse<byte>(Encoding.UTF8.GetBytes(text), out decimal fromBytes))
                AssertSame(expected, value, fromBytes, text);
        }
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void Format_EqualsFramework(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        decimal[] values =
        [
            0m, -0m, 0.0m, -0.0m, 0.05m, -0.05m, 5.00m, 10m, 1234.50m, -1234.50m, ulong.MaxValue, ulong.MaxValue + 1m, decimal.MaxValue, decimal.MinValue,
            new(1, 0, 0, false, 28), new(-1, -1, 0, true, 28), new(-1, -1, 0, false, 19), new(-1, -1, 0, false, 20)
        ];

        foreach (decimal value in values.Concat(RandomTexts().Select(t => decimal.Parse(t, CultureInfo.InvariantCulture))))
        {
            string expected = value.ToString(culture);
            char[] exact = new char[expected.Length];
            if (new PlainDecimal(culture).TryFormat(value, exact, out int written))
                Assert.Equal(expected, new string(exact, 0, written));
            Assert.False(new PlainDecimal(culture).TryFormat(value, exact.AsSpan(1), out written));
            Assert.Equal(0, written);

            for (int width = Math.Max(0, expected.Length - 2); width <= expected.Length + 2; width++)
            {
                char[] destination = new char[width];
                Array.Fill(destination, '#');
                if (!new PlainDecimal(culture).TryFormatAtEnd(value, destination, out int start))
                    continue;

                Assert.Equal(expected.PadLeft(width, '#'), new string(destination));
                Assert.Equal(width - expected.Length, start);
            }
        }
    }

    [Fact]
    public void CommonValues_TakeTheShortcut()
    {
        Assert.True(new PlainDecimal(CultureInfo.InvariantCulture).TryParse("-1234.50".AsSpan(), out _));
        Assert.True(new PlainDecimal(CultureInfo.InvariantCulture).TryFormat(-1234.50m, new char[8], out _));
        Assert.True(new PlainDecimal(CultureInfo.InvariantCulture).TryFormatAtEnd(-1234.50m, new char[8], out _));
    }

    private static void AssertSame(bool expectedSuccess, decimal expected, decimal actual, string text)
    {
        Assert.True(expectedSuccess, text);
        Assert.Equal(decimal.GetBits(expected), decimal.GetBits(actual));
    }

    private static IEnumerable<string> RandomTexts()
    {
        var random = new Random(42);
        for (int i = 0; i < 2_000; i++)
        {
            string digits = random.NextInt64(0, (long)Math.Pow(10, random.Next(1, 19))).ToString(CultureInfo.InvariantCulture);
            if (random.Next(4) != 0)
                digits = digits.Insert(random.Next(digits.Length + 1), ".");
            yield return (random.Next(2) == 0 ? "-" : "") + digits;
        }
    }
}
