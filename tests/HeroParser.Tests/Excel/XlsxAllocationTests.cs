using System.Buffers;
using System.Text;
using HeroParser.Excels.Reading;
using HeroParser.Excels.Xlsx;
using HeroParser.Tests.Memory;
using Xunit;

namespace HeroParser.Tests.Excel;

[Collection(MemoryRegressionCollection.NAME)]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class XlsxAllocationTests
{
    [Fact]
    public void ReadRecords_RepeatedText_IsOneStringInstance()
    {
        using var stream = Write(Enumerable.Range(0, 50).Select(i => new AllocationRecord { Id = i, City = "Zürich" + i % 2 }));

        var records = HeroParser.Excel.Read<AllocationRecord>().FromStream(stream);

        Assert.Equal(50, records.Count);
        Assert.Equal("Zürich1", records[1].City);
        Assert.Same(records[1].City, records[49].City);
        Assert.NotSame(records[0].City, records[1].City);
    }

    [Theory]
    [InlineData("""<c r="A1" t="s"><v>1</v></c><c r="D1" t="s"><v>0</v></c><c r="E1"><v>5</v></c>""", new[] { "b", "", "", "a", "5" })]
    [InlineData("""<c r="C1" t="s"><v>0</v></c><c r="A1" t="s"><v>1</v></c>""", new[] { "b", "", "a" })]
    [InlineData("""<c r="A1" t="s"><v>9</v></c><c r="B1" t="s"><v>1</v></c>""", new[] { "", "b" })]
    public void GetValueString_AnyCellLayout_ReturnsTheTextOfItsColumn(string cells, string[] expected)
    {
        using var strings = XlsxSharedStrings.Parse(Utf8("<sst><si><t>a</t></si><si><t>b</t></si></sst>"));
        using var reader = new XlsxSheetReader(Utf8($"<worksheet><sheetData><row>{cells}</row></sheetData></worksheet>"), strings, XlsxStylesheet.Parse(null));

        Assert.True(reader.MoveToNextRow(forBinding: true));
        var row = reader.CurrentRow(1);
        Assert.Equal(expected.Length, row.ColumnCount);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], row.GetValueString(i));
            Assert.Equal(expected[i], row.GetString(i));
        }
    }

    [Fact]
    public void SharedStrings_PooledArrayWithOldStrings_ReturnsItsOwn()
    {
        string[] dirty = ArrayPool<string>.Shared.Rent(2);
        Array.Fill(dirty, "old");
        ArrayPool<string>.Shared.Return(dirty);

        using var strings = XlsxSharedStrings.Parse(Utf8("<sst><si><t>a</t></si><si><t>b</t></si></sst>"));

        Assert.Equal(["a", "b"], strings.ToList());
    }

    [Fact]
    public void SharedStringTable_ManyValues_KeepsOneIndexPerValue()
    {
        using var table = new XlsxSharedStringTable();
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < 5000; i++)
            {
                Assert.Equal(i, pass == 0 ? table.GetOrAdd("v" + i) : table.GetOrAdd(("v" + i).AsSpan()));
            }
        }

        Assert.Equal(5000, table.Count);
        Assert.Equal("v4999", table.Strings[4999]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1000)]
    public void RecordList_AnyCount_ReturnsEveryItemInOrder(int count)
    {
        using var list = new ExcelRecordList<string>();
        var expected = Enumerable.Range(0, count).Select(i => i.ToString()).ToList();
        expected.ForEach(list.Add);

        Assert.Equal(expected, list.ToList());
    }

    [Fact]
    public void Write_MoreRows_AllocatesNoMore()
    {
        var few = CreateRecords(100);
        var many = CreateRecords(20_000);
        long difference = long.MaxValue;
        // The first runs fill the array pool and use unoptimised code, which boxes values. The compiler replaces it
        // in the background, so later runs show what the library itself allocates.
        for (int attempt = 0; attempt < 100 && difference > 10_000; attempt++)
        {
            long forFew = Allocated(() => HeroParser.Excel.Write<AllocationRecord>().ToStream(Stream.Null, few));
            long forMany = Allocated(() => HeroParser.Excel.Write<AllocationRecord>().ToStream(Stream.Null, many));
            difference = forMany - forFew;
            Thread.Sleep(10);
        }

        // Allocating even one byte per row would exceed this.
        Assert.True(difference <= 10_000, $"19,900 more rows allocated {difference} more bytes.");
    }

    private static AllocationRecord[] CreateRecords(int count)
        => [.. Enumerable.Range(0, count).Select(i => new AllocationRecord { Id = i, City = "city" + i % 40, Price = i / 100m })];

    private static long Allocated(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static MemoryStream Write(IEnumerable<AllocationRecord> records)
    {
        var stream = new MemoryStream();
        HeroParser.Excel.Write<AllocationRecord>().ToStream(stream, records);
        stream.Position = 0;
        return stream;
    }

    private static MemoryStream Utf8(string text) => new(Encoding.UTF8.GetBytes(text));
}

[GenerateBinder]
public class AllocationRecord
{
    public int Id { get; set; }
    public string City { get; set; } = "";
    public decimal Price { get; set; }
}
