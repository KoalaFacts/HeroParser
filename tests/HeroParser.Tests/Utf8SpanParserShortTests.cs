using System.Globalization;
using System.Text;
using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests;

/// <summary>The shortcuts for short values must give the framework's result or leave the value to it.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class Utf8SpanParserShortTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("007")]
    [InlineData("999999999")]
    [InlineData("-999999999")]
    [InlineData("2147483647")]
    [InlineData("-2147483648")]
    [InlineData("2147483648")]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("--1")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1.0")]
    [InlineData("12a")]
    [InlineData("/")]
    [InlineData(":")]
    [InlineData("\u0661")]
    public void Int32_EqualsFramework(string text)
    {
        bool expected = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value);
        bool handled = new Utf8SpanParser(Encoding.UTF8.GetBytes(text)).TryParseShortInt32(out int actual);

        Assert.True(expected || !handled);
        if (handled)
            Assert.Equal(value, actual);
    }

    [Fact]
    public void Decode_EveryLengthAndNonAsciiPosition_EqualsFramework()
    {
        for (int length = 0; length <= 70; length++)
        {
            byte[] bytes = [.. Enumerable.Range(0, length).Select(i => (byte)('0' + (i % 75)))];
            Assert.Equal(Encoding.UTF8.GetString(bytes), new Utf8SpanParser(bytes).Decode());

            for (int i = 0; i < length; i++)
            {
                byte original = bytes[i];
                bytes[i] = 0xE9; // Invalid on its own, so the framework replaces it.
                Assert.Equal(Encoding.UTF8.GetString(bytes), new Utf8SpanParser(bytes).Decode());
                bytes[i] = original;
            }

            string accented = new string('a', length) + "é漢";
            Assert.Equal(accented, new Utf8SpanParser(Encoding.UTF8.GetBytes(accented)).Decode());
        }
    }

    [Fact]
    public void Decode_ReturnsSeparateStrings()
    {
        string first = new Utf8SpanParser("abc"u8).Decode();
        string second = new Utf8SpanParser("xyz"u8).Decode();

        Assert.Equal("abc", first);
        Assert.Equal("xyz", second);
        Assert.Equal("\0\0\0", new string('\0', 3));
    }
}
