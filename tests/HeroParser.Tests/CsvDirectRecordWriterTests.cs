using System.Globalization;
using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Mapping;
using HeroParser.SeparatedValues.Writing;
using HeroParser.Validation;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Generated writers now run under default options, so their output must equal that of the property accessors.
/// A record writer made with its public constructor always uses the accessors.
/// </summary>
[Collection("AsyncWriterTests")]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvDirectRecordWriterTests
{
    public enum Level { Low, High = 7 }

    [GenerateBinder]
    public class EveryType
    {
        public int Int { get; set; }
        public long? Long { get; set; }
        public string? Text { get; set; }
        public decimal Decimal { get; set; }
        public double Double { get; set; }
        public bool Bool { get; set; }
        public bool? MaybeBool { get; set; }
        public DateTime When { get; set; }
        [Parse(Format = "yyyy-MM-dd")]
        public DateTime Day { get; set; }
        [Parse(Format = "dd/MM/yyyy")]
        public DateOnly? Date { get; set; }
        public TimeOnly Time { get; set; }
        public TimeSpan Span { get; set; }
        public DateTimeOffset Offset { get; set; }
        public Guid Guid { get; set; }
        public Level Level { get; set; }
        public Level? MaybeLevel { get; set; }
        public char Char { get; set; }
        public byte[]? Bytes { get; set; }
        public Uri? Uri { get; set; }
    }

    [GenerateBinder]
    public class FormattedEnum
    {
        [Parse(Format = "D")]
        public Level Level { get; set; }
    }

    [GenerateBinder]
    public class FailingGetter
    {
        public int Id { get; set; }
        public int Value => Id == 2 ? throw new InvalidOperationException("boom") : Id;
    }

    [GenerateBinder]
    public class Checked
    {
        [Validate(NotEmpty = true)]
        public string Name { get; set; } = "";
    }

    private static readonly EveryType[] records =
    [
        new()
        {
            Int = -5, Long = long.MinValue, Text = "a,\"b\"\r\nc", Decimal = -1234.5m, Double = double.NaN, Bool = true, MaybeBool = false,
            When = new(2026, 12, 29, 1, 2, 3), Day = new(2026, 1, 2), Date = new(2024, 2, 29), Time = new(4, 5, 6), Span = TimeSpan.FromSeconds(-90061),
            Offset = new(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(-3)), Guid = new("0f8fad5b-d9cb-469f-a165-70867728950e"),
            Level = Level.High, MaybeLevel = Level.Low, Char = ',', Bytes = [251, 255], Uri = new("https://example.com/a?b=1,2")
        },
        new() { Text = "=SUM(A1)", Double = double.NegativeInfinity, Char = '=', Bytes = [] },
        new() { Text = "", Double = 1e300, Char = 'x', Decimal = 0.10m }
    ];

    public static TheoryData<string> OptionNames => [.. options.Keys];

    private static readonly Dictionary<string, CsvWriteOptions> options = new()
    {
        ["default"] = new(),
        ["semicolon German"] = new() { Delimiter = ';', Culture = CultureInfo.GetCultureInfo("de-DE") },
        ["comma German"] = new() { Culture = CultureInfo.GetCultureInfo("de-DE") },
        ["Thai calendar"] = new() { Culture = CultureInfo.GetCultureInfo("th-TH") },
        ["no protection"] = new() { InjectionProtection = CsvInjectionProtection.None },
        ["tab protection"] = new() { InjectionProtection = CsvInjectionProtection.EscapeWithTab },
        ["sanitize"] = new() { InjectionProtection = CsvInjectionProtection.Sanitize },
        ["dangerous T and digits"] = new() { AdditionalDangerousChars = new HashSet<char> { 'T', '2' } },
        ["dangerous digit"] = new() { AdditionalDangerousChars = new HashSet<char> { '2' } },
        ["always quote"] = new() { QuoteStyle = QuoteStyle.Always },
        ["never quote"] = new() { QuoteStyle = QuoteStyle.Never },
        ["null text"] = new() { NullValue = "NULL" },
        ["number format"] = new() { NumberFormat = "F3" },
        ["date formats"] = new()
        {
            DateTimeFormat = "yyyy-MM-dd HH:mm:ss",
            DateOnlyFormat = "yyyyMMdd",
            TimeOnlyFormat = "HH:mm",
            TimeSpanFormat = "c"
        },
        ["delimiter in dates"] = new() { Delimiter = '-' },
        ["delimiter in booleans"] = new() { Delimiter = 'r' },
        ["digit quote"] = new() { Quote = '0' },
        ["large field limit"] = new() { MaxFieldSize = 100 },
        ["small field limit"] = new() { MaxFieldSize = 4 },
        ["exact column limit"] = new() { MaxColumnCount = 19 },
        ["small column limit"] = new() { MaxColumnCount = 18 },
        ["lenient"] = new() { ValidationMode = ValidationMode.Lenient }
    };

    [Theory]
    [MemberData(nameof(OptionNames))]
    public async Task GeneratedWriter_WritesWhatTheAccessorsWrite(string name)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var direct = options[name];

        string expected = await CaptureAsync(() => ValueTask.FromResult(WriteWithAccessors(records, direct)));
        Assert.Equal(expected, await CaptureAsync(() => ValueTask.FromResult(Csv.WriteToText(records, direct))));

        Assert.Equal(expected, await CaptureAsync(() => WriteAsync(direct)));
        Assert.Equal(expected, await CaptureAsync(() => WriteAsync(direct with { OnSerializeError = _ => SerializeErrorAction.Throw })));

        async ValueTask<string> WriteAsync(CsvWriteOptions selected)
        {
            using var stream = new MemoryStream();
            await Csv.WriteToStreamAsync(stream, records, selected, new UTF8Encoding(false), cancellationToken: cancellationToken);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
    }

    [Theory]
    [InlineData(ValidationMode.Strict)]
    [InlineData(ValidationMode.Lenient)]
    public void EnumFormat_IsApplied(ValidationMode mode)
        => Assert.Equal("Level\r\n7\r\n", Csv.WriteToText<FormattedEnum>([new() { Level = Level.High }], new() { ValidationMode = mode }));

    [Fact]
    public void ValidationRules_StillApplyByDefault()
        => Assert.Throws<ValidationException>(() => Csv.WriteToText<Checked>([new()]));

    [Fact]
    public async Task FailingGetter_IsNamedAndItsRowIsNotWritten()
    {
        FailingGetter[] rows = [new() { Id = 1 }, new() { Id = 2 }];

        using var stream = new MemoryStream();
        var error = Assert.Throws<CsvException>(() => Csv.WriteToStream(stream, rows));
        AssertFailure(error, stream);

        using var asyncStream = new MemoryStream();
        error = await Assert.ThrowsAsync<CsvException>(
            async () => await Csv.WriteToStreamAsync(asyncStream, rows, cancellationToken: TestContext.Current.CancellationToken));
        AssertFailure(error, asyncStream);

        static void AssertFailure(CsvException error, MemoryStream stream)
        {
            Assert.Contains("Row 3, Column 2: Failed to get value for member 'Value': boom", error.Message);
            Assert.IsType<InvalidOperationException>(error.InnerException);
            Assert.EndsWith("Id,Value\r\n1,1\r\n", Encoding.UTF8.GetString(stream.ToArray()));
        }
    }

    [Theory]
    [InlineData(SerializeErrorAction.SkipRow, "Id,Value\r\n1,1\r\n3,3\r\n")]
    [InlineData(SerializeErrorAction.WriteNull, "Id,Value\r\n1,1\r\n2,NULL\r\n3,3\r\n")]
    public async Task ErrorHandler_IsCalledOnceForAFailingGetter(SerializeErrorAction action, string expected)
    {
        FailingGetter[] rows = [new() { Id = 1 }, new() { Id = 2 }, new() { Id = 3 }];
        var errors = new List<(int Row, int Column, string Member)>();
        var handled = new CsvWriteOptions
        {
            NullValue = "NULL",
            OnSerializeError = context =>
            {
                errors.Add((context.Row, context.Column, context.MemberName));
                return action;
            }
        };

        Assert.Equal(expected, Csv.WriteToText(rows, handled));
        using var stream = new MemoryStream();
        await Csv.WriteToStreamAsync(stream, rows, handled, new UTF8Encoding(false), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(expected, Encoding.UTF8.GetString(stream.ToArray()));
        Assert.Equal([(3, 2, "Value"), (3, 2, "Value")], errors);
    }

    [GenerateBinder]
    public class Ranges
    {
        [Validate(RangeMin = -5, RangeMax = 10)] public int Int { get; set; }
        [Validate(RangeMax = 1e18)] public long Long { get; set; }
        [Validate(RangeMin = 0.1)] public decimal Decimal { get; set; } = 1;
        [Validate(RangeMin = -1, RangeMax = 1)] public double Double { get; set; }
        [Validate(RangeMin = 1)] public int? Maybe { get; set; }
        [Validate(RangeMin = 3)] public uint Other { get; set; } = 3;
    }

    [Fact]
    public void RangeRules_GiveTheSameErrorsAsTheAccessors()
    {
        Ranges[] rows =
        [
            new(), new() { Int = -6 }, new() { Int = 11 }, new() { Long = long.MaxValue }, new() { Decimal = 0.0999999999999999999999m }, new() { Decimal = 0.1m },
            new() { Double = 1.5 }, new() { Double = double.NaN }, new() { Maybe = 0 }, new() { Maybe = 1 }, new() { Other = 2 },
            new() { Int = 99, Double = -2 }
        ];

        int failures = 0;
        foreach (var row in rows)
        {
            string expected = Capture(() => WriteWithAccessors([new Ranges(), row], new CsvWriteOptions()), ref failures);
            Assert.Equal(expected, Capture(() => Csv.WriteToText([new Ranges(), row]), ref failures));
        }

        Assert.Equal(16, failures);

        static string Capture(Func<string> write, ref int failures)
        {
            try
            {
                return write();
            }
            catch (ValidationException error)
            {
                failures++;
                return string.Join('\n', error.Errors);
            }
        }
    }

    [Fact]
    public void ValidationError_NamesTheRow()
    {
        var error = Assert.Throws<ValidationException>(() => Csv.WriteToText<Checked>([new() { Name = "a" }, new()]));

        var failure = Assert.Single(error.Errors);
        Assert.Equal(3, failure.RowNumber);
        Assert.Equal("NotEmpty", failure.Rule);
    }

    [Theory]
    [InlineData(ValidationMode.Strict)]
    [InlineData(ValidationMode.Lenient)]
    public void Map_ChoosesTheColumns(ValidationMode mode)
    {
        var map = new CsvMap<EveryType>();
        map.Map(r => r.Text, column => column.Name("Renamed"));

        string csv = Csv.Write<EveryType>().WithMap(map).WithValidationMode(mode).ToText([new() { Text = "only" }]);

        Assert.Equal("Renamed\r\nonly\r\n", csv);
    }

    [Fact]
    public async Task ManyRows_CrossTheBufferBoundaryUnchanged()
    {
        var rows = Enumerable.Range(0, 3000).Select(i => new EveryType { Int = i, Text = new string('é', i % 700), Day = DateTime.UnixEpoch.AddDays(i) }).ToList();

        string expected = WriteWithAccessors(rows, new CsvWriteOptions());
        Assert.Equal(expected, Csv.WriteToText(rows));

        using var stream = new MemoryStream();
        await Csv.WriteToStreamAsync(
            stream, rows, encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(expected, Encoding.UTF8.GetString(stream.ToArray()));
    }

    private static string WriteWithAccessors<T>(IEnumerable<T> rows, CsvWriteOptions selected)
    {
        using var text = new StringWriter();
        using (var writer = new CsvStreamWriter(text, selected, leaveOpen: true))
            new CsvRecordWriter<T>(selected).WriteRecords(writer, rows);
        return text.ToString();
    }

    private static async Task<string> CaptureAsync(Func<ValueTask<string>> write)
    {
        try
        {
            return await write();
        }
        catch (CsvException ex)
        {
            return ex.ErrorCode + ": " + ex.Message;
        }
    }
}
