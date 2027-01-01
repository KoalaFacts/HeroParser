// See HtbStreamWriterBufferTests for why the gateway is aliased.
using HeroParser.Htbs;
using HeroParser.Htbs.Reading;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary>
/// Records with only fixed-size values are created many at a time. That must not show in the records, errors, or
/// limits, so the public reader, which reads one record at a time, is the reference here.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbRecordBatchTests
{
    [Theory]
    [InlineData(0, 1 << 20)]
    [InlineData(1, 1 << 20)]
    [InlineData(64, 1 << 20)]
    [InlineData(65, 1 << 20)]
    [InlineData(5_000, 1 << 20)]
    [InlineData(700, 1)]
    [InlineData(700, 97)]
    public void EveryCountAndReadSize_ReturnsTheSameRecords(int count, int bytesPerRead)
    {
        var rows = CreateRows(count);
        byte[] file = HtbApi.WriteToBytes(rows);

        Assert.Equal(rows, HtbApi.Read<BatchRow>().FromStream(new SmallReadStream(file, bytesPerRead)));
        Assert.Equal(rows, HtbApi.Read<BatchRow>().ToList(new SmallReadStream(file, bytesPerRead)));
    }

    [Fact]
    public void DamagedFiles_GiveTheSameRecordsAndErrorAsSingleReads()
    {
        byte[] file = HtbApi.WriteToBytes(CreateRows(200));
        int start = HtbApi.WriteToBytes(CreateRows(0)).Length;
        int recordSize = (file.Length - start) / 200;

        // Sets each byte of record 150 to 0xFF, which covers the null mask and invalid dates, times, and decimals.
        for (int i = 0; i < recordSize; i++)
        {
            byte[] damaged = [.. file];
            damaged[start + 150 * recordSize + i] = 0xFF;
            AssertSameAsSingleReads(damaged);
        }

        for (int missing = 1; missing <= recordSize + 1; missing++)
            AssertSameAsSingleReads(file[..^missing]);
    }

    [Fact]
    public void RowLimit_IsReportedAfterTheAllowedRecords()
    {
        byte[] file = HtbApi.WriteToBytes(CreateRows(100));

        foreach (int limit in (int[])[1, 63, 64, 65, 99])
        {
            var read = new List<BatchRow>();
            var error = Assert.Throws<HtbException>(() => AddAll(read, HtbApi.Read<BatchRow>().WithMaxRows(limit).FromStream(new MemoryStream(file))));
            Assert.Equal(HtbErrorCode.LimitExceeded, error.ErrorCode);
            Assert.Equal(limit, read.Count);
            Assert.Throws<HtbException>(() => HtbApi.Read<BatchRow>().WithMaxRows(limit).ToList(new MemoryStream(file)));
        }

        Assert.Equal(100, HtbApi.Read<BatchRow>().WithMaxRows(100).FromStream(new MemoryStream(file)).Count());
        Assert.Equal(CreateRows(100)[70..], HtbApi.Read<BatchRow>().SkipRows(70).FromStream(new MemoryStream(file)));
    }

    [Fact]
    public void ThrowingProperty_FailsAtItsOwnRecord()
    {
        byte[] file = HtbApi.WriteToBytes(Enumerable.Range(0, 100).Select(i => new ThrowingBatchRow { Id = i }));
        ThrowingBatchRow.Rejected = 70;
        try
        {
            var read = new List<ThrowingBatchRow>();
            Assert.Throws<InvalidOperationException>(() => AddAll(read, HtbApi.Read<ThrowingBatchRow>().FromStream(new MemoryStream(file))));
            Assert.Equal(Enumerable.Range(0, 70), read.Select(r => r.Id));
        }
        finally
        {
            ThrowingBatchRow.Rejected = null;
        }
    }

    [Fact]
    public void StoppingEarly_ClosesTheStreamAndEndsTheEnumeration()
    {
        var stream = new MemoryStream(HtbApi.WriteToBytes(CreateRows(100)));
        var records = HtbApi.Read<BatchRow>().FromStream(stream, leaveOpen: false).GetEnumerator();

        Assert.True(records.MoveNext());
        Assert.True(records.MoveNext());
        Assert.Equal(1, records.Current.Id);
        records.Dispose();

        Assert.False(records.MoveNext());
        Assert.False(stream.CanRead);
    }

    [Fact]
    public void ValidationRules_StillApply()
    {
        byte[] file = HtbApi.WriteToBytes(Enumerable.Range(0, 100).Select(i => new BatchRowWithoutRule { Id = i }));

        Assert.Throws<HtbException>(() => HtbApi.Read<BatchRowWithRule>().ToList(new MemoryStream(file)));
    }

    private static void AssertSameAsSingleReads(byte[] file)
    {
        var expected = new List<BatchRow>();
        var expectedError = Record.Exception(() =>
        {
            using var reader = new HtbRecordReader<BatchRow>(new MemoryStream(file));
            while (reader.ReadNext(out var row))
                expected.Add(row);
        });

        var actual = new List<BatchRow>();
        var actualError = Record.Exception(() => AddAll(actual, HtbApi.Read<BatchRow>().FromStream(new MemoryStream(file))));
        var listError = Record.Exception(() => HtbApi.Read<BatchRow>().ToList(new MemoryStream(file)));

        Assert.Equal(expected, actual);
        Assert.Equal((expectedError?.GetType(), expectedError?.Message), (actualError?.GetType(), actualError?.Message));
        Assert.Equal((expectedError?.GetType(), expectedError?.Message), (listError?.GetType(), listError?.Message));
    }

    private static void AddAll<T>(List<T> target, IEnumerable<T> source)
    {
        foreach (var row in source)
            target.Add(row);
    }

    private static List<BatchRow> CreateRows(int count)
        => [.. Enumerable.Range(0, count).Select(i => new BatchRow
        {
            Id = i,
            Amount = i % 2 == 0 ? i * 3.25m : -decimal.MaxValue,
            Byte = (byte)i,
            Char = (char)i,
            Created = new DateTime(2026, 1, 1).AddMinutes(i),
            Day = new DateOnly(2026, 1, 1).AddDays(i),
            Double = i * 1.37,
            Duration = TimeSpan.FromSeconds(-i),
            Flag = i % 3 == 0,
            Guid = new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
            Long = -i * 10_000_000_000,
            SByte = (sbyte)-i,
            Short = (short)-i,
            Single = i * 0.5f,
            Time = new TimeOnly(i % 24, i % 60),
            Unsigned = uint.MaxValue - (uint)i,
            UnsignedLong = ulong.MaxValue - (ulong)i,
            UnsignedShort = (ushort)(65_535 - i)
        })];

    private sealed class SmallReadStream(byte[] data, int limit) : MemoryStream(data)
    {
        public override int Read(byte[] destination, int offset, int count) => base.Read(destination, offset, Math.Min(count, limit));
    }
}

[GenerateBinder]
public partial record BatchRow
{
    public int Id { get; set; }
    public decimal Amount { get; set; }
    public byte Byte { get; set; }
    public char Char { get; set; }
    public DateTime Created { get; set; }
    public DateOnly Day { get; set; }
    public double Double { get; set; }
    public TimeSpan Duration { get; set; }
    public bool Flag { get; set; }
    public Guid Guid { get; set; }
    public long Long { get; set; }
    public sbyte SByte { get; set; }
    public short Short { get; set; }
    public float Single { get; set; }
    public TimeOnly Time { get; set; }
    public uint Unsigned { get; set; }
    public ulong UnsignedLong { get; set; }
    public ushort UnsignedShort { get; set; }
}

[GenerateBinder]
public partial class ThrowingBatchRow
{
    internal static int? Rejected { get; set; }

    public int Id
    {
        get;
        set => field = value == Rejected ? throw new InvalidOperationException("Rejected.") : value;
    }
}

[GenerateBinder]
public partial class BatchRowWithoutRule
{
    public int Id { get; set; }
}

[GenerateBinder]
public partial class BatchRowWithRule
{
    [Validate(RangeMin = 0, RangeMax = 50)]
    public int Id { get; set; }
}
