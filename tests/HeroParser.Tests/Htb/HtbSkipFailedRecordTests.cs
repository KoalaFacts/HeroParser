// See HtbStreamWriterBufferTests for why the gateway is aliased.
using System.Buffers.Binary;
using HeroParser.Htbs;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary>
/// Skips one failing record at every place of a file larger than the read buffer. All other records must be read as if
/// the failing one were not there.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbSkipFailedRecordTests
{
    // The smallest record here takes 37 bytes, so every file is larger than the buffer.
    private const int COUNT = 2_000;
    private const int READ_BUFFER_BYTES = 64 * 1024;
    private const long MARKER = 0x1122334455667788;

    [Theory]
    [InlineData(1 << 20)]
    [InlineData(100)]
    public async Task InvalidValueInTheMiddle_SkipsOnlyThatRecord(int bytesPerRead)
    {
        await SkipsAnywhereAsync(bytesPerRead, (i, bad) => new SkipRow { Id = i, Text = Text(i), When = When(i, bad), ZTail = i, ZText = Text(i + 1) });
        await SkipsAnywhereAsync(bytesPerRead, (i, bad) => new SkipPlainRow { Id = i, Text = Text(i), When = When(i, bad), ZTail = i, ZText = Text(i + 1) });
        await SkipsAnywhereAsync(bytesPerRead, (i, bad) => new SkipFixedRow { Id = i, When = When(i, bad), ZTail = i, ZValue = i });
    }

    [Theory]
    [InlineData(1 << 20)]
    [InlineData(100)]
    public Task Structs_KeepTheirValuesAtTheBufferEnd(int bytesPerRead)
        => SkipsAnywhereAsync(bytesPerRead, (i, bad) => new SkipStructRow { Id = i, Text = Text(i), When = When(i, bad), ZTail = i });

    [Fact]
    public Task ThrowingSetter_SkipsOnlyThatRecord()
        => SkipsAnywhereAsync(1 << 20, (i, bad) => new SkipSetterRow { Id = i, Level = i == bad ? -5 : i, Text = Text(i), ZTail = i });

    [Fact]
    public async Task RecordLargerThanTheBuffer_IsSkippedToItsEnd()
    {
        string large = new('x', 100_000);
        await SkipsOnlyAsync(1, 1 << 20, 3, i => new SkipRow { Id = i, Text = large, When = When(i, 1), ZTail = i, ZText = large });
        await SkipsOnlyAsync(1, 5000, 3, i => new SkipPlainRow { Id = i, Text = large, When = When(i, 1), ZTail = i, ZText = large });
    }

    [Fact]
    public void InvalidLengthAfterTheInvalidValue_ReportsCorruptData()
    {
        byte[] file = WriteWithInvalidDate([new SkipRow { Id = 1, When = new DateTime(MARKER), ZText = "last" }]);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(file.Length - 8), -1);

        var exception = Assert.Throws<HtbException>(
            () => HtbApi.Read<SkipRow>().OnError((_, _) => HtbDeserializeErrorAction.SkipRecord).FromStream(new MemoryStream(file)).ToList());
        Assert.Equal(HtbErrorCode.CorruptData, exception.ErrorCode);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(19_990)]
    public async Task FailingStream_ReturnsEveryRecordOnceAndThrows(int bad)
    {
        // Larger than the read buffer, so that the stream fails after the schema and some records were read.
        const int ROWS = 20_000;
        byte[] file = WriteWithInvalidDate(Enumerable.Range(0, ROWS).Select(i => new SkipRow { Id = i, When = When(i, bad) }).ToArray());
        var expected = Enumerable.Range(0, ROWS).Where(i => i != bad);
        var reader = HtbApi.Read<SkipRow>().OnError((_, _) => HtbDeserializeErrorAction.SkipRecord);

        List<int> ids = [];
        Assert.Throws<IOException>(() =>
        {
            foreach (var row in reader.FromStream(new FailingStream(file)))
                Add(row);
        });
        Assert.Equal(expected, ids);

        ids.Clear();
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var row in reader.FromStreamAsync(new FailingStream(file), cancellationToken: TestContext.Current.CancellationToken))
                Add(row);
        });
        Assert.Equal(expected, ids);

        void Add(SkipRow row)
        {
            ids.Add(row.Id);
            Assert.True(ids.Count <= ROWS, "Records are read again.");
        }
    }

    private static string Text(int i) => new('t', i % 50);

    private static DateTime When(int i, int bad) => new(i == bad ? MARKER : 1000 + i);

    /// <summary>Fails a record here and there, and each of those around the end of the first full buffer.</summary>
    private static async Task SkipsAnywhereAsync<T>(int bytesPerRead, Func<int, int, T> create) where T : new()
    {
        int beforeEdge = 0;
        int size = 0;
        while (size < READ_BUFFER_BYTES)
        {
            beforeEdge += 10;
            size = HtbApi.WriteToBytes(Enumerable.Range(0, beforeEdge).Select(i => create(i, -1))).Length;
        }

        Assert.InRange(beforeEdge, 30, COUNT - 10);
        foreach (int bad in Enumerable.Range(0, COUNT).Where(i => i % 97 == 0 || Math.Abs(i - beforeEdge) < 15))
            await SkipsOnlyAsync(bad, bytesPerRead, COUNT, i => create(i, bad));
    }

    private static async Task SkipsOnlyAsync<T>(int bad, int bytesPerRead, int count, Func<int, T> create) where T : new()
    {
        SkipSetterRow.AllowAnyLevel = true;
        T[] rows = [.. Enumerable.Range(0, count).Select(create)];
        byte[] file = WriteWithInvalidDate(rows);
        T[] expected = [.. rows.Where((_, i) => i != bad)];
        SkipSetterRow.AllowAnyLevel = false;

        int failures = 0;
        var reader = HtbApi.Read<T>().OnError((_, _) =>
        {
            failures++;
            return HtbDeserializeErrorAction.SkipRecord;
        });
        Assert.Equal(expected, reader.FromStream(new ShortReadStream(file, bytesPerRead)));
        Assert.Equal(expected, reader.ToList(new ShortReadStream(file, bytesPerRead)));

        var read = new List<T>();
        await foreach (var row in reader.FromStreamAsync(new ShortReadStream(file, bytesPerRead)).WithCancellation(TestContext.Current.CancellationToken))
            read.Add(row);
        Assert.Equal(expected, read);
        Assert.Equal(3, failures);
    }

    /// <summary>Writes the rows and turns the date with the marker into one that no <see cref="DateTime"/> can hold.</summary>
    private static byte[] WriteWithInvalidDate<T>(T[] rows) where T : new()
    {
        byte[] file = HtbApi.WriteToBytes(rows);
        byte[] marker = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(marker, MARKER);
        int position = file.AsSpan().IndexOf(marker);
        if (position >= 0)
            file.AsSpan(position, 8).Fill(0x7F);
        return file;
    }

    /// <summary>Fails at the end of the data, like a connection that breaks.</summary>
    private sealed class FailingStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
            => Position == Length ? throw new IOException("The connection is gone.") : base.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position == Length ? throw new IOException("The connection is gone.") : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class ShortReadStream(byte[] data, int bytesPerRead) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, bytesPerRead));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, bytesPerRead)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, bytesPerRead)], cancellationToken);
    }
}

