using HeroParser.Conversion;
using Xunit;

namespace HeroParser.Tests.Memory;

/// <summary>
/// HTB reads and writes may allocate the records, their strings and the returned array, plus a fixed setup.
/// The records here have no strings, so writing them must not allocate per row at all.
/// </summary>
[Collection(MemoryRegressionCollection.NAME)]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbMemoryRegressionTests
{
    private const int SMALL_ROWS = 500;
    private const int LARGE_ROWS = 5_000;
    private const int DELTA_ROWS = LARGE_ROWS - SMALL_ROWS;

    [Fact]
    public async Task WritingRecordsWithoutGeneratedBinder_DoesNotBoxValues()
    {
        var ct = TestContext.Current.CancellationToken;
        var small = CreateRows(SMALL_ROWS);
        var large = CreateRows(LARGE_ROWS);

        AllocationMeter.AssertZeroPerRowGrowth(
            () => global::HeroParser.Htb.Write<HtbPlainRow>().ToStream(Stream.Null, small),
            () => global::HeroParser.Htb.Write<HtbPlainRow>().ToStream(Stream.Null, large),
            DELTA_ROWS,
            scenario: "Htb.Write without a generated binder");

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            async () => await global::HeroParser.Htb.Write<HtbPlainRow>().ToStreamAsync(Stream.Null, small, cancellationToken: ct),
            async () => await global::HeroParser.Htb.Write<HtbPlainRow>().ToStreamAsync(Stream.Null, large, cancellationToken: ct),
            DELTA_ROWS,
            scenario: "Htb.Write async without a generated binder");
    }

    [Fact]
    public void ReadingRecordsWithoutGeneratedBinder_AllocatesOnlyTheRecords()
    {
        byte[] small = global::HeroParser.Htb.WriteToBytes(CreateRows(SMALL_ROWS));
        byte[] large = global::HeroParser.Htb.WriteToBytes(CreateRows(LARGE_ROWS));

        long read = Measure(() => Drain(large)) - Measure(() => Drain(small));
        long created = Measure(() => CreateRows(LARGE_ROWS)) - Measure(() => CreateRows(SMALL_ROWS));

        Assert.True(read <= created, $"Reading {DELTA_ROWS} more rows allocated {read} bytes; the records take {created}.");
    }

    [Fact]
    public async Task WritingToBytes_AllocatesOnlyTheResult()
    {
        var ct = TestContext.Current.CancellationToken;
        var rows = CreateRows(LARGE_ROWS);
        long size = global::HeroParser.Htb.WriteToBytes(rows).Length;

        long sync = Measure(() => global::HeroParser.Htb.WriteToBytes(rows));
        long async = Measure(() => global::HeroParser.Htb.WriteToBytesAsync(rows, cancellationToken: ct).AsTask().GetAwaiter().GetResult());

        Assert.InRange(sync, size, size + 4096);
        Assert.InRange(async, size, size + 4096);
        Assert.Equal(size, (await global::HeroParser.Htb.WriteToBytesAsync(rows, cancellationToken: ct)).Length);
    }

    [Fact]
    public void ConvertingToCsv_CreatesNoStringForTextColumns()
    {
        byte[] small = CreateTextFile(SMALL_ROWS);
        byte[] large = CreateTextFile(LARGE_ROWS);

        AllocationMeter.AssertZeroPerRowGrowth(
            () => HtbToCsvConverter.Convert(new MemoryStream(small), TextWriter.Null),
            () => HtbToCsvConverter.Convert(new MemoryStream(large), TextWriter.Null),
            DELTA_ROWS,
            scenario: "HtbToCsvConverter text column");
    }

    private static long Measure(Action action)
    {
        // A garbage collection can empty the shared array pool, so take the lowest of several runs.
        long lowest = long.MaxValue;
        for (int i = 0; i < 10; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            lowest = Math.Min(lowest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return lowest;
    }

    private static void Drain(byte[] file)
    {
        foreach (var row in global::HeroParser.Htb.Read<HtbPlainRow>().FromStream(new MemoryStream(file)))
            Assert.True(row.Id >= 0);
    }

    private static HtbPlainRow[] CreateRows(int count)
    {
        var rows = new HtbPlainRow[count];
        for (int i = 0; i < count; i++)
            rows[i] = new HtbPlainRow { Id = i, Amount = i * 1.5m, Created = new DateTime(2026, 1, 1).AddMinutes(i), Rate = i % 3 == 0 ? null : i };
        return rows;
    }

    private static byte[] CreateTextFile(int count)
        => global::HeroParser.Htb.WriteToBytes(Enumerable.Range(0, count).Select(i => new HtbPlainText { Text = $"value {i}, é" }));
}

public sealed class HtbPlainRow
{
    public int Id { get; set; }
    public decimal Amount { get; set; }
    public DateTime Created { get; set; }
    public double? Rate { get; set; }
}

public sealed class HtbPlainText
{
    public string Text { get; set; } = "";
}
