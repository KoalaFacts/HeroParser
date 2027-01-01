using System.Globalization;
using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Records;
using HeroParser.SeparatedValues.Reading.Shared;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Records are read in a short way when their rows allow it. Every document here is read that way and in the general
/// way, and both must give the same records or the same error.
/// </summary>
[Collection("HardwareCaps")]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPlainLaneReadingTests
{
    private const int DOCUMENTS = 400;

    [GenerateBinder]
    public class Record
    {
        public string Name { get; set; } = "";
        public int Id { get; set; }
        public long? Count { get; set; }
        public double Ratio { get; set; }
        public decimal? Price { get; set; }
        public bool Active { get; set; }
        public DateOnly? Day { get; set; }
        public Guid Key { get; set; }
        public string? Note { get; set; }

        public override string ToString() => string.Create(
            CultureInfo.InvariantCulture, $"{Name}|{Id}|{Count}|{Ratio:R}|{Price}|{Active}|{Day:O}|{Key}|{Note ?? "<null>"}");
    }

    private const string HEADER = "Name,Id,Count,Ratio,Price,Active,Day,Key,Note";

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void RandomDocuments_GiveTheSameRecordsAsTheGeneralWay(bool? wideVectors)
    {
        using var capabilities = HardwareCapabilities.Override(avx2: wideVectors, avx512BW: wideVectors);
        for (int seed = 0; seed < DOCUMENTS; seed++)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(CreateDocument(new Random(seed)));
            var general = new CsvReadOptions { AllowNewlinesInsideQuotes = true, UseSimdIfAvailable = false };
            var usual = general with { UseSimdIfAvailable = true };
            string expected = Read(Csv.DeserializeRecordsFromBytes<Record>(utf8, null, general));
            string bytes = Read(Csv.DeserializeRecordsFromBytes<Record>(utf8, null, usual));
            string text = Read(Csv.DeserializeRecords<Record>(Encoding.UTF8.GetString(utf8), null, usual));
            Assert.True(expected == bytes, $"UTF-8, seed {seed}\nexpected {expected}\nactual   {bytes}");
            Assert.True(expected == text, $"Text, seed {seed}\nexpected {expected}\nactual   {text}");
        }
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("\"\"", "\"")]
    [InlineData("\"\"b", "\"b")]
    [InlineData(", b", ", b")]
    [InlineData("\nb", "\nb")]
    [InlineData("é, ü", "é, ü")]
    public void QuotedText_OfEveryLength_IsDecoded(string raw, string expected)
    {
        for (int length = 0; length < 140; length++)
        {
            string filler = new('x', length);
            byte[] utf8 = Encoding.UTF8.GetBytes($"First,Second\n\"{filler}{raw}\",\"{raw}{filler}\"\n");
            var options = new CsvReadOptions { AllowNewlinesInsideQuotes = true };
            var record = Assert.Single(Csv.DeserializeRecords<Text>(Encoding.UTF8.GetString(utf8), null, options).ToList());
            Assert.Equal(filler + expected, record.First);
            Assert.Equal(expected + filler, record.Second);
        }
    }

    [GenerateBinder]
    public class Text
    {
        public string First { get; set; } = "";
        public string Second { get; set; } = "";
    }

    [Fact]
    public void Text_OfEveryLengthAndPosition_IsDecoded()
    {
        foreach (string special in new[] { "", "é", "中", "😀" })
        {
            for (int length = 0; length < 100; length++)
            {
                for (int position = 0; position <= length; position += special.Length == 0 ? 200 : 7)
                {
                    string value = string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + (i % 26)))).Insert(position, special);
                    var record = Assert.Single(Csv.DeserializeRecords<Text>($"First,Second\n{value},{value}").ToList());
                    Assert.Equal(value, record.First);
                    Assert.Equal(value, record.Second);
                }
            }
        }
    }

    [Fact]
    public void RandomBytes_AreDecodedAsTheFrameworkDecodesThem()
    {
        var random = new Random(3);
        string[] parts = ["a", "plain text 0123456789", "é", "ß", "中文", "北京市朝阳区建国路八十八号", "한국어 テキスト", "😀", "\u07FF", "\u0800", "\uFFFD", "\uD7FF", "\uE000"];
        for (int i = 0; i < 40_000; i++)
        {
            byte[] value = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => parts[random.Next(parts.Length)])));
            if (random.Next(3) == 0)
            {
                // A damaged sequence, but none of the characters that end a field.
                value[random.Next(value.Length)] = (byte)random.Next(0x80, 0x100);
                value = value[..random.Next(1, value.Length + 1)];
            }

            byte[] utf8 = [.. "First,Second\nx,"u8, .. value];
            var records = Csv.DeserializeRecordsFromBytes<Text>(utf8);
            Assert.True(records.MoveNext());
            Assert.Equal(Encoding.UTF8.GetString(value), records.Current.Second);
            records.Dispose();
        }
    }

    [GenerateBinder]
    public class Numbers
    {
        public long Long { get; set; }
        public int Int { get; set; }
        public decimal Decimal { get; set; }
        public double Double { get; set; }
        public float Single { get; set; }
    }

    [Fact]
    public void RandomNumbers_AreReadAsTheFrameworkReadsThem()
    {
        var random = new Random(1);
        var invariant = CultureInfo.InvariantCulture;
        var rows = Enumerable.Range(0, 40_000).Select(_ => new[]
        {
            (random.NextInt64() >> random.Next(64)).ToString(invariant),
            (random.Next(int.MinValue, int.MaxValue) >> random.Next(32)).ToString(invariant),
            CreateNumber(random, 28),
            CreateNumber(random, 40),
            CreateNumber(random, 25)
        }).ToArray();
        string csv = "Long,Int,Decimal,Double,Single\r\n" + string.Join("\r\n", rows.Select(row => string.Join(',', row)));

        var records = Csv.DeserializeRecords<Numbers>(csv).ToList();

        Assert.Equal(rows.Length, records.Count);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(long.Parse(rows[i][0], invariant), records[i].Long);
            Assert.Equal(int.Parse(rows[i][1], invariant), records[i].Int);
            Assert.Equal(decimal.GetBits(decimal.Parse(rows[i][2], invariant)), decimal.GetBits(records[i].Decimal));
            Assert.Equal(BitConverter.DoubleToInt64Bits(double.Parse(rows[i][3], invariant)), BitConverter.DoubleToInt64Bits(records[i].Double));
            Assert.Equal(BitConverter.SingleToInt32Bits(float.Parse(rows[i][4], invariant)), BitConverter.SingleToInt32Bits(records[i].Single));
        }
    }

    [Fact]
    public void NumbersHalfwayBetweenTwoDoubles_AreReadAsTheFrameworkReadsThem()
    {
        var random = new Random(1);
        string[] rows = [.. Enumerable.Range(0, 5_000).Select(_ =>
        {
            // An odd number of 54 bits, divided by a power of two that leaves few digits after the point.
            int decimals = random.Next(5);
            decimal halfway = (random.NextInt64(1L << 52, 1L << 53) * 2) + 1;
            return (halfway / (1 << decimals)).ToString("F" + decimals, CultureInfo.InvariantCulture);
        })];

        var records = Csv.DeserializeRecords<Numbers>("Double\n" + string.Join('\n', rows),
            new CsvRecordOptions { AllowMissingColumns = true }).ToList();

        Assert.Equal(rows.Select(row => double.Parse(row, CultureInfo.InvariantCulture)), records.Select(record => record.Double));
    }

    [GenerateBinder]
    public class Dates
    {
        [Parse(Format = "yyyy-MM-dd")]
        public DateTime DateTime { get; set; }
        [Parse(Format = "yyyy-MM-dd")]
        public DateOnly? DateOnly { get; set; }
    }

    [GenerateBinder]
    public class AnyDates
    {
        public DateTime DateTime { get; set; }
        public DateOnly? DateOnly { get; set; }
    }

    [Fact]
    public void IsoDates_AreReadAsTheFrameworkReadsThem()
    {
        var random = new Random(1);
        var invariant = CultureInfo.InvariantCulture;
        var texts = Enumerable.Range(0, 3_000).Select(_ => $"{random.Next(3) * random.Next(5000):D4}-{random.Next(14):D2}-{random.Next(33):D2}")
            .Concat(["0001-01-01", "9999-12-31", "1900-02-29", "2000-02-29", "2023-02-29", "2024-02-29", "2024-2-29", "2024/02/29", "02024-02-29"]).ToList();
        for (int i = 0; i < 10; i++)
        {
            foreach (char character in "/:-.0 a\u007F")
                texts.Add("2024-06-15".Remove(i, 1).Insert(i, character.ToString()));
        }

        foreach (string text in texts)
        {
            bool valid = DateTime.TryParseExact(text, "yyyy-MM-dd", invariant, DateTimeStyles.None, out DateTime expected);
            List<Dates> Read() => Csv.DeserializeRecords<Dates>($"DateTime,DateOnly\n{text},{text}").ToList();
            if (valid)
            {
                var record = Assert.Single(Read());
                Assert.Equal(expected, record.DateTime);
                Assert.Equal(DateOnly.FromDateTime(expected), record.DateOnly);
            }
            else
            {
                Assert.Throws<CsvException>(Read);
            }

            // Without a format, other texts are dates too.
            valid = DateTime.TryParse(text, invariant, DateTimeStyles.None, out expected) &
                DateOnly.TryParse(text, invariant, DateTimeStyles.None, out DateOnly expectedDate);
            List<AnyDates> ReadAny() => Csv.DeserializeRecords<AnyDates>($"DateTime,DateOnly\n{text},{text}").ToList();
            if (valid)
            {
                var record = Assert.Single(ReadAny());
                Assert.Equal((expected, expected.Kind), (record.DateTime, record.DateTime.Kind));
                Assert.Equal(expectedDate, record.DateOnly);
            }
            else
            {
                Assert.Throws<CsvException>(ReadAny);
            }
        }
    }

    private static string CreateNumber(Random random, int maxDigits)
    {
        int digits = random.Next(1, maxDigits + 1);
        int point = random.Next(-1, digits);
        var text = new StringBuilder(random.Next(3) == 0 ? "-" : "");
        for (int i = 0; i < digits; i++)
        {
            text.Append((char)('0' + random.Next(10)));
            if (i == point && i < digits - 1)
                text.Append('.');
        }

        return text.ToString();
    }

    internal static string CreateDocument(Random random)
    {
        string newLine = random.Next(3) == 0 ? "\r\n" : "\n";
        bool quotes = random.Next(2) == 0;
        bool damaged = random.Next(4) == 0;
        var text = new StringBuilder(HEADER).Append(newLine);
        int rows = random.Next(1, 60);
        for (int r = 0; r < rows; r++)
        {
            string[] fields =
            [
                CreateText(random, quotes), CreateNumber(random, 9), random.Next(3) == 0 ? "" : CreateNumber(random, 1),
                CreateNumber(random, 18), random.Next(3) == 0 ? "" : CreateNumber(random, 12), random.Next(2) == 0 ? "true" : "False",
                random.Next(3) == 0 ? "" : $"2024-{random.Next(1, 13):00}-{random.Next(1, 29):00}",
                new Guid(random.Next(), 1, 2, 3, 4, 5, 6, 7, 8, 9, 10).ToString(), CreateText(random, quotes)
            ];
            fields[1] = fields[1].Replace(".", "");
            if (quotes)
            {
                int quoted = random.Next(fields.Length * 2);
                if (quoted < fields.Length && !fields[quoted].StartsWith('"'))
                    fields[quoted] = $"\"{fields[quoted]}\"";
            }

            int count = damaged && random.Next(20) == 0 ? random.Next(1, 9) : fields.Length;
            if (damaged && random.Next(20) == 0)
                fields[random.Next(9)] = "?";
            text.AppendJoin(',', fields[..count]).Append(newLine);
        }

        return text.ToString();
    }

    private static string CreateText(Random random, bool quotes)
    {
        string text = new((char)('a' + random.Next(26)), random.Next(random.Next(4) == 0 ? 120 : 20));
        if (random.Next(15) == 0)
            text += "中é";
        return quotes && random.Next(2) == 0
            ? $"\"{text}{random.Next(5) switch { 0 => ",", 1 => "\"\"", 2 => "\r\n", 3 => "\"\"\"\"é", _ => "" }}\""
            : text;
    }

    private static string Read<T>(CsvRecordReader<T, Record> reader)
        where T : unmanaged, IEquatable<T>
    {
        var result = new StringBuilder();
        try
        {
            foreach (var record in reader)
                result.Append(record).Append('\n');
        }
        catch (CsvException exception)
        {
            result.Append(exception.ErrorCode).Append(exception.Message);
        }

        return result.ToString();
    }
}
