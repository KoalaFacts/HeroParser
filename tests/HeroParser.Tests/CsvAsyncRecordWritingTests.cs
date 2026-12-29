using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

/// <summary>Asynchronous record writing fills the buffer synchronously, and must give the same output as the synchronous writer.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvAsyncRecordWritingTests
{
    [Theory]
    [InlineData(1, 3)]
    [InlineData(3_000, 40)]
    [InlineData(20, 5_000)]
    [InlineData(3, 100_000)]
    public async Task Records_OfAnySize_EqualSynchronousOutput(int rows, int textLength)
    {
        var records = CreateRecords(rows, textLength);
        using var expected = new MemoryStream();
        Csv.Write<AsyncWriteRow>().ToStream(expected, records, leaveOpen: true);

        using var fromList = new MemoryStream();
        await Csv.Write<AsyncWriteRow>().ToStreamAsync(fromList, records, cancellationToken: TestContext.Current.CancellationToken);
        using var fromAsync = new MemoryStream();
        await Csv.Write<AsyncWriteRow>().ToStreamAsync(fromAsync, ToAsync(records), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Encoding.UTF8.GetString(expected.ToArray()), Encoding.UTF8.GetString(fromList.ToArray()));
        Assert.Equal(expected.ToArray(), fromAsync.ToArray());
    }

    [Fact]
    public async Task Fields_BeforeAndAfterRecords_StayInOrder()
    {
        using var stream = new MemoryStream();
        var options = new CsvWriteOptions { NewLine = "\n" };
        await using (var writer = new CsvAsyncStreamWriter(stream, options, new UTF8Encoding(false), leaveOpen: true))
        {
            var records = CsvRecordWriterFactory.GetWriter<AsyncWriteRow>(options);
            await writer.WriteRowAsync(["first"], TestContext.Current.CancellationToken);
            await records.WriteRecordsAsync(
                writer, [new AsyncWriteRow { Id = 1, Text = "a,b" }], includeHeader: false, TestContext.Current.CancellationToken);
            await writer.WriteFieldAsync("last", TestContext.Current.CancellationToken);
            await writer.WriteFieldAsync(2, TestContext.Current.CancellationToken);
            await writer.EndRowAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal("first\n1,\"a,b\",0\nlast,2\n", Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task OutputLimit_IsEnforced()
    {
        using var stream = new MemoryStream();
        var exception = await Assert.ThrowsAsync<CsvException>(async () => await Csv.Write<AsyncWriteRow>()
            .WithMaxOutputSize(1_000)
            .ToStreamAsync(stream, CreateRecords(100, 100), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(CsvErrorCode.OutputSizeExceeded, exception.ErrorCode);
    }

    [Fact]
    public async Task Cancellation_StopsWriting()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new MemoryStream();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Csv.Write<AsyncWriteRow>()
            .ToStreamAsync(stream, CancelAfterFirst(cancellation), cancellationToken: cancellation.Token));
    }

    private static AsyncWriteRow[] CreateRecords(int rows, int textLength)
        => [.. Enumerable.Range(0, rows).Select(i => new AsyncWriteRow
        {
            Id = i,
            Text = i % 3 == 0 ? new string('"', textLength / 3) + "é漢" : new string((char)('a' + (i % 26)), textLength),
            Amount = i * -1.25m
        })];

    private static async IAsyncEnumerable<AsyncWriteRow> ToAsync(IEnumerable<AsyncWriteRow> records)
    {
        foreach (var record in records)
        {
            await Task.Yield();
            yield return record;
        }
    }

    private static async IAsyncEnumerable<AsyncWriteRow> CancelAfterFirst(CancellationTokenSource cancellation)
    {
        yield return new AsyncWriteRow();
        await cancellation.CancelAsync();
        yield return new AsyncWriteRow();
    }
}

[GenerateBinder]
public class AsyncWriteRow
{
    public int Id { get; set; }
    public string Text { get; set; } = "";
    public decimal Amount { get; set; }
}
