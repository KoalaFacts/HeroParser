using System.Text.Json;
using Xunit;
using JsonlApi = HeroParser.Jsonl;

namespace HeroParser.Tests.JsonLines;

/// <summary>Compares text written by generated code with the serializer, at every place in a vector.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlTextEscapeTests
{
    // Longer than two of the widest vectors, so that every kind of remainder occurs.
    private const int LONGEST_SHORT_TEXT = 70;

    // Long text is escaped in parts of this length.
    private const int PART = 1024;

    [Fact]
    public void Write_EveryCharacter_EqualsSerializer()
    {
        var texts = new List<string>();
        for (int c = 0; c <= char.MaxValue; c++)
        {
            // The place moves with the character, so neighbors with one pattern of bits are tried in all places.
            int place = c % 40;
            texts.Add(new string('a', place) + (char)c + new string('b', 40 - place));
        }
        AssertEqualsSerializer(texts);
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\n")]
    [InlineData("\0")]
    [InlineData("\u007F")]
    [InlineData("\u0080")]
    [InlineData("é")]
    [InlineData("\u0141")] // Its low byte is that of 'A'.
    [InlineData("中")]
    [InlineData("\u8041")] // Negative as a signed number.
    [InlineData("\uFF41")]
    [InlineData("😀")]
    [InlineData("\uD83D")]
    [InlineData("\uDE00")]
    public void Write_OneEscapeAtEveryPlace_EqualsSerializer(string escape)
    {
        var texts = new List<string>();
        for (int length = 0; length <= LONGEST_SHORT_TEXT; length++)
        {
            for (int place = 0; place <= length; place++)
                texts.Add(new string('x', place) + escape + new string('y', length - place));
        }
        AssertEqualsSerializer(texts);
    }

    [Fact]
    public void Write_EscapesAroundTheEndOfAPart_EqualsSerializer()
    {
        var texts = new List<string>();
        foreach (string repeated in new[] { "😀", "中文", "\"", "\uD83D", "ab\n", "a long enough run of text😀" })
        {
            string tail = string.Concat(Enumerable.Repeat(repeated, 2 * PART));
            for (int start = 0; start < 4; start++)
            {
                texts.Add(new string('x', start) + tail);
                texts.Add("\n" + new string('x', PART - 3 + start) + repeated + new string('y', PART));
            }
        }
        AssertEqualsSerializer(texts);
    }

    [Fact]
    public void Write_RandomMixOfEscapes_EqualsSerializer()
    {
        string[] pieces = ["plain", " ", "a", "some longer text without escapes", "\"", "\\", "\r\n", "\t", "<b>", "é", "中文", "😀", "\uDC00", "\u2028", "+"];
        var random = new Random(20270101);
        var texts = new List<string>();
        for (int i = 0; i < 5_000; i++)
            texts.Add(string.Concat(Enumerable.Range(0, random.Next(40)).Select(_ => pieces[random.Next(pieces.Length)])));
        AssertEqualsSerializer(texts);
    }

    private static void AssertEqualsSerializer(List<string> texts)
    {
        EdgeRecord[] records = [.. texts.Select((text, i) => new EdgeRecord { Id = i, Text = text })];

        string[] lines = JsonlApi.WriteToText(records, EdgeContext.Default.EdgeRecord)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(records.Length, lines.Length);
        for (int i = 0; i < records.Length; i++)
            Assert.Equal(JsonSerializer.Serialize(records[i], EdgeContext.Default.EdgeRecord), lines[i]);
    }
}
