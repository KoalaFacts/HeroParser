// See HtbStreamWriterBufferTests for why the gateway is aliased.
using HeroParser.Htbs;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary>
/// The enumerable returned by FromStream must behave like the iterator method it replaced, and files with
/// different headers must not see each other's schema.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbRecordEnumerableTests
{
    private static readonly WholeRecordRow[] rows =
    [
        new WholeRecordRow { Amount = 1m, Id = 1, Name = "first" },
        new WholeRecordRow { Amount = 2m, Id = 2, Name = "second" }
    ];

    private static readonly byte[] file = HtbApi.WriteToBytes(rows);

    [Fact]
    public void Creating_ChecksAndReadsNothing()
    {
        var stream = new TrackedStream(file);
        var records = HtbApi.Read<WholeRecordRow>().WithMaxRows(-1).FromStream(stream, leaveOpen: false);
        var fromNothing = HtbApi.Read<WholeRecordRow>().FromStream(null!);

        Assert.Equal(0, stream.Position);
        Assert.False(stream.IsDisposed);
        Assert.ThrowsAny<Exception>(() => records.GetEnumerator().MoveNext());
        Assert.True(stream.IsDisposed);
        Assert.Throws<ArgumentNullException>(() => fromNothing.GetEnumerator().MoveNext());
    }

    [Fact]
    public void SecondEnumeration_ReadsTheStreamAgain()
    {
        var stream = new TrackedStream(file);
        var records = HtbApi.Read<WholeRecordRow>().FromStream(stream);

        Assert.Equal(rows, records);
        stream.Position = 0;
        Assert.Equal(rows, records);
        Assert.False(stream.IsDisposed);
    }

    [Fact]
    public void EndAndEarlyExit_CloseAnOwnedStream()
    {
        var read = new TrackedStream(file);
        using var toEnd = HtbApi.Read<WholeRecordRow>().FromStream(read, leaveOpen: false).GetEnumerator();
        Assert.True(toEnd.MoveNext());
        Assert.True(toEnd.MoveNext());
        Assert.False(read.IsDisposed);
        Assert.False(toEnd.MoveNext());
        Assert.True(read.IsDisposed);
        Assert.False(toEnd.MoveNext());

        var left = new TrackedStream(file);
        Assert.Equal(rows[0], HtbApi.Read<WholeRecordRow>().FromStream(left, leaveOpen: false).First());
        Assert.True(left.IsDisposed);
    }

    [Fact]
    public void Error_ClosesAnOwnedStreamAndEndsTheEnumeration()
    {
        var stream = new TrackedStream(file[..^1]);
        var records = HtbApi.Read<WholeRecordRow>().FromStream(stream, leaveOpen: false).GetEnumerator();

        Assert.True(records.MoveNext());
        Assert.Throws<HtbException>(() => records.MoveNext());
        Assert.True(stream.IsDisposed);
        Assert.False(records.MoveNext());
    }

    [Fact]
    public async Task FilesWithDifferentHeaders_KeepTheirOwnSchema()
    {
        byte[] other = HtbApi.WriteToBytes([new WholeRecordOtherLayout()]);

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(["Amount", "Count", "Id", "Name"], ColumnNames(file));
            Assert.Equal(ColumnNames(other), await ColumnNamesAsync(other));
            Assert.NotEqual(ColumnNames(file), ColumnNames(other));
            Assert.Equal(rows, HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(file)));
        }

        // A header that differs only in its last byte.
        byte[] renamed = [.. file];
        int lastNameByte = file.AsSpan().IndexOf("Name"u8) + 3;
        renamed[lastNameByte] = (byte)'E';
        Assert.Equal("NamE", ColumnNames(renamed)[^1]);
    }

    private static string[] ColumnNames(byte[] data)
    {
        using var reader = new HeroParser.Htbs.Reading.HtbStreamReader(new MemoryStream(data));
        return [.. reader.ParseHeader().Columns.Select(c => c.Name)];
    }

    private static async Task<string[]> ColumnNamesAsync(byte[] data)
    {
        await using var reader = new HeroParser.Htbs.Reading.HtbStreamReader(new MemoryStream(data));
        return [.. (await reader.ParseHeaderAsync()).Columns.Select(c => c.Name)];
    }

    private sealed class TrackedStream(byte[] data) : MemoryStream(data)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