/// <summary>A date between other values, with the source-generated binder.</summary>
[GenerateBinder]
public partial record SkipRow
{
    public int Id { get; set; }
    public string Text { get; set; } = "";
    public DateTime When { get; set; }
    public long ZTail { get; set; }
    public string ZText { get; set; } = "";
}

/// <summary>The same columns without a source-generated binder.</summary>
public record SkipPlainRow
{
    public int Id { get; set; }
    public string Text { get; set; } = "";
    public DateTime When { get; set; }
    public long ZTail { get; set; }
    public string ZText { get; set; } = "";
}

/// <summary>Only fixed-size values, which are read in batches.</summary>
[GenerateBinder]
public partial record SkipFixedRow
{
    public int Id { get; set; }
    public DateTime When { get; set; }
    public long ZTail { get; set; }
    public decimal ZValue { get; set; }
}

/// <summary>A struct, which binders can't fill column by column.</summary>
[GenerateBinder]
public partial record struct SkipStructRow
{
    public int Id { get; set; }
    public string Text { get; set; }
    public DateTime When { get; set; }
    public long ZTail { get; set; }
}

/// <summary>A property that rejects some values.</summary>
[GenerateBinder]
public partial record SkipSetterRow
{
    [ThreadStatic]
    internal static bool AllowAnyLevel;

    public int Id { get; set; }

    public int Level
    {
        get;
        set => field = value >= 0 || AllowAnyLevel ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public string Text { get; set; } = "";
    public long ZTail { get; set; }
}
