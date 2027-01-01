using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.JsonLines.Writing;
using HeroParser.Validation;
using Xunit;
using JsonlApi = HeroParser.Jsonl;

namespace HeroParser.Tests.JsonLines;

public enum ParityKind
{
    None,
    First,
    Second
}

public class ParityBase
{
    public int BaseNumber { get; set; }
}

/// <summary>A record with every kind of value that generated JSONL code reads and writes itself.</summary>
[GenerateBinder]
public class ParityRecord : ParityBase
{
    public int Int { get; set; }
    public long Long { get; set; }
    public short Short { get; set; }
    public sbyte SByte { get; set; }
    public byte Byte { get; set; }
    public ulong ULong { get; set; }
    public double Double { get; set; }
    public float Float { get; set; }
    public decimal Decimal { get; set; }
    public bool Bool { get; set; }
    public string? Text { get; set; } = "initial";
    public DateTime DateTime { get; set; }
    public DateTimeOffset Offset { get; set; }
    public Guid Guid { get; set; }
    public ParityKind Kind { get; set; }
    public int? NullableInt { get; set; } = 7;
    public decimal? NullableDecimal { get; set; }
    public DateTime? NullableDateTime { get; set; }
    public ParityKind? NullableKind { get; set; }
    public string? URLValue { get; set; }

    [JsonPropertyName("custom-name")]
    public string? Custom { get; set; }

    [JsonIgnore]
    public int Ignored { get; set; }
}

[GenerateBinder]
public class ParityRuleRecord
{
    [Validate(RangeMin = 0, RangeMax = 100)]
    public int Score { get; set; }
}

[GenerateBinder]
public class ParityDateRecord
{
    public string? Note { get; set; }
    public DateOnly Day { get; set; }
    public TimeOnly Time { get; set; }
    public TimeSpan Length { get; set; }
}

[JsonSerializable(typeof(ParityRecord))]
[JsonSerializable(typeof(ParityRuleRecord))]
internal partial class ParityContext : JsonSerializerContext;

