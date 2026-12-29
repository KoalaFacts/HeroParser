using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

/// <summary>Reading and writing records must allocate nothing for a row except the record itself.</summary>
[Collection("AsyncWriterTests")]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvRecordAllocationTests
{
    private const int FEW = 10;
    private const int MANY = 5_000;

    // Room for the fixed cost to vary, far below one byte for each of the many rows.
    private const long TOLERANCE = 2_000;

    public enum Kind { First, Second }

    [GenerateBinder]
    public class Row
    {
        [Validate(RangeMin = 0)]
        public int Id { get; set; }
        public long? Count { get; set; }
        public decimal Price { get; set; }
        public double Ratio { get; set; }
        [Parse(Format = "yyyy-MM-dd")]
        public DateTime Day { get; set; }
        public bool Active { get; set; }
        public Kind Kind { get; set; }
    }

    public static TheoryData<string> OptionNames => [.. options.Keys];

    private static readonly Dictionary<string, CsvWriteOptions> options = new()
    {
        ["default"] = new(),
        ["always quote"] = new() { QuoteStyle = QuoteStyle.Always },
        ["null text"] = new() { NullValue = "NULL" },
        ["number format"] = new() { NumberFormat = "F2" },
        ["error handler"] = new() { OnSerializeError = _ => SerializeErrorAction.SkipRow }
    };

    [Theory]
    [MemberData(nameof(OptionNames))]
    public void Write_AllocatesNothingPerRow(string name)
    {
        AssertSame(
            Measure(CreateRows(FEW), Write),
            Measure(CreateRows(MANY), Write));

        void Write(Row[] rows) => Csv.WriteToStream(Stream.Null, rows, options[name]);
    }

    [Fact]
    public void Read_AllocatesOnlyTheRecords()
    {
        long recordSize = Measure(0, _ => GC.KeepAlive(new Row()));
        AssertSame(
            Measure(Csv.WriteToText(CreateRows(FEW)), Read) - (FEW * recordSize),
            Measure(Csv.WriteToText(CreateRows(MANY)), Read) - (MANY * recordSize));

        static void Read(string text)
        {
            foreach (var row in Csv.Read<Row>().FromText(text))
                GC.KeepAlive(row);
        }
    }

    private static void AssertSame(long few, long many) => Assert.InRange(many - few, -TOLERANCE, TOLERANCE);

    private static Row[] CreateRows(int count)
        => [.. Enumerable.Range(0, count).Select(i => new Row
        {
            Id = i,
            Count = i % 2 == 0 ? null : i,
            Price = i * 1.25m,
            Ratio = i / 8.0,
            Day = DateTime.UnixEpoch.AddDays(i),
            Active = i % 3 == 0,
            Kind = (Kind)(i % 2)
        })];

    // The smallest of several runs, because the first ones fill the array pools and compile code.
    private static long Measure<T>(T input, Action<T> action)
    {
        long smallest = long.MaxValue;
        for (int i = 0; i < 20; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action(input);
            smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return smallest;
    }
}
