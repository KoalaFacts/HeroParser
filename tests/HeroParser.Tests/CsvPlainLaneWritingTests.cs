using System.Globalization;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Records are written in a short way, many in one step, when their values and the options allow it. The output must be
/// that of the property accessors.
/// </summary>
[Collection("AsyncWriterTests")]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPlainLaneWritingTests
{
    [GenerateBinder]
    public class Record
    {
        public string? Name { get; set; }
        public int Id { get; set; }
        public long? Count { get; set; }
        public double Ratio { get; set; }
        public decimal Price { get; set; }
        public bool Active { get; set; }
        public DateTime Day { get; set; }
        public Guid Key { get; set; }
    }

    public static TheoryData<string> OptionNames => [.. options.Keys];

    private static readonly Dictionary<string, CsvWriteOptions> options = new()
    {
        ["default"] = new(),
        ["semicolon and LF"] = new() { Delimiter = ';', NewLine = "\n" },
        ["long line ending"] = new() { NewLine = "\r\n\r\n" },
        ["single quote"] = new() { Quote = '\'' },
        ["digit as delimiter"] = new() { Delimiter = '1' },
        ["null text"] = new() { NullValue = "NULL" },
        ["null text with a comma"] = new() { NullValue = "a,b" },
        ["always quote"] = new() { QuoteStyle = QuoteStyle.Always },
        ["never quote"] = new() { QuoteStyle = QuoteStyle.Never },
        ["no protection"] = new() { InjectionProtection = CsvInjectionProtection.None },
        ["sanitize"] = new() { InjectionProtection = CsvInjectionProtection.Sanitize },
        ["dangerous letters"] = new() { AdditionalDangerousChars = new HashSet<char> { 'a', '7', '中' } },
        ["number format"] = new() { NumberFormat = "F3" },
        ["culture"] = new() { Culture = CultureInfo.GetCultureInfo("de-DE") },
        ["date format"] = new() { DateTimeFormat = "dd, MM yyyy" }
    };

    [Theory]
    [MemberData(nameof(OptionNames))]
    public async Task RandomRecords_GiveTheOutputOfTheAccessors(string name)
    {
        var writeOptions = options[name];
        for (int seed = 0; seed < 30; seed++)
        {
            var random = new Random(seed);
            Record[] records = [.. Enumerable.Range(0, random.Next(1, 700)).Select(_ => CreateRecord(random))];
            string expected = WriteWithAccessors(records, writeOptions);

            Assert.Equal(expected, Csv.WriteToText(records, writeOptions));
            Assert.Equal(expected, Csv.WriteToText(records.ToList(), writeOptions));
            Assert.Equal(expected, Csv.WriteToText(records.Select(record => record), writeOptions));
            Assert.Equal(expected, await WriteAsync(records, writeOptions));
            Assert.Equal(expected, await WriteAsync(records.Select(record => record), writeOptions));
        }
    }

    [Fact]
    public void RandomNumbers_AreWrittenAsTheFrameworkWritesThem()
    {
        var random = new Random(1);
        Number[] numbers = [.. Enumerable.Range(0, 60_000).Select(_ => new Number
        {
            Long = random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64),
            Decimal = new decimal(random.Next(), random.Next(3) == 0 ? random.Next() : 0, random.Next(9) == 0 ? random.Next() : 0, random.Next(2) == 0, (byte)random.Next(29)),
            Double = random.Next(3) switch
            {
                0 => BitConverter.Int64BitsToDouble(random.NextInt64()),
                1 => Math.Round((random.NextDouble() * 2000) - 1000, random.Next(16)),
                _ => random.NextDouble() * Math.Pow(10, random.Next(-8, 18))
            }
        })];
        Number[] edges =
        [
            new() { Long = long.MinValue, Decimal = decimal.MinValue, Double = double.MinValue },
            new() { Long = long.MaxValue, Decimal = decimal.MaxValue, Double = double.Epsilon },
            new() { Long = 0, Decimal = 0.0000m, Double = -0.0 },
            new() { Long = -1, Decimal = -0.0m, Double = 1e15 },
            new() { Long = 10, Decimal = 1.10m, Double = 0.0001 }
        ];
        // The distance to the next double, or the number of digits, changes at these values.
        var steps = Enumerable.Range(-14, 64).Select(e => Math.Pow(2, e)).Concat(Enumerable.Range(-5, 21).Select(e => Math.Pow(10, e)))
            .SelectMany(value => new[] { Math.BitDecrement(value), value, Math.BitIncrement(value), value * 1.1 })
            .Select(value => new Number { Double = value });
        numbers = [.. edges, .. steps, .. numbers];

        string[] lines = Csv.WriteToText(numbers, new CsvWriteOptions { WriteHeader = false, NewLine = "\n" }).Split('\n');

        for (int i = 0; i < numbers.Length; i++)
            Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"{numbers[i].Long},{numbers[i].Decimal},{numbers[i].Double}"), lines[i]);
    }

    [GenerateBinder]
    public class Number
    {
        public long Long { get; set; }
        public decimal Decimal { get; set; }
        public double Double { get; set; }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100)]
    public void Progress_IsReportedAtTheSameRowsForEverySource(int interval)
    {
        Record[] records = [.. Enumerable.Range(0, 250).Select(i => CreateRecord(new Random(i)))];

        Assert.Equal(Report(records.Select(record => record)), Report(records));

        List<(long, long)> Report(IEnumerable<Record> source)
        {
            var reports = new Reports();
            Csv.WriteToText(source, new CsvWriteOptions { WriteProgress = reports, WriteProgressIntervalRows = interval });
            return reports.Values;
        }
    }

    private sealed class Reports : IProgress<CsvWriteProgress>
    {
        internal List<(long, long)> Values { get; } = [];
        public void Report(CsvWriteProgress value) => Values.Add((value.RowsWritten, value.BytesWritten));
    }

    [Fact]
    public void MaxRowCount_StopsArraysAsItStopsOtherSources()
    {
        Record[] records = [.. Enumerable.Range(0, 20).Select(i => CreateRecord(new Random(i)))];
        var limited = new CsvWriteOptions { MaxRowCount = 10 };

        var expected = Assert.Throws<CsvException>(() => Csv.WriteToText(records.Select(record => record), limited));
        var actual = Assert.Throws<CsvException>(() => Csv.WriteToText(records, limited));

        Assert.Equal(CsvErrorCode.TooManyRows, actual.ErrorCode);
        Assert.Equal(expected.Message, actual.Message);
        Assert.NotEmpty(Csv.WriteToText(records[..10], limited));
    }

    [Fact]
    public void MissingRecords_AreWrittenAsForOtherSources()
    {
        Record[] records = [CreateRecord(new Random(1)), null!, CreateRecord(new Random(2)), null!, null!, CreateRecord(new Random(3))];
        Assert.Equal(Csv.WriteToText(records.Select(record => record)), Csv.WriteToText(records));
    }

    [GenerateBinder]
    public class Failing
    {
        public int Id { get; set; }
        public int Value => Id % 5 == 3 ? throw new InvalidOperationException("no value") : Id;
    }

    [Fact]
    public void FailingGetter_SkipsOnlyItsRow()
    {
        Failing[] records = [.. Enumerable.Range(0, 300).Select(i => new Failing { Id = i })];
        var rows = new List<int>();
        string text = Csv.WriteToText(records, new CsvWriteOptions
        {
            WriteHeader = false,
            NewLine = "\n",
            OnSerializeError = context =>
            {
                rows.Add(context.Row);
                return SerializeErrorAction.SkipRow;
            }
        });

        Assert.Equal(records.Where(r => r.Id % 5 != 3).Select(r => $"{r.Id},{r.Id}"), text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(60, rows.Count);
        Assert.Equal(5, rows[1] - rows[0]);
        Assert.Throws<CsvException>(() => Csv.WriteToText(records));
    }

    [Fact]
    public void FailingOutput_IsNotTakenForAFailingRecord()
    {
        Record[] records = [.. Enumerable.Range(0, 5_000).Select(i => CreateRecord(new Random(i)))];
        using var output = new FailingOnce();
        Assert.Throws<IOException>(() => Csv.WriteToStream(output, records));
    }

    private sealed class FailingOnce : MemoryStream
    {
        private bool failed;

        public override void Write(ReadOnlySpan<byte> buffer) => Fail();

        public override void Write(byte[] buffer, int offset, int count) => Fail();

        private void Fail()
        {
            if (failed)
                return;
            failed = true;
            throw new IOException("disk full");
        }
    }

    private static Record CreateRecord(Random random) => new()
    {
        Name = random.Next(12) switch
        {
            0 => null,
            1 => "",
            2 => "=1+1",
            3 => "-x",
            4 => "+1",
            5 => "a,b;c",
            6 => "say \"it's\"",
            7 => "two\r\nlines" + new string('b', random.Next(60)),
            8 => new string('中', random.Next(1, 40)),
            9 when random.Next(20) == 0 => new string('x', random.Next(50_000)) + "\"",
            _ => new string((char)('a' + random.Next(26)), random.Next(1, 70))
        },
        Id = random.Next(int.MinValue, int.MaxValue) >> random.Next(32),
        Count = random.Next(3) == 0 ? null : random.NextInt64() >> random.Next(63),
        Ratio = random.Next(1_000_000) / 64.0,
        Price = new decimal(random.Next(), 0, 0, random.Next(2) == 0, (byte)random.Next(10)),
        Active = random.Next(2) == 0,
        Day = DateTime.UnixEpoch.AddMinutes(random.Next()),
        Key = new Guid(random.Next(), 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)
    };

    // A record writer made with its public constructor always uses the property accessors.
    private static string WriteWithAccessors(Record[] records, CsvWriteOptions writeOptions)
    {
        using var text = new StringWriter();
        using (var writer = new CsvStreamWriter(text, writeOptions, leaveOpen: true))
            new CsvRecordWriter<Record>(writeOptions).WriteRecords(writer, records);

        return text.ToString();
    }

    private static async Task<string> WriteAsync(IEnumerable<Record> records, CsvWriteOptions writeOptions)
    {
        using var stream = new MemoryStream();
        await Csv.WriteToStreamAsync(stream, records, writeOptions, new System.Text.UTF8Encoding(false), cancellationToken: TestContext.Current.CancellationToken);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
