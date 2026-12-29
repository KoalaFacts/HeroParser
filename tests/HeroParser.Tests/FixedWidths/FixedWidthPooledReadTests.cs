using System.Globalization;
using System.Text;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests.FixedWidths;

/// <summary>Reading from streams and files goes through a pooled buffer; the text must be the one a <see cref="StreamReader"/> gives.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class FixedWidthPooledReadTests
{
    [GenerateBinder]
    public class Row
    {
        [PositionalMap(Start = 0, Length = 8, Alignment = FieldAlignment.Right)] public int Id { get; set; }
        [PositionalMap(Start = 8, Length = 8)] public string Name { get; set; } = "";
        [PositionalMap(Start = 16, Length = 10, Alignment = FieldAlignment.Right)] public decimal Price { get; set; }
        [PositionalMap(Start = 26, Length = 10), Parse(Format = "yyyy-MM-dd")] public DateTime Day { get; set; }
        [PositionalMap(Start = 36, Length = 10)] public DateOnly Date { get; set; }
    }

    /// <summary>Returns at most a few bytes per read, and has no length.</summary>
    private sealed class DripStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 777));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 777)]);
    }

    public static TheoryData<int, string> Inputs
    {
        get
        {
            var data = new TheoryData<int, string>();
            foreach (int length in new[] { 0, 1, 4095, 4096, 4097, 100_000, 1_100_000 })
            {
                foreach (string encoding in new[] { "utf-8", "utf-16", "utf-32", "iso-8859-1" })
                    data.Add(length, encoding);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void PooledText_EqualsStreamReader(int length, string encodingName)
    {
        string text = string.Create(length, 0, static (chars, _) =>
        {
            for (int i = 0; i < chars.Length; i++)
                chars[i] = i % 11 == 0 ? 'é' : (char)('a' + i % 26);
        });
        var encoding = Encoding.GetEncoding(encodingName);
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

        // The byte order mark decides, whatever encoding the caller names.
        var named = encoding.GetPreamble().Length > 0 ? Encoding.UTF8 : encoding;
        using var seekable = PooledText.FromStream(new MemoryStream(bytes), named);
        using var dripped = PooledText.FromStream(new DripStream(bytes), named);

        Assert.True(seekable.Span.SequenceEqual(text));
        Assert.True(dripped.Span.SequenceEqual(text));
    }

    [Fact]
    public void ByteOrderMark_IsHandledLikeStreamReader()
    {
        byte[][] starts = [[], [0xEF], [0xEF, 0xBB], [0xEF, 0xBB, 0xBF], [0xFF, 0xFE], [0xFE, 0xFF], [0xFF, 0xFE, 0, 0], [0, 0, 0xFE, 0xFF], [0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF]];
        byte[][] ends = [[], [(byte)'a'], [(byte)'a', 0], [(byte)'a', 0, 0, 0, (byte)'b', 0, 0, 0], [0xC3], [0xC3, 0xA9, 0xF0, 0x9F]];
        Encoding[] encodings = [Encoding.UTF8, new UTF8Encoding(false), Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, Encoding.Latin1];

        foreach (byte[] start in starts)
        {
            foreach (byte[] end in ends)
            {
                foreach (var encoding in encodings)
                {
                    byte[] bytes = [.. start, .. end];
                    using var reader = new StreamReader(new MemoryStream(bytes), encoding);
                    using var text = PooledText.FromStream(new MemoryStream(bytes), encoding);
                    string context = $"{Convert.ToHexString(bytes)} as {encoding.WebName}: ";
                    Assert.Equal(context + reader.ReadToEnd(), context + text.Span.ToString());
                }
            }
        }
    }

    [Theory]
    [InlineData("\n\n")]
    [InlineData("a much longer first line than any of the others, so that the estimate is far too low\n")]
    [InlineData("")]
    public void RowCountEstimate_DoesNotLimitTheRecords(string firstLines)
    {
        string text = firstLines + string.Concat(Enumerable.Repeat("       1abc     \n", 500));
        var records = FixedWidth.Read<Short>().SkipRows(firstLines.Count(c => c == '\n')).FromText(text).ToList();
        Assert.Equal(500, records.Count);
    }

    [GenerateBinder]
    public class Short
    {
        [PositionalMap(Start = 0, Length = 8, Alignment = FieldAlignment.Right)] public int Id { get; set; }
        [PositionalMap(Start = 8, Length = 8)] public string Name { get; set; } = "";
    }

    [Fact]
    public void StreamAndFile_GiveTheRecordsOfTheText()
    {
        var builder = new StringBuilder("header\n");
        for (int i = 0; i < 3_000; i++)
            builder.Append(CultureInfo.InvariantCulture, $"{i,8}{"näme" + i % 97,-8}{i * 0.25m,10}{new DateTime(2024, 1, 1).AddDays(i % 366):yyyy-MM-dd}2026-12-29\r\n");
        string text = builder.ToString();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var expected = FixedWidth.Read<Row>().WithHeader().FromText(text).ToList();
            var fromStream = FixedWidth.Read<Row>().WithHeader().FromStream(new DripStream(Encoding.UTF8.GetBytes(text))).ToList();
            var fromFile = FixedWidth.Read<Row>().WithHeader().FromFile(path).ToList();
            var callbackIds = new List<int>();
            FixedWidth.Read<Row>().WithHeader().ForEachFromFile(path, r => callbackIds.Add(r.Id));

            Assert.Equal(3_000, expected.Count);
            Assert.Equal("näme5", expected[5].Name);
            Assert.Equal(1.25m, expected[5].Price);
            Assert.Equal(new DateTime(2024, 1, 6), expected[5].Day);
            Assert.Equal(new DateOnly(2026, 12, 29), expected[5].Date);
            Assert.Equivalent(expected, fromStream);
            Assert.Equivalent(expected, fromFile);
            Assert.Equal(expected.Select(r => r.Id), callbackIds);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    [InlineData("th-TH")]
    public void DateHelpers_EqualFramework(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        string?[] formats = [null, "yyyy-MM-dd", "dd/MM/yyyy", "yyyyMMdd", "yyyy-MM-ddTHH:mm:ss", "d", "dd MMM yyyy"];
        string[] texts =
        [
            "", " ", "2024-02-29", "2023-02-29", "2024-02-29 ", "29/02/2024", "29.02.2024", "20240229", "2024-02-29T23:59:59", "2024-02-29 23:59:59",
            "2024-02-29T24:00:00", "02/03/2024", "0000-01-01", "2024-13-01", "nineteen chars long"
        ];

        foreach (string? format in formats)
        {
            foreach (string text in texts)
            {
                bool expected = format is null
                    ? DateTime.TryParse(text, culture, DateTimeStyles.None, out var dateTime)
                    : DateTime.TryParseExact(text, format, culture, DateTimeStyles.None, out dateTime);
                Assert.Equal(expected, FixedWidthUtf8BindingHelper.TryParseDateTime(text, culture, format, out var actualDateTime));
                Assert.Equal(dateTime, actualDateTime);

                bool expectedDate = format is null
                    ? DateOnly.TryParse(text, culture, DateTimeStyles.None, out var date)
                    : DateOnly.TryParseExact(text, format, culture, DateTimeStyles.None, out date);
                Assert.Equal(expectedDate, FixedWidthUtf8BindingHelper.TryParseDateOnly(text, culture, format, out var actualDate));
                Assert.Equal(date, actualDate);
            }
        }
    }
}
