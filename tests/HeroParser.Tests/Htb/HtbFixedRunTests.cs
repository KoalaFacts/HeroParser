// See HtbStreamWriterBufferTests for why the gateway is aliased.
using System.Buffers.Binary;
using HeroParser.Htbs;
using HeroParser.Htbs.Reading;
using HeroParser.Htbs.Writing;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary>Generated binders read and write neighboring fixed-size columns together; the bytes must not change.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbFixedRunTests
{
    [Fact]
    public void NeighboringColumns_HaveTheSameBytesAsSingleWrites()
    {
        var rows = CreateRows(300);
        using var expected = new MemoryStream();
        using (var writer = new HtbStreamWriter(expected, leaveOpen: true))
        {
            writer.WriteHeader(HeroParser.Htbs.Records.HtbSchema.FromType<FixedRunRow>());
            foreach (var row in rows)
                WriteOneByOne(writer, row);
        }

        Assert.Equal(expected.ToArray(), HtbApi.WriteToBytes(rows));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(13)]
    [InlineData(1 << 20)]
    public void EveryReadSize_ReturnsTheSameRecords(int bytesPerRead)
    {
        var rows = CreateRows(2_000);

        Assert.Equal(rows, HtbApi.Read<FixedRunRow>().FromStream(new SmallReadStream(HtbApi.WriteToBytes(rows), bytesPerRead)));
    }

    [Fact]
    public void FileCutInsideARun_ReportsCorruptData()
    {
        byte[] file = HtbApi.WriteToBytes(CreateRows(1));
        int recordSize = file.Length - HtbApi.WriteToBytes(CreateRows(0)).Length;

        for (int missing = 1; missing < recordSize; missing++)
        {
            var error = Assert.Throws<HtbException>(() => HtbApi.Read<FixedRunRow>().ToList(new MemoryStream(file[..^missing])));
            Assert.Equal(HtbErrorCode.CorruptData, error.ErrorCode);
        }
    }

    [Fact]
    public void NullInsideARun_IsRejectedForThatColumn()
    {
        byte[] file = HtbApi.WriteToBytes(CreateRows(1));
        int recordSize = file.Length - HtbApi.WriteToBytes(CreateRows(0)).Length;
        file[^recordSize] |= 0b100;

        var error = Assert.Throws<HtbException>(() => HtbApi.Read<FixedRunRow>().ToList(new MemoryStream(file)));
        Assert.Contains($"'{nameof(FixedRunRow.Double)}' is not nullable", error.Message);
    }

    [Fact]
    public void OutputLimit_CountsTheRun()
    {
        var rows = CreateRows(50);
        int size = HtbApi.WriteToBytes(rows).Length;

        Assert.Equal(size, HtbApi.WriteToBytes(rows, new HtbWriteOptions { MaxOutputSize = size }).Length);
        var error = Assert.Throws<HtbException>(() => HtbApi.WriteToBytes(rows, new HtbWriteOptions { MaxOutputSize = size - 1 }));
        Assert.Equal(HtbErrorCode.LimitExceeded, error.ErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailureInsideARun_LeavesNoUnsetBytesInTheOutput(bool nullRecord)
    {
        var good = new FixedRunFailureRow();
        int expected = HtbApi.WriteToBytes([good]).Length + 1; // The null mask of the failed record.
        using var output = new MemoryStream();
        using (var writer = new HtbRecordWriter<FixedRunFailureRow>(output, leaveOpen: true))
        {
            var failing = nullRecord ? null! : new FixedRunFailureRow { Fails = true };
            Assert.ThrowsAny<Exception>(() => writer.WriteRecords([good, failing]));
        }

        Assert.Equal(expected, output.Length);
    }

    [Fact]
    public void InvalidByteCount_ConsumesNothing()
    {
        using var output = new MemoryStream();
        using var writer = new HtbStreamWriter(output, leaveOpen: true);
        Assert.Throws<ArgumentOutOfRangeException>(() => { writer.GetFixedBytes(257); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { writer.GetFixedBytes(-1); });
        BinaryPrimitives.WriteInt32LittleEndian(writer.GetFixedBytes(4), 42);
        writer.Flush();

        using var reader = new HtbStreamReader(new MemoryStream(output.ToArray()));
        Assert.False(reader.IsEndOfStream());
        Assert.False(reader.TryReadFixedBytes(5, out _));
        Assert.False(reader.TryReadFixedBytes(-1, out _));
        Assert.Equal(42, reader.ReadInt32());
    }

    private static void WriteOneByOne(HtbStreamWriter writer, FixedRunRow row)
    {
        // Columns are in alphabetical order.
        writer.WriteMask([(byte)(row.Optional is null ? 0b1000_0000 : 0), 0]);
        writer.WriteDecimal(row.Amount);
        writer.WriteDateTime(row.Created);
        writer.WriteDouble(row.Double);
        writer.WriteTimeSpan(row.Duration);
        writer.WriteBoolean(row.Flag);
        writer.WriteInt32(row.Id);
        writer.WriteInt64(row.Long);
        if (row.Optional is { } optional)
            writer.WriteInt32(optional);
        writer.WriteInt16(row.Short);
        writer.WriteFloat(row.Single);
        writer.WriteByte(row.Small);
        writer.WriteUInt32(row.Unsigned);
        writer.WriteUInt64(row.UnsignedLong);
        writer.WriteUInt16(row.UnsignedShort);
    }

    private static List<FixedRunRow> CreateRows(int count)
        => [.. Enumerable.Range(1, count).Select(i => new FixedRunRow
        {
            Id = -i,
            Double = i * 1.37,
            Single = i * 0.5f,
            Flag = i % 3 == 0,
            Created = new DateTime(2026, 1, 1).AddMinutes(i),
            Amount = i * 3.25m,
            Long = -i * 10_000_000_000,
            Optional = i % 2 == 0 ? null : i,
            Small = (byte)i,
            Short = (short)-i,
            UnsignedShort = (ushort)(65_535 - i),
            Unsigned = uint.MaxValue - (uint)i,
            UnsignedLong = ulong.MaxValue - (ulong)i,
            Duration = TimeSpan.FromSeconds(-i)
        })];

    private sealed class SmallReadStream(byte[] data, int limit) : MemoryStream(data)
    {
        public override int Read(byte[] destination, int offset, int count) => base.Read(destination, offset, Math.Min(count, limit));
    }
}

[GenerateBinder]
public partial record FixedRunRow
{
    public int Id { get; set; }
    public double Double { get; set; }
    public float Single { get; set; }
    public bool Flag { get; set; }
    public DateTime Created { get; set; }
    public decimal Amount { get; set; }
    public long Long { get; set; }
    public int? Optional { get; set; }
    public byte Small { get; set; }
    public short Short { get; set; }
    public ushort UnsignedShort { get; set; }
    public uint Unsigned { get; set; }
    public ulong UnsignedLong { get; set; }
    public TimeSpan Duration { get; set; }
}

[GenerateBinder]
public partial record FixedRunFailureRow
{
    internal bool Fails;

    public int First { get; set; }
    public long Second { get => Fails ? throw new InvalidOperationException("The property failed.") : 2; set { } }
    public double Third { get; set; }
}
