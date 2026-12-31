// See HtbStreamWriterBufferTests for why the gateway is aliased.
using HeroParser.Htbs;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary>
/// Moves every kind of value across the end of the write buffer, one byte at a time. The buffer starts at 16 KB for
/// streams and at 64 KB for byte arrays, so each output is checked against the one that ends its buffer elsewhere.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbBufferEdgeTests
{
    // More than the header, the null mask and all values of a row, so each of them meets the edge.
    private const int WINDOW = 400;

    [Theory]
    [InlineData(16 * 1024, "")]
    [InlineData(16 * 1024, "a")]
    [InlineData(16 * 1024, "日本")]
    [InlineData(16 * 1024, "twenty ascii letters")]
    [InlineData(64 * 1024, "")]
    [InlineData(64 * 1024, "日本")]
    public async Task ValuesAtTheEndOfTheBuffer_AreWrittenLikeAnywhereElse(int bufferSize, string text)
    {
        for (int length = bufferSize - WINDOW; length <= bufferSize; length++)
        {
            string padding = new('p', length);
            BufferEdgeRow[] rows = [Row(padding, text), Row("", text)];
            BufferEdgePlainRow[] plainRows = [Plain(padding, text), Plain("", text)];

            byte[] expected = HtbApi.WriteToBytes(rows);
            Assert.Equal(rows, HtbApi.Read<BufferEdgeRow>().FromStream(new MemoryStream(expected)));

            Assert.Equal(expected, Write(rows));
            Assert.Equal(expected, await WriteAsync(rows));
            Assert.Equal(expected, await HtbApi.WriteToBytesAsync(rows, cancellationToken: TestContext.Current.CancellationToken));
            byte[] plainExpected = HtbApi.WriteToBytes(plainRows);
            Assert.Equal(plainRows, HtbApi.Read<BufferEdgePlainRow>().FromStream(new MemoryStream(plainExpected)));
            Assert.Equal(plainExpected, Write(plainRows));
            Assert.Equal(plainExpected, await WriteAsync(plainRows));
        }
    }

    private static BufferEdgeRow Row(string padding, string text) => new()
    {
        APadding = padding,
        BText = text,
        CNumber = 7,
        DText = text,
        EAmount = 12.50m,
        FText = null,
        GDate = new DateTime(2026, 12, 31),
        HFlag = true,
        IId = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
        JNumber = null,
        KText = text
    };

    private static BufferEdgePlainRow Plain(string padding, string text)
        => new() { APadding = padding, BText = text, CNumber = 7, DText = text, EAmount = 12.50m, FText = text };

    private static byte[] Write<T>(T[] rows) where T : new()
    {
        using var stream = new NotAMemoryStream();
        HtbApi.WriteToStream(stream, rows, leaveOpen: true);
        return stream.ToArray();
    }

    private static async Task<byte[]> WriteAsync<T>(T[] rows) where T : new()
    {
        using var stream = new NotAMemoryStream();
        await HtbApi.WriteToStreamAsync(stream, rows, leaveOpen: true, cancellationToken: TestContext.Current.CancellationToken);
        return stream.ToArray();
    }

    /// <summary>A type of its own, so that the writer flushes its buffer instead of growing it.</summary>
    private sealed class NotAMemoryStream : MemoryStream;
}

/// <summary>Values of every size next to text, with the source-generated binder.</summary>
[GenerateBinder]
public partial record BufferEdgeRow
{
    public string APadding { get; set; } = "";
    public string BText { get; set; } = "";
    public int CNumber { get; set; }
    public string DText { get; set; } = "";
    public decimal EAmount { get; set; }
    public string? FText { get; set; }
    public DateTime GDate { get; set; }
    public bool HFlag { get; set; }
    public Guid IId { get; set; }
    public long? JNumber { get; set; }
    public string KText { get; set; } = "";
}

/// <summary>The same idea without a source-generated binder.</summary>
public record BufferEdgePlainRow
{
    public string APadding { get; set; } = "";
    public string BText { get; set; } = "";
    public int CNumber { get; set; }
    public string DText { get; set; } = "";
    public decimal EAmount { get; set; }
    public string FText { get; set; } = "";
}
