using System.Globalization;
using System.Text;
using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// The shortcut for fixed-width dates may decline, but whatever it accepts must equal the framework's result.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class FixedDateTimeFormatTests
{
    private static readonly string[] formats =
    [
        "yyyy-MM-dd", "dd/MM/yyyy", "MM/dd/yyyy", "yyyyMMdd", "dd.MM.yyyy", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss",
        "yyyyMMddHHmmss", "yyyy-MM-dd HH:mm", "HH:mm:ss", "yyyy-MM", "d", "T", "s", "yy-MM-dd", "yyyyy-MM-dd", "yyyy-M-d",
        "yyyy-MMM-dd", "yyyy-MM-dd dd", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd hh:mm tt", "yyyy-MM-ddZ", "yyyy\\-MM-dd", "%d", ""
    ];

    private static readonly string[] cultures = ["", "en-US", "de-DE", "fr-FR", "th-TH", "fa-IR", "ar-SA", "fi-FI", "da-DK"];

    private static readonly DateTime[] dates =
    [
        DateTime.MinValue, new(2024, 2, 29, 23, 59, 59), new(1900, 1, 1), new(2026, 12, 5, 7, 8, 9), new(9999, 12, 31, 23, 59, 59),
        new(622, 7, 16), new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)
    ];

    [Fact]
    public void AcceptedDates_MatchTheFramework()
    {
        int accepted = 0;
        foreach (string culture in cultures)
        {
            var provider = CultureInfo.GetCultureInfo(culture);
            foreach (string format in formats)
            {
                var shortcut = new FixedDateTimeFormat(format, provider);
                foreach (DateTime date in dates)
                {
                    accepted += AssertFormatMatches(shortcut, date, format, provider);
                    foreach (string text in Variants(date))
                        accepted += AssertParseMatches(shortcut, text, format, provider);
                }
            }
        }

        Assert.True(accepted > 500, $"The shortcut accepted only {accepted} cases.");
    }

    [Fact]
    public void CommonFormats_UseTheShortcut()
    {
        foreach (string format in formats[..9])
        {
            string text = dates[1].ToString(format, CultureInfo.InvariantCulture);
            var shortcut = new FixedDateTimeFormat(format, CultureInfo.InvariantCulture);
            Assert.True(shortcut.TryParse<char>(text, out DateTime _), format);
            Assert.True(shortcut.TryParse<byte>(Encoding.UTF8.GetBytes(text), out DateTime _), format);
            Assert.True(shortcut.TryFormat(dates[1], new char[32], out int _), format);
        }
    }

    [Theory]
    [InlineData("2023-02-29")]
    [InlineData("2024-13-01")]
    [InlineData("2024-00-10")]
    [InlineData("0000-01-01")]
    [InlineData("2024-01-32")]
    [InlineData("2024/01/02")]
    [InlineData("2024-01-0a")]
    [InlineData("2024-01-1")]
    [InlineData(" 2024-01-1")]
    [InlineData("２024-01-01")]
    public void InvalidDates_AreRejectedByTheColumn(string text)
    {
        var parser = new Utf8SpanParser(Encoding.UTF8.GetBytes(text));
        Assert.False(parser.TryParseDateTimeExact("yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        Assert.False(parser.TryParseDateOnlyExact("yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
    }

    [Theory]
    [InlineData("2024-02-29")]
    [InlineData("2024-02-29T10:11:12")]
    [InlineData("2024-02-29 10:11:12")]
    [InlineData("2024-02-29T10:11:12Z")]
    [InlineData("2024-02-29T10:11:12.5")]
    [InlineData("02/29/2024")]
    [InlineData("02/29/2024 10:11:12")]
    [InlineData("29 Feb 2024")]
    [InlineData("2024-02-30")]
    [InlineData("")]
    public void DatesWithoutFormat_MatchTheFramework(string text)
    {
        var parser = new Utf8SpanParser(Encoding.UTF8.GetBytes(text));
        foreach (string culture in cultures)
        {
            var provider = CultureInfo.GetCultureInfo(culture);
            // The invariant "G" shape was already read by Utf8Parser; it has the same value and kind here.
            bool expected = DateTime.TryParse(text, provider, DateTimeStyles.None, out DateTime date);
            Assert.Equal(expected, parser.TryParseDateTime(provider, DateTimeStyles.None, out DateTime actual));
            Assert.Equal(date, actual);
            Assert.Equal(date.Kind, actual.Kind);

            expected = DateOnly.TryParse(text, provider, DateTimeStyles.None, out DateOnly day);
            Assert.Equal(expected, parser.TryParseDateOnly(provider, DateTimeStyles.None, out DateOnly actualDay));
            Assert.Equal(day, actualDay);
        }
    }

    private static int AssertParseMatches(FixedDateTimeFormat shortcut, string text, string format, CultureInfo provider)
    {
        int accepted = 0;
        string context = $"'{text}' as '{format}' in '{provider.Name}'";
        if (shortcut.TryParse<char>(text, out DateTime actual))
        {
            accepted++;
            Assert.True(DateTime.TryParseExact(text, format, provider, DateTimeStyles.None, out DateTime expected), context);
            Assert.Equal(expected, actual);
            Assert.Equal(expected.Kind, actual.Kind);
        }

        Assert.Equal(accepted == 1, shortcut.TryParse<byte>(Encoding.UTF8.GetBytes(text), out DateTime fromBytes));
        Assert.Equal(actual, fromBytes);

        if (shortcut.TryParse<char>(text, out DateOnly day))
        {
            Assert.True(DateOnly.TryParseExact(text, format, provider, DateTimeStyles.None, out DateOnly expected), context);
            Assert.Equal(expected, day);
        }

        return accepted;
    }

    private static int AssertFormatMatches(FixedDateTimeFormat shortcut, DateTime date, string format, CultureInfo provider)
    {
        Span<char> destination = stackalloc char[64];
        int accepted = 0;
        if (shortcut.TryFormat(date, destination, out int written))
        {
            accepted++;
            Assert.Equal(date.ToString(format, provider), destination[..written].ToString());
        }

        var day = DateOnly.FromDateTime(date);
        if (shortcut.TryFormat(day, destination, out written))
            Assert.Equal(day.ToString(format, provider), destination[..written].ToString());

        return accepted;
    }

    // The same date in every invariant format, plus damaged versions of each.
    private static IEnumerable<string> Variants(DateTime date)
    {
        foreach (string format in formats[..9])
        {
            string text = date.ToString(format, CultureInfo.InvariantCulture);
            yield return text;
            yield return " " + text[1..];
            yield return text[..^1] + "9";
            yield return text[..^1] + "x";
            yield return "9" + text[1..];
            yield return text.Replace('0', '3');
        }
    }
}
