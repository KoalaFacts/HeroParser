using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Records;
using Xunit;
using Record = HeroParser.Tests.CsvPlainLaneReadingTests.Record;

namespace HeroParser.Tests;

/// <summary>
/// Asynchronous reading takes rows that are already in the buffer in a short way. It must give the same records and
/// errors as the general way, and keep what an async method promises to its caller.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPlainLaneAsyncReadingTests
{
    private const int DOCUMENTS = 300;
    private static readonly TimeSpan waitLimit = TimeSpan.FromSeconds(30);
    private static readonly AsyncLocal<string?> ambient = new();

    /// <summary>Gives at most <paramref name="chunk"/> bytes per read, and every second read completes later.</summary>
    private sealed class ChunkedStream(byte[] data, int chunk) : MemoryStream(data)
    {
        private int reads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (reads++ % 2 == 1)
                await Task.Yield();
            return Read(buffer.Span[..Math.Min(buffer.Length, chunk)]);
        }
    }

    private sealed class PendingStream(byte[] data) : MemoryStream(data)
    {
        private readonly TaskCompletionSource<int> pending = new();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = Read(buffer.Span);
            return read > 0 ? new(read) : new(pending.Task);
        }

        public void Complete() => pending.SetResult(0);
    }

    [GenerateBinder]
    public class Watched
    {
        public int Id
        {
            get;
            set
            {
                if (value < 0)
                    throw new InvalidOperationException($"No {value}");
                ambient.Value = "set by a record";
                field = value;
            }
        }
    }

    [Fact]
    public Task RandomDocuments_GiveTheSameRecordsAsTheGeneralWay() => Bounded(async () =>
    {
        for (int seed = 0; seed < DOCUMENTS; seed++)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(CsvPlainLaneReadingTests.CreateDocument(new Random(seed)));
            string expected = await ReadAsync(Csv.Read<Record>().AllowNewlinesInQuotes().DisableSimd(), utf8, int.MaxValue);
            foreach (int chunk in new[] { int.MaxValue, 700, 61 })
            {
                string actual = await ReadAsync(Csv.Read<Record>().AllowNewlinesInQuotes(), utf8, chunk);
                Assert.True(expected == actual, $"Seed {seed}, chunk {chunk}\nexpected {expected}\nactual   {actual}");
            }
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(20)]
    public Task RowLimits_AreReportedAfterTheRowsBeforeThem(int maxRows) => Bounded(async () =>
    {
        byte[] utf8 = Ids(Enumerable.Range(0, 40));
        var ids = new List<int>();
        var exception = await Assert.ThrowsAsync<CsvException>(async () =>
        {
            await foreach (var record in Csv.Read<Watched>().WithMaxRows(maxRows).FromStreamAsync(new MemoryStream(utf8), cancellationToken: TestContext.Current.CancellationToken))
                ids.Add(record.Id);
        });
        Assert.Equal(CsvErrorCode.TooManyRows, exception.ErrorCode);
        Assert.Equal(Enumerable.Range(0, maxRows - 1), ids);
    });

    [Fact]
    public Task FailingSetter_EndsTheEnumerationAndClosesTheStream() => Bounded(async () =>
    {
        var stream = new MemoryStream(Ids([1, 2, 3, 4, 5, 6, 7, 8, -9, 10]));
        await using var records = Csv.Read<Watched>().FromStreamAsync(stream, leaveOpen: false).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        for (int i = 1; i <= 8; i++)
        {
            Assert.True(await records.MoveNextAsync());
            Assert.Equal(i, records.Current.Id);
        }

        ValueTask<bool> failing = records.MoveNextAsync(); // must not throw here
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await failing);
        Assert.Equal("No -9", exception.Message);
        Assert.False(stream.CanRead);
        Assert.False(await records.MoveNextAsync());
    });

    [Fact]
    public Task SettersDoNotChangeTheContextOfTheCaller() => Bounded(async () =>
    {
        ambient.Value = "caller";
        await foreach (var record in Csv.Read<Watched>().FromStreamAsync(new MemoryStream(Ids(Enumerable.Range(0, 50)))))
        {
            Assert.Equal("caller", ambient.Value);
        }
    });

    [Fact]
    public Task Cancellation_IsSeenBetweenBufferedRows() => Bounded(async () =>
    {
        using var source = new CancellationTokenSource();
        await using var records = Csv.Read<Watched>().FromStreamAsync(new MemoryStream(Ids(Enumerable.Range(0, 50)))).GetAsyncEnumerator(source.Token);
        for (int i = 0; i < 20; i++)
            Assert.True(await records.MoveNextAsync());
        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await records.MoveNextAsync());
    });

    [Fact]
    public Task CallsWhileAReadIsPending_AreRefused() => Bounded(async () =>
    {
        var stream = new PendingStream(Ids(Enumerable.Range(0, 30)));
        await using var records = Csv.Read<Watched>().FromStreamAsync(stream).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        for (int i = 0; i < 30; i++)
            Assert.True(await records.MoveNextAsync());

        Task<bool> last = records.MoveNextAsync().AsTask();
        Assert.False(last.IsCompleted);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await records.MoveNextAsync());
        await Assert.ThrowsAsync<NotSupportedException>(async () => await records.DisposeAsync());
        stream.Complete();
        Assert.False(await last);
    });

    private static Task Bounded(Func<Task> test) => test().WaitAsync(waitLimit, TestContext.Current.CancellationToken);

    private static byte[] Ids(IEnumerable<int> ids) => Encoding.UTF8.GetBytes($"Id\n{string.Join('\n', ids)}\n");

    private static async Task<string> ReadAsync(CsvRecordReaderBuilder<Record> builder, byte[] utf8, int chunk)
    {
        var result = new StringBuilder();
        try
        {
            await foreach (var record in builder.FromStreamAsync(new ChunkedStream(utf8, chunk), leaveOpen: false))
                result.Append(record).Append('\n');
        }
        catch (CsvException exception)
        {
            result.Append(exception.ErrorCode).Append(exception.Message);
        }

        return result.ToString();
    }
}