/// <summary>
/// Generated code reads and writes common JSONL records without <see cref="JsonSerializer"/>. These tests hold it to the
/// serializer's values, bytes and failures.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlSerializerParityTests
{
    private const int RECORD_COUNT = 400;

    private static readonly string[] texts =
    [
        "", "a", "exactly8", "exactly16chars!!", "O'Brien & <b>\"x\"</b> + `t`", "中文字符串", "line\nbreak\ttab\\", "emoji 😀",
        "\ud800 lone surrogate", "\u007f", "\u0001", "\u2028", "a long plain string that ends with a quote, after 32 characters\""
    ];

    private static readonly string[] values =
    [
        "null", "true", "1", "-1", "01", "1.0", "1e3", "-", "1.", "99999999999999999999", "-2147483649", "256", "\"12\"", "\"\"",
        "{}", "[1,{\"b\":\"\\u0041\"}]", "\"\\u00e9\\n\"", "\"\\x\"", "\"\\ud800\"", "\"2024-02-30T00:00:00\"", "\"2024-02-29\"",
        "\"2024-02-29T10:11:12.1234567Z\"", "\"2024-02-29T10:11:12+05:30\"", "\"First\"", "\"0f8fad5b-d9cb-469f-a165-70867728950e\"",
        "tru", "\"open", "79228162514264337593543950336", "-0.0", "1.10", "1E400", "9007199254740993", "0.30000000000000004"
    ];

    private static readonly string[] names =
    [
        "Int", "int", "Long", "Double", "double", "Float", "Decimal", "Bool", "Text", "text", "DateTime", "Offset", "Guid", "Kind",
        "NullableInt", "nullableInt", "NullableKind", "URLValue", "urlValue", "custom-name", "BaseNumber", "Byte", "unknown", "\\u0049nt", ""
    ];

    private static readonly ParityContext describingContext =
        new(new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals });

    public static TheoryData<string> OptionNames => ["default", "camel", "snake", "web", "relaxed", "stringEnum", "ignoreNull"];

    private static ParityContext CreateContext(string name)
    {
        var options = new JsonSerializerOptions(name == "web" ? JsonSerializerDefaults.Web : JsonSerializerDefaults.General);
        if (name == "camel")
            options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        else if (name == "snake")
            options.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        else if (name == "relaxed")
            options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        else if (name == "stringEnum")
            options.Converters.Add(new JsonStringEnumConverter<ParityKind>());
        else if (name == "ignoreNull")
            options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        return new ParityContext(options);
    }

    private static ParityRecord CreateRecord(Random random)
    {
        string text() => texts[random.Next(texts.Length)];
        decimal number() => new(random.Next(), random.Next(3) == 0 ? random.Next() : 0, random.Next(5) == 0 ? random.Next() : 0, random.Next(2) == 0, (byte)random.Next(29));
        DateTime date() => new(random.NextInt64(DateTime.MaxValue.Ticks) / 100_000 * 100_000 + random.Next(2), (DateTimeKind)random.Next(3));

        return new ParityRecord
        {
            BaseNumber = random.Next(),
            Int = random.Next(3) == 0 ? int.MinValue : random.Next(1000),
            Long = random.NextInt64(long.MinValue, long.MaxValue),
            Short = (short)random.Next(short.MinValue, short.MaxValue),
            SByte = (sbyte)random.Next(sbyte.MinValue, sbyte.MaxValue),
            Byte = (byte)random.Next(256),
            ULong = random.Next(3) == 0 ? ulong.MaxValue : (ulong)random.NextInt64(),
            Double = random.Next(2) == 0 ? random.NextDouble() * Math.Pow(10, random.Next(-30, 30)) : random.Next(1000) / 8.0,
            Float = random.NextSingle() * 1000,
            Decimal = number(),
            Bool = random.Next(2) == 0,
            Text = random.Next(6) == 0 ? null : text(),
            DateTime = date(),
            Offset = new DateTimeOffset(2024, 2, 29, 1, 2, 3, random.Next(1000), TimeSpan.FromMinutes(random.Next(-840, 841))),
            Guid = new Guid(random.Next(), 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
            Kind = (ParityKind)random.Next(-1, 4),
            NullableInt = random.Next(2) == 0 ? null : random.Next(),
            NullableDecimal = random.Next(2) == 0 ? null : number(),
            NullableDateTime = random.Next(2) == 0 ? null : date(),
            NullableKind = random.Next(2) == 0 ? null : ParityKind.Second,
            URLValue = text(),
            Custom = text(),
            Ignored = 5
        };
    }

    private static string CreateLine(Random random)
    {
        var line = new StringBuilder("{");
        int members = random.Next(5);
        for (int i = 0; i < members; i++)
        {
            line.Append(i == 0 ? "" : random.Next(3) == 0 ? " , " : ",");
            line.Append('"').Append(names[random.Next(names.Length)]).Append(random.Next(3) == 0 ? "\" : " : "\":");
            line.Append(values[random.Next(values.Length)]);
        }
        return line.Append(random.Next(12) == 0 ? "} x" : "}").ToString();
    }

    [Theory]
    [MemberData(nameof(OptionNames))]
    public void Write_GivesTheSerializersBytes(string optionName)
    {
        var typeInfo = CreateContext(optionName).ParityRecord;
        var random = new Random(1);
        ParityRecord[] records = [.. Enumerable.Range(0, RECORD_COUNT).Select(_ => CreateRecord(random))];
        string expected = string.Join('\n', records.Select(r => JsonSerializer.Serialize(r, typeInfo)));

        var options = new JsonlWriteOptions { SerializerOptions = typeInfo.Options };

        Assert.Equal(expected, JsonlApi.WriteToText(records, typeInfo, options));
        Assert.Equal(expected, JsonlApi.WriteToText(records, options));
    }

    [Theory]
    [MemberData(nameof(OptionNames))]
    public void Read_GivesTheSerializersRecordOrFails(string optionName)
    {
        var typeInfo = CreateContext(optionName).ParityRecord;
        var random = new Random(2);
        for (int i = 0; i < RECORD_COUNT * 5; i++)
        {
            string line = i % 10 == 0 ? JsonSerializer.Serialize(CreateRecord(random), typeInfo) : CreateLine(random);
            byte[] utf8 = Encoding.UTF8.GetBytes(line);

            SerializerTimeout.Retry(() => Assert.Equal(ReadWithSerializer(), ReadWithHeroParser()));

            string ReadWithSerializer()
            {
                try
                {
                    return Describe(JsonSerializer.Deserialize(utf8, typeInfo)!);
                }
                catch (JsonException)
                {
                    return "failed: " + line;
                }
                catch (InvalidOperationException)
                {
                    return "failed: " + line;
                }
            }

            string ReadWithHeroParser()
            {
                try
                {
                    return Describe(Assert.Single(JsonlApi.DeserializeRecordsFromBytes(utf8, typeInfo)));
                }
                catch (JsonlException ex) when (!SerializerTimeout.IsCauseOf(ex))
                {
                    return "failed: " + line;
                }
            }
        }
    }

    /// <summary>Text that tells apart values that are equal but not the same, such as 1.0 and 1.00.</summary>
    private static string Describe(ParityRecord record)
        => JsonSerializer.Serialize(record, describingContext.ParityRecord) + record.DateTime.Kind + record.NullableDateTime?.Kind;

    [Fact]
    public void Write_LoneSurrogate_IsReplacedAsBySerializer()
    {
        var record = new ParityRecord { Text = "a\ud800b" };

        string text = JsonlApi.WriteToText([record], ParityContext.Default.ParityRecord);

        Assert.Equal(JsonSerializer.Serialize(record, ParityContext.Default.ParityRecord), text);
        Assert.Contains("\"a\\uFFFDb\"", text);
    }

    [Fact]
    public void Write_ObsoleteIgnoreNullValues_IsRespected()
    {
#pragma warning disable SYSLIB0020 // The obsolete option still works in the serializer.
        var options = new JsonSerializerOptions { IgnoreNullValues = true };
#pragma warning restore SYSLIB0020

        AssertDatesAreWrittenAsBySerializer(options);
    }

    [Fact]
    public void Write_EncoderThatEscapesPunctuation_AlsoEscapesDatesAndTimes()
        => AssertDatesAreWrittenAsBySerializer(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRange.Create('A', 'z'))
        });

    private static void AssertDatesAreWrittenAsBySerializer(JsonSerializerOptions options)
    {
        var record = new ParityDateRecord { Day = new(2024, 2, 29), Time = new(1, 2, 3), Length = TimeSpan.FromMinutes(-90) };

        string text = JsonlApi.WriteToText([record], new JsonlWriteOptions { SerializerOptions = options });

        Assert.Equal(JsonSerializer.Serialize(record, options), text);
    }

    [Fact]
    public void Write_NaN_SkipsTheRecordWithoutPartialOutput()
    {
        ParityRecord[] records = [new() { Int = 1 }, new() { Int = 2, Double = double.NaN }, new() { Int = 3 }];
        var options = new JsonlWriteOptions { OnError = (_, _) => JsonlSerializeErrorAction.SkipRecord };

        string text = JsonlApi.WriteToText(records, ParityContext.Default.ParityRecord, options);

        Assert.Equal(JsonlApi.WriteToText([records[0], records[2]], ParityContext.Default.ParityRecord), text);
    }

    [Fact]
    public void Read_WithTypeInfo_ReportsRuleErrorsWithRowNumber()
    {
        var exception = Assert.Throws<ValidationException>(
            () => JsonlApi.DeserializeRecords("{\"Score\":1}\n{\"Score\":101}", ParityContext.Default.ParityRuleRecord).ToList());

        ValidationError error = Assert.Single(exception.Errors);
        Assert.Equal(2, error.RowNumber);
        Assert.Equal("Field 'Score' value 101 exceeds maximum 100.", error.Message);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(100, true)]
    [InlineData(-1, false)]
    [InlineData(101, false)]
    public void Rules_AreEnforcedInBothDirections(int score, bool isValid)
    {
        var typeInfo = ParityContext.Default.ParityRuleRecord;
        string line = $"{{\"Score\":{score}}}";

        var readError = Record.Exception(() => JsonlApi.DeserializeRecords(line, typeInfo).ToList());
        var writeError = Record.Exception(() => JsonlApi.WriteToText([new ParityRuleRecord { Score = score }], typeInfo));

        Assert.Equal(isValid, readError is null);
        Assert.Equal(isValid, writeError is null);
    }

    [Fact]
    public void ReadText_GivesTheSameRecordsAsItsBytes()
    {
        var random = new Random(4);
        var text = new StringBuilder();
        while (text.Length < 60_000)
        {
            string value = random.Next(5) switch { 0 => "😀", 1 => "中文", 2 => "\ud800", 3 => "\udc00é", _ => new string('x', random.Next(9)) };
            text.Append("{\"Text\":\"").Append(value).Append("\"}\n");
        }
        string jsonl = text.ToString();

        var expected = JsonlApi.DeserializeRecordsFromBytes<ParityRecord>(Encoding.UTF8.GetBytes(jsonl)).Select(r => r.Text);

        Assert.Equal(expected, JsonlApi.DeserializeRecords<ParityRecord>(jsonl).Select(r => r.Text));
    }

    [Fact]
    public void ReadAndWrite_AllocateNothingPerRecordBeyondTheRecord()
    {
        var typeInfo = ParityContext.Default.ParityRuleRecord;
        long small = Measure(100);
        long large = Measure(1_100);

        // Each record is an object with one int: 24 bytes on 64-bit. The rest is a fixed cost.
        Assert.InRange(large - small, 0, 1_000 * 24 + 2_000);

        long Measure(int count)
        {
            var records = Enumerable.Range(0, count).Select(i => new ParityRuleRecord { Score = i % 100 }).ToArray();
            var stream = new MemoryStream(count * 32);
            long lowest = long.MaxValue;
            long sum = 0;
            for (int i = 0; i < 20; i++)
            {
                stream.SetLength(0);
                long before = GC.GetAllocatedBytesForCurrentThread();
                JsonlApi.WriteToStream(stream, records, options: null, typeInfo);
                stream.Position = 0;
                foreach (ParityRuleRecord record in JsonlApi.Read<ParityRuleRecord>().FromStream(stream, typeInfo))
                    sum += record.Score;
                lowest = Math.Min(lowest, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            Assert.Equal(20L * records.Sum(r => r.Score), sum);
            return lowest;
        }
    }

    [Fact]
    public void ReadStream_ReleasesAnOwnedStreamAfterTheLastRecord()
    {
        var stream = new MemoryStream("{\"Score\":1}"u8.ToArray());

        Assert.Single(JsonlApi.Read<ParityRuleRecord>().FromStream(stream, leaveOpen: false).ToList());

        Assert.False(stream.CanRead);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100_000)]
    public async Task ReadStreamAsync_GivesTheSameRecordsForAnyReadSize(int readSize)
    {
        var random = new Random(3);
        ParityRecord[] records = [.. Enumerable.Range(0, 300).Select(_ => CreateRecord(random))];
        byte[] utf8 = Encoding.UTF8.GetBytes(JsonlApi.WriteToText(records, new JsonlWriteOptions { NewLine = "\r\n" }));
        var actual = new List<string>();

        await foreach (ParityRecord record in JsonlApi.Read<ParityRecord>()
            .FromStreamAsync(new SlowStream(utf8, readSize), leaveOpen: false, TestContext.Current.CancellationToken))
        {
            actual.Add(Describe(record));
        }

        Assert.Equal(JsonlApi.DeserializeRecordsFromBytes<ParityRecord>(utf8).Select(Describe), actual);
        Assert.Equal(records.Length, actual.Count);
    }

    [Fact]
    public async Task ReadStreamAsync_TooLongLine_FailsWithoutWaitingForItsEnd()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes("{\"Int\":1}\n" + new string(' ', 50));
        var stream = new SlowStream(utf8, 1000) { FailsAtEnd = true };
        var read = JsonlApi.Read<ParityRecord>().WithMaxLineSize(20).FromStreamAsync(stream, leaveOpen: true, TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<JsonlException>(async () =>
        {
            await foreach (ParityRecord record in read)
                Assert.Equal(1, record.Int);
        });

        Assert.Equal(JsonlErrorCode.LineTooLong, exception.ErrorCode);
    }

    [Fact]
    public void ReadStream_LineOfTheMaximumLength_IsAcceptedWithCarriageReturn()
    {
        const int MAX_LINE = 20_000;
        string line = "{\"Text\":\"" + new string('x', MAX_LINE - 11) + "\"}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(line + "\r\n" + line + "\r\n"));

        using var reader = JsonlApi.Read<ParityRecord>().WithMaxLineSize(MAX_LINE).FromStream(stream);

        int count = 0;
        foreach (ParityRecord record in reader)
        {
            Assert.Equal(MAX_LINE - 11, record.Text!.Length);
            count++;
        }
        Assert.Equal(2, count);
    }

    /// <summary>A stream that returns a few bytes for each read.</summary>
    private sealed class SlowStream(byte[] data, int readSize) : Stream
    {
        private int position;

        public bool FailsAtEnd { get; init; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int length = Math.Min(Math.Min(count, readSize), data.Length - position);
            if (length == 0 && FailsAtEnd)
                throw new IOException("The stream was read past the failing line.");
            data.AsSpan(position, length).CopyTo(buffer.AsSpan(offset));
            position += length;
            return length;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
