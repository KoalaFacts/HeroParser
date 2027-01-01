// See HtbStreamWriterBufferTests for why the gateway is aliased.
using HeroParser.Htbs;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary>
/// Structs must keep the values that are read into them, with and without a source-generated binder, whatever columns
/// the file has and however large a record is.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbStructRecordTests
{
    [Theory]
    [InlineData(5, 1 << 20)]
    [InlineData(5, 7)]
    [InlineData(100_000, 1 << 20)]
    [InlineData(100_000, 5000)]
    public async Task SameColumns_KeepTheirValues(int textLength, int bytesPerRead)
    {
        StructRow[] rows = [.. Enumerable.Range(1, 20).Select(i => new StructRow { Count = i % 3 == 0 ? null : i, Id = i, Text = Text(i, textLength) })];
        StructPlainRow[] plainRows = [.. rows.Select(r => new StructPlainRow { Count = r.Count, Id = r.Id, Text = r.Text })];

        await ReadsAsync(rows, HtbApi.WriteToBytes(rows), bytesPerRead);
        await ReadsAsync(plainRows, HtbApi.WriteToBytes(plainRows), bytesPerRead);
    }

    [Theory]
    [InlineData(5, 1 << 20)]
    [InlineData(5, 7)]
    [InlineData(100_000, 5000)]
    public async Task OtherColumns_AreBoundByName(int textLength, int bytesPerRead)
    {
        StructOtherLayout[] source = [.. Enumerable.Range(1, 20).Select(i => new StructOtherLayout { Before = i % 2 == 0 ? null : "skipped", Id = i, Middle = i, Text = Text(i, textLength) })];
        byte[] file = HtbApi.WriteToBytes(source);

        await ReadsAsync([.. source.Select(r => new StructRow { Id = r.Id, Text = r.Text })], file, bytesPerRead);
        await ReadsAsync([.. source.Select(r => new StructPlainRow { Id = r.Id, Text = r.Text })], file, bytesPerRead);
    }

    [Fact]
    public async Task NullInAColumnThatIsNotNullable_ReportsCorruptData()
    {
        byte[] file = HtbApi.WriteToBytes([new StructNullableId { Id = null, Text = "x" }]);

        await ReportsCorruptDataAsync<StructRow>(file);
        await ReportsCorruptDataAsync<StructPlainRow>(file);
    }

    [Fact]
    public async Task FileCutInsideALargeStruct_ReportsCorruptData()
    {
        byte[] file = HtbApi.WriteToBytes([new StructRow { Id = 1, Text = new string('x', 200_000) }]);

        await ReportsCorruptDataAsync<StructRow>(file[..^1]);
        await ReportsCorruptDataAsync<StructPlainRow>(file[..^1]);
    }

    [Fact]
    public async Task RecordWithTooManyLargeColumns_StopsAtTheLimit()
    {
        // The struct doesn't use the large columns, but has to be in the buffer completely.
        const int LENGTH = 60 * 1024 * 1024;
        byte[] value = new byte[LENGTH];
        using var file = new MemoryStream(5 * LENGTH + 1024);
        HtbApi.WriteToStream(file, [new StructLargeColumns { A = value, B = value, C = value, D = value, E = value, Id = 1 }]);
        file.Position = 0;

        var exception = await Assert.ThrowsAsync<HtbException>(() => ReadAsync(HtbApi.Read<StructRow>().FromStreamAsync(file, cancellationToken: TestContext.Current.CancellationToken)));
        Assert.Equal(HtbErrorCode.LimitExceeded, exception.ErrorCode);
    }

    private static string? Text(int i, int length) => i % 4 == 0 ? null : new string('t', length + i);

    private static async Task ReadsAsync<T>(T[] expected, byte[] file, int bytesPerRead) where T : new()
    {
        foreach (var reader in new[] { HtbApi.Read<T>(), HtbApi.Read<T>().OnError((_, _) => HtbDeserializeErrorAction.SkipRecord) })
        {
            Assert.Equal(expected, reader.FromStream(new ShortReadStream(file, bytesPerRead)));
            Assert.Equal(expected, reader.ToList(new ShortReadStream(file, bytesPerRead)));
            Assert.Equal(expected, await ReadAsync(reader.FromStreamAsync(new ShortReadStream(file, bytesPerRead))));
        }
    }

    private static async Task ReportsCorruptDataAsync<T>(byte[] file) where T : new()
    {
        var exception = Assert.Throws<HtbException>(() => HtbApi.Read<T>().FromStream(new MemoryStream(file)).ToList());
        Assert.Equal(HtbErrorCode.CorruptData, exception.ErrorCode);
        exception = await Assert.ThrowsAsync<HtbException>(() => ReadAsync(HtbApi.Read<T>().FromStreamAsync(new MemoryStream(file))));
        Assert.Equal(HtbErrorCode.CorruptData, exception.ErrorCode);
    }

    private static async Task<List<T>> ReadAsync<T>(IAsyncEnumerable<T> records)
    {
        var read = new List<T>();
        await foreach (var record in records.WithCancellation(TestContext.Current.CancellationToken))
            read.Add(record);
        return read;
    }

    private sealed class ShortReadStream(byte[] data, int bytesPerRead) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, bytesPerRead));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, bytesPerRead)], cancellationToken);
    }
}

/// <summary>A struct with the source-generated binder.</summary>
[GenerateBinder]
public partial record struct StructRow
{
    public int? Count { get; set; }
    public int Id { get; set; }
    public string? Text { get; set; }
}

/// <summary>The same columns without a source-generated binder.</summary>
public record struct StructPlainRow
{
    public int? Count { get; set; }
    public int Id { get; set; }
    public string? Text { get; set; }
}

/// <summary>Columns that the structs above lack, and none for Count.</summary>
[GenerateBinder]
public partial record StructOtherLayout
{
    public string? Before { get; set; }
    public int Id { get; set; }
    public long Middle { get; set; }
    public string? Text { get; set; }
}

/// <summary>Columns that are too large together.</summary>
[GenerateBinder]
public partial record StructLargeColumns
{
    public byte[]? A { get; set; }
    public byte[]? B { get; set; }
    public byte[]? C { get; set; }
    public byte[]? D { get; set; }
    public byte[]? E { get; set; }
    public int Id { get; set; }
}

/// <summary>Allows a null where the structs above don't.</summary>
[GenerateBinder]
public partial record StructNullableId
{
    public int? Id { get; set; }
    public string? Text { get; set; }
}
