// See HtbStreamWriterBufferTests for why the gateway is aliased.
using HeroParser.Htbs;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary><c>ToList(stream)</c> must return what <c>FromStream(stream).ToList()</c> returns.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbReadToListTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(5_000)]
    public void AnyCount_MatchesEnumeration(int count)
    {
        var rows = CreateRows(count, i => i % 50);
        byte[] file = HtbApi.WriteToBytes(rows);

        Assert.Equal(rows, HtbApi.Read<WholeRecordRow>().ToList(new MemoryStream(file)));
        Assert.Equal(rows, HtbApi.Read<WholeRecordRow>().ToList(new UnseekableStream(file)));
    }

    [Fact]
    public void MisleadingFirstRecords_DoNotChangeTheResult()
    {
        var growing = CreateRows(3_000, i => i / 10);
        var shrinking = CreateRows(3_000, i => 300 - i / 10);

        Assert.Equal(growing, HtbApi.Read<WholeRecordRow>().ToList(new MemoryStream(HtbApi.WriteToBytes(growing))));
        Assert.Equal(shrinking, HtbApi.Read<WholeRecordRow>().ToList(new MemoryStream(HtbApi.WriteToBytes(shrinking))));
    }

    [Fact]
    public void EvenRecords_LeaveLittleUnusedCapacity()
    {
        byte[] file = HtbApi.WriteToBytes(CreateRows(5_000, _ => 8));

        Assert.InRange(HtbApi.Read<WholeRecordRow>().ToList(new MemoryStream(file)).Capacity, 5_000, 5_500);
    }

    [Fact]
    public void StreamPositionAndRowOptions_AreRespected()
    {
        var rows = CreateRows(200, _ => 5);
        var stream = new MemoryStream([1, 2, 3, .. HtbApi.WriteToBytes(rows)]) { Position = 3 };

        Assert.Equal(rows[150..], HtbApi.Read<WholeRecordRow>().SkipRows(150).ToList(stream));
        stream.Position = 3;
        Assert.Throws<HtbException>(() => HtbApi.Read<WholeRecordRow>().WithMaxRows(100).ToList(stream));
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void OwnedStream_IsClosedAfterReadingAndOnErrors()
    {
        byte[] file = HtbApi.WriteToBytes(CreateRows(2, _ => 5));
        var complete = new MemoryStream(file);
        var truncated = new MemoryStream(file[..^1]);
        var badOptions = new MemoryStream(file);

        Assert.Equal(2, HtbApi.Read<WholeRecordRow>().ToList(complete, leaveOpen: false).Count);
        Assert.Throws<HtbException>(() => HtbApi.Read<WholeRecordRow>().ToList(truncated, leaveOpen: false));
        Assert.ThrowsAny<Exception>(() => HtbApi.Read<WholeRecordRow>().WithMaxRows(-1).ToList(badOptions, leaveOpen: false));
        Assert.Throws<ArgumentNullException>(() => HtbApi.Read<WholeRecordRow>().ToList(null!));

        Assert.False(complete.CanRead);
        Assert.False(truncated.CanRead);
        Assert.False(badOptions.CanRead);
    }

    private static List<WholeRecordRow> CreateRows(int count, Func<int, int> nameLength)
        => [.. Enumerable.Range(0, count).Select(i => new WholeRecordRow { Id = i, Amount = i, Name = new string('n', nameLength(i)) })];

    private sealed class UnseekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
