using System.Globalization;
using System.IO.Compression;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Mapping;
using HeroParser.FixedWidths.Writing;
using HeroParser.Validation;
using Xunit;

namespace HeroParser.Tests.FixedWidths;

/// <summary>
/// Generated writers now run under default options, so their output must equal that of the property accessors.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class FixedWidthDirectRecordWriterTests
{
    public enum Level { Low, High = 7 }

    [GenerateBinder]
    public class EveryType
    {
        [PositionalMap(Start = 0, Length = 8, Alignment = FieldAlignment.Right)] public int Int { get; set; }
        [PositionalMap(Start = 8, Length = 22, Alignment = FieldAlignment.Center)] public long? Long { get; set; }
        [PositionalMap(Start = 32, Length = 9)] public string? Text { get; set; }
        [PositionalMap(Start = 41, Length = 12, Alignment = FieldAlignment.Right, PadChar = '0')] public decimal Decimal { get; set; }
        [PositionalMap(Start = 53, Length = 12, Alignment = FieldAlignment.Center, PadChar = '*')] public decimal? MaybeDecimal { get; set; }
        [PositionalMap(Start = 65, Length = 12, Alignment = FieldAlignment.None)] public decimal LeftDecimal { get; set; }
        [PositionalMap(Start = 77, Length = 10)] public double Double { get; set; }
        [PositionalMap(Start = 87, Length = 5)] public bool Bool { get; set; }
        [PositionalMap(Start = 92, Length = 20)] public DateTime When { get; set; }
        [PositionalMap(Start = 112, Length = 10), Parse(Format = "yyyy-MM-dd")] public DateTime Day { get; set; }
        [PositionalMap(Start = 122, Length = 12, Alignment = FieldAlignment.Right), Parse(Format = "dd/MM/yyyy")] public DateOnly? Date { get; set; }
        [PositionalMap(Start = 134, Length = 9)] public TimeOnly Time { get; set; }
        [PositionalMap(Start = 143, Length = 18)] public TimeSpan Span { get; set; }
        [PositionalMap(Start = 161, Length = 30)] public DateTimeOffset Offset { get; set; }
        [PositionalMap(Start = 191, Length = 36)] public Guid Guid { get; set; }
        [PositionalMap(Start = 227, Length = 5)] public Level Level { get; set; }
        [PositionalMap(Start = 232, Length = 5)] public Level? MaybeLevel { get; set; }
        [PositionalMap(Start = 237, Length = 3)] public char Char { get; set; }
        [PositionalMap(Start = 240, Length = 12)] public byte[]? Bytes { get; set; }
        [PositionalMap(Start = 252, Length = 25)] public Uri? Uri { get; set; }
        [PositionalMap(Start = 277, Length = 6)] public short Short { get; set; }
    }

    [GenerateBinder]
    public class FormattedEnum
    {
        [PositionalMap(Start = 0, Length = 5), Parse(Format = "D")] public Level Level { get; set; }
    }

    // The generators cannot write an object, and this type checks that the property accessors then do.
#pragma warning disable HERO001, HERO002, HERO101
    [GenerateBinder]
    public class Untyped
    {
        [PositionalMap(Start = 0, Length = 10)] public object? Value { get; set; }
    }
#pragma warning restore HERO001, HERO002, HERO101

    [GenerateBinder]
    public class FailingGetter
    {
        [PositionalMap(Start = 0, Length = 4)] public int Id { get; set; }
        [PositionalMap(Start = 4, Length = 4)] public int Value => Id == 2 ? throw new InvalidOperationException("boom") : Id;
    }

    [GenerateBinder]
    public class Checked
    {
        [PositionalMap(Start = 0, Length = 4), Validate(NotEmpty = true)] public string Name { get; set; } = "";
    }

    [GenerateBinder]
    public class CheckedAmount
    {
        [PositionalMap(Start = 0, Length = 4)] public string Name { get; set; } = "";
        [PositionalMap(Start = 4, Length = 6, Alignment = FieldAlignment.Right), Validate(RangeMin = 1, RangeMax = 100)] public decimal Amount { get; set; }
        [PositionalMap(Start = 10, Length = 4), Validate(NotEmpty = true, MaxLength = 3)] public string Code { get; set; } = "";
        [PositionalMap(Start = 16, Length = 5), Validate(RangeMin = 0, RangeMax = 9)] public int Count { get; set; }
        [PositionalMap(Start = 21, Length = 5), Validate(RangeMax = 9)] public short Small { get; set; }
        [PositionalMap(Start = 26, Length = 5), Validate(RangeMax = 9)] public long? Maybe { get; set; }
        [PositionalMap(Start = 31, Length = 5), Validate(RangeMin = 0.5, RangeMax = 9)] public double Ratio { get; set; } = 1;
    }

    private static readonly EveryType[] records =
    [
        new()
        {
            Int = -5, Long = long.MinValue, Text = "żółć", Decimal = -1234.50m, MaybeDecimal = 0.05m, LeftDecimal = -0.0m, Double = double.NaN, Bool = true,
            When = new(2026, 12, 29, 1, 2, 3), Day = new(2026, 1, 2), Date = new(2024, 2, 29), Time = new(4, 5, 6), Span = TimeSpan.FromSeconds(-90061),
            Offset = new(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(-3)), Guid = new("0f8fad5b-d9cb-469f-a165-70867728950e"),
            Level = Level.High, MaybeLevel = Level.Low, Char = 'x', Bytes = [251, 255], Uri = new("https://example.com/a"), Short = -7
        },
        // Nulls and defaults, with dates that every calendar has.
        new() { When = new(2000, 1, 1), Day = new(2000, 1, 1), Offset = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) },
        // Values longer than their fields.
        new()
        {
            Int = int.MinValue, Text = "longer than nine", Decimal = decimal.MaxValue, MaybeDecimal = 123456789.123456m, LeftDecimal = decimal.MinValue,
            Double = Math.PI, When = DateTime.MaxValue, Day = DateTime.MaxValue, Offset = DateTimeOffset.MaxValue, Bytes = new byte[20], Uri = new("https://example.com/a/much/longer/path")
        }
    ];

    // Each call creates new options: a record writer uses the accessors when the output has other options than its own.
    private static readonly Dictionary<string, Func<FixedWidthWriteOptions>> optionSets = new()
    {
        ["default"] = () => new(),
        ["lenient"] = () => new() { ValidationMode = ValidationMode.Lenient },
        ["error handler"] = () => new() { OnSerializeError = _ => FixedWidthSerializeErrorAction.WriteEmpty },
        ["throw on overflow"] = () => new() { OverflowBehavior = OverflowBehavior.Throw, OnSerializeError = _ => FixedWidthSerializeErrorAction.WriteEmpty },
        ["header"] = () => new() { WriteHeader = true, NewLine = "\n" },
        ["pad"] = () => new() { DefaultPadChar = '.' },
        ["pad lenient"] = () => new() { DefaultPadChar = '.', ValidationMode = ValidationMode.Lenient },
        ["align"] = () => new() { DefaultAlignment = FieldAlignment.Right },
        ["null value"] = () => new() { NullValue = "NULL" },
        ["number format"] = () => new() { NumberFormat = "N1" },
        ["date formats"] = () => new() { DateTimeFormat = "yyyyMMdd", DateOnlyFormat = "yyMMdd", TimeOnlyFormat = "HHmm", TimeSpanFormat = "g" },
        ["German"] = () => new() { Culture = CultureInfo.GetCultureInfo("de-DE") },
        ["Persian"] = () => new() { Culture = CultureInfo.GetCultureInfo("fa-IR") },
        ["Swedish"] = () => new() { Culture = CultureInfo.GetCultureInfo("sv-SE") }
    };

    public static TheoryData<string> OptionSets => [.. optionSets.Keys];

    private static string WriteWithAccessors<T>(Func<FixedWidthWriteOptions> createOptions, IEnumerable<T> records)
    {
        using var output = new StringWriter();
        using (var writer = new FixedWidthStreamWriter(output, createOptions(), leaveOpen: true))
            FixedWidthRecordWriterFactory.GetWriter<T>(createOptions()).WriteRecords(writer, records);
        return output.ToString();
    }

    [Theory]
    [MemberData(nameof(OptionSets))]
    public async Task Output_EqualsThatOfPropertyAccessors(string optionSet)
    {
        var createOptions = optionSets[optionSet];
        // Enough rows to flush the buffer several times.
        var many = Enumerable.Repeat(records, 100).SelectMany(r => r).ToArray();
        string expected = WriteWithAccessors(createOptions, many);
        Assert.Equal(expected, FixedWidth.WriteToText(many, createOptions()));

        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.Latin1 })
        {
            byte[] expectedBytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(expected)];
            using var stream = new MemoryStream();
            using var asyncStream = new AsyncOnlyStream();
            using var asyncSourceStream = new AsyncOnlyStream();
            FixedWidth.WriteToStream(stream, many, createOptions(), encoding);
            await FixedWidth.WriteToStreamAsync(asyncStream, many, createOptions(), encoding, cancellationToken: TestContext.Current.CancellationToken);
            await FixedWidth.WriteToStreamAsync(asyncSourceStream, ToAsync(many), createOptions(), encoding, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(expectedBytes, stream.ToArray());
            Assert.Equal(expectedBytes, asyncStream.ToArray());
            Assert.Equal(expectedBytes, asyncSourceStream.ToArray());
        }
    }

    [Theory]
    [InlineData("out.txt")]
    [InlineData("out.txt.gz")]
    public async Task Files_HoldTheText(string fileName)
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(directory, fileName), asyncPath = Path.Combine(directory, "async-" + fileName);
        try
        {
            var many = Enumerable.Repeat(records, 100).SelectMany(r => r).ToArray();
            FixedWidth.WriteToFile(path, many);
            await FixedWidth.WriteToFileAsync(asyncPath, many, cancellationToken: TestContext.Current.CancellationToken);

            string expected = FixedWidth.WriteToText(many);
            Assert.Equal(expected, ReadBack(path));
            Assert.Equal(expected, ReadBack(asyncPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static string ReadBack(string file)
        {
            using Stream stream = File.OpenRead(file);
            using var reader = new StreamReader(file.EndsWith(".gz", StringComparison.Ordinal) ? new GZipStream(stream, CompressionMode.Decompress) : stream);
            return reader.ReadToEnd();
        }
    }

    [Fact]
    public async Task CancelledAsyncWrite_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        IEnumerable<EveryType> CancelHalfway()
        {
            for (int i = 0; i < 1_000; i++)
            {
                if (i == 500)
                    cancellation.Cancel();
                yield return records[1];
            }
        }

        using var stream = new AsyncOnlyStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await FixedWidth.WriteToStreamAsync(stream, CancelHalfway(), cancellationToken: cancellation.Token));
        Assert.True(stream.CanWrite);
    }

    private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> source)
    {
        foreach (var item in source)
        {
            await Task.Yield();
            yield return item;
        }
    }

    /// <summary>Refuses synchronous writes, as a web server's response body does.</summary>
    private sealed class AsyncOnlyStream : Stream
    {
        private readonly MemoryStream inner = new();

        public byte[] ToArray() => inner.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new InvalidOperationException("Synchronous flush.");
        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous write.");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            inner.Write(buffer.Span);
        }
    }

    [Theory]
    [InlineData(ValidationMode.Strict)]
    [InlineData(ValidationMode.Lenient)]
    public void PropertiesThatNeedTheAccessors_KeepTheirOutput(ValidationMode mode)
    {
        Assert.Equal("7    \n", FixedWidth.Write<FormattedEnum>().WithNewLine("\n").WithValidationMode(mode).ToText([new() { Level = Level.High }]));
        Assert.Equal("1.5       \n", FixedWidth.Write<Untyped>().WithNewLine("\n").WithNumberFormat("0.0").WithValidationMode(mode).ToText([new() { Value = 1.5m }]));
    }

    [Theory]
    [InlineData(ValidationMode.Strict)]
    [InlineData(ValidationMode.Lenient)]
    public void Map_ReplacesTheAttributes(ValidationMode mode)
    {
        var map = new FixedWidthMap<Checked>();
        map.Map(r => r.Name, c => c.Start(2).Length(6).Alignment(FieldAlignment.Right));

        Assert.Equal("     Ann\n", FixedWidth.Write<Checked>().WithMap(map).WithNewLine("\n").WithValidationMode(mode).ToText([new() { Name = "Ann" }]));
    }

    [Fact]
    public void Validation_StillRunsInStrictModeOnly()
    {
        Assert.Throws<ValidationException>(() => FixedWidth.Write<Checked>().ToText([new()]));
        Assert.Equal("    \n", FixedWidth.Write<Checked>().WithNewLine("\n").WithValidationMode(ValidationMode.Lenient).ToText([new()]));
    }

    [Theory]
    [InlineData(ValidationMode.Strict)]
    [InlineData(ValidationMode.Lenient)]
    public void ErrorHandler_IsCalled(ValidationMode mode)
    {
        int errors = 0;
        string text = FixedWidth.Write<EveryType>().ThrowOnOverflow().WithValidationMode(mode)
            .OnError(_ => { errors++; return FixedWidthSerializeErrorAction.SkipRow; })
            .ToText([new() { Text = "longer than nine", Uri = new("https://a.b") }]);

        Assert.Equal(1, errors);
        Assert.Empty(text);
    }

    [Fact]
    public void FailingRecord_LeavesNothingInTheOutput()
    {
        using var output = new StringWriter();
        var error = Assert.Throws<InvalidOperationException>(
            () => FixedWidth.Write<FailingGetter>().WithNewLine("\n").ToWriter(output, [new() { Id = 1 }, new() { Id = 2 }]));

        Assert.Equal("boom", error.Message);
        Assert.Equal("1   1   \n", output.ToString());
    }

    [Fact]
    public void Overflow_ThrowsAndLeavesNothingOfTheRecord()
    {
        using var output = new StringWriter();
        var error = Assert.Throws<FixedWidthException>(
            () => FixedWidth.Write<FailingGetter>().WithNewLine("\n").ThrowOnOverflow().ToWriter(output, [new() { Id = 1 }, new() { Id = 12345 }]));

        Assert.Equal(FixedWidthErrorCode.FieldOverflow, error.ErrorCode);
        Assert.Equal("1   1   \n", output.ToString());
    }

    [Fact]
    public void RecordWriter_FormatsWithItsOwnOptions_WhenTheOutputHasOthers()
    {
        var options = new FixedWidthWriteOptions { Culture = CultureInfo.GetCultureInfo("de-DE"), NewLine = "\n" };
        var records = new[] { new EveryType { Double = 1.5 } };
        using var output = new StringWriter();
        using (var writer = new FixedWidthStreamWriter(output, new FixedWidthWriteOptions { NewLine = "\n" }, leaveOpen: true))
            FixedWidthRecordWriterFactory.GetWriter<EveryType>(options).WriteRecords(writer, records);

        Assert.Equal(FixedWidth.WriteToText(records, options), output.ToString());
        Assert.Contains("1,5", output.ToString());
    }

    [Fact]
    public void Validation_ReportsTheSameErrorsAsTheAccessors()
    {
        CheckedAmount valid = new() { Name = "a", Amount = 5, Code = "x" };
        CheckedAmount[] candidates =
        [
            new() { Name = "b", Amount = 500, Code = "x" },
            new() { Name = "b", Amount = 5, Code = "long" },
            new() { Name = "b", Amount = 0, Code = "" },
            new() { Name = "b", Amount = 5, Code = "x", Count = -1 },
            new() { Name = "b", Amount = 5, Code = "x", Small = 10 },
            new() { Name = "b", Amount = 5, Code = "x", Maybe = 10 },
            new() { Name = "b", Amount = 5, Code = "x", Ratio = 0.25 },
            // The overflow comes before the broken rule.
            new() { Name = "too long", Amount = 500, Code = "x" }
        ];

        static FixedWidthWriteOptions CreateOptions() => new() { NewLine = "\n", OverflowBehavior = OverflowBehavior.Throw };
        Assert.Equal("a        5x     0    0         1    \n", FixedWidth.WriteToText([valid], CreateOptions()));
        foreach (var candidate in candidates)
        {
            CheckedAmount[] input = [valid, candidate];
            var expected = Record.Exception(() => WriteWithAccessors(CreateOptions, input));
            var actual = Record.Exception(() => FixedWidth.WriteToText(input, CreateOptions()));

            Assert.NotNull(expected);
            Assert.IsType(expected.GetType(), actual);
            Assert.Equal(expected.Message, actual.Message);
            if (expected is ValidationException expectedValidation)
                Assert.Equivalent(expectedValidation.Errors, ((ValidationException)actual).Errors);
        }
    }

    [Theory]
    [InlineData(FixedWidthSerializeErrorAction.SkipRow, "1   1   \n3   3   \n")]
    [InlineData(FixedWidthSerializeErrorAction.WriteEmpty, "1   1   \n        \n3   3   \n")]
    public void ErrorHandler_SeesEachBadFieldOnce(FixedWidthSerializeErrorAction action, string expected)
    {
        var contexts = new List<FixedWidthSerializeErrorContext>();
        string text = FixedWidth.Write<FailingGetter>().WithNewLine("\n").ThrowOnOverflow()
            .OnError(context => { contexts.Add(context); return action; })
            .ToText([new() { Id = 1 }, new() { Id = 12345 }, new() { Id = 3 }]);

        Assert.Equal(expected, text);
        Assert.Equal(action == FixedWidthSerializeErrorAction.SkipRow ? 1 : 2, contexts.Count);
        Assert.All(contexts, context => Assert.Equal(2, context.Row));
        Assert.Equal("Id", contexts[0].MemberName);
        Assert.Equal(12345, contexts[0].Value);
    }

    [Theory]
    [InlineData(OverflowBehavior.Truncate)]
    [InlineData(OverflowBehavior.Throw)]
    public void Integers_EqualTheirText(OverflowBehavior overflow)
    {
        long[] values = [0, 1, 9, 10, 99, 100, 12345, int.MaxValue, 1L + int.MaxValue, long.MaxValue, -1, -10, int.MinValue, long.MinValue];
        var options = new FixedWidthWriteOptions { OverflowBehavior = overflow };

        foreach (long value in values)
        {
            foreach (int width in new[] { 1, 2, 3, 5, 10, 19, 20, 25 })
            {
                foreach (var alignment in Enum.GetValues<FieldAlignment>())
                {
                    string expected = Write(writer => writer.WriteField(value.ToString(CultureInfo.InvariantCulture), width, alignment, '*'));
                    Assert.Equal(expected, Write(writer => writer.WriteField(value, width, alignment, '*')));
                    if (value is >= int.MinValue and <= int.MaxValue)
                        Assert.Equal(expected, Write(writer => writer.WriteField((int)value, width, alignment, '*')));
                }
            }
        }

        string Write(Action<FixedWidthStreamWriter> write)
        {
            var text = new StringWriter();
            try
            {
                using var writer = new FixedWidthStreamWriter(text, options, leaveOpen: true);
                write(writer);
                writer.Flush();
            }
            catch (FixedWidthException exception)
            {
                return exception.ErrorCode.ToString();
            }

            return text.ToString();
        }
    }

    [GenerateBinder]
    public class Real
    {
        [PositionalMap(Start = 0, Length = 26, Alignment = FieldAlignment.Right)] public double Value { get; set; }
        [PositionalMap(Start = 26, Length = 12)] public double Short { get; set; }
    }

    [Theory]
    [InlineData("")]
    [InlineData("de-DE")]
    public void Doubles_EqualTheFramework(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        var random = new Random(7);
        var values = new List<double> { 0, -0.0, 1, -1, 0.1, 1e-5, 1e15, 1e22, 123456789.125, double.MaxValue, double.Epsilon, double.NaN, double.PositiveInfinity, double.NegativeInfinity };
        for (int i = 0; i < 2_000; i++)
        {
            values.Add(BitConverter.Int64BitsToDouble(random.NextInt64()));
            values.Add(Math.Round(random.NextDouble() * 100_000, i % 8) * (i % 3 - 1));
            values.Add(random.NextDouble());
        }

        var records = values.Select(value => new Real { Value = value, Short = value }).ToList();
        string text = FixedWidth.Write<Real>().WithCulture(culture).WithNewLine("\n").ToText(records);
        var expected = new StringBuilder();
        foreach (double value in values)
        {
            string number = value.ToString(culture);
            expected.Append(number.PadLeft(26)).Append((number.Length > 12 ? number[..12] : number).PadRight(12)).Append('\n');
        }

        Assert.Equal(expected.ToString(), text);

        var read = FixedWidth.Read<Real>().WithCulture(culture).FromText(string.Concat(values.Select(value => value.ToString(culture).PadLeft(26) + "1".PadRight(12) + "\n"))).Records;
        // Through text, because a NaN loses its other bits there.
        Assert.Equal(values.Select(value => BitConverter.DoubleToInt64Bits(double.Parse(value.ToString(culture), culture))), read.Select(record => BitConverter.DoubleToInt64Bits(record.Value)));
    }

    [Theory]
    [InlineData("\u0131\u0132")] // the low bytes are digits
    [InlineData("1\uFF11")]
    [InlineData("1.2.3")]
    [InlineData(".")]
    [InlineData("-")]
    public void TextThatIsNoDouble_IsRejected(string number)
        => Assert.ThrowsAny<FixedWidthException>(() => FixedWidth.Read<Real>().FromText(number.PadLeft(26) + "1".PadRight(12)));
}
