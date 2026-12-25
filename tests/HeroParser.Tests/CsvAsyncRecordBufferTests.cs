using System.IO.Compression;
using System.Text;
using HeroParser.SeparatedValues.Core;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Pins the buffering of <c>Csv.Read&lt;T&gt;().FromFileAsync</c> and <c>FromStreamAsync</c>: large reads when data
/// is available, prompt rows when it is not, and unchanged limits, ownership and row values.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvAsyncRecordBufferTests
{
    private const string HEADER = "Id,Name\n";
    private static readonly TimeSpan waitLimit = TimeSpan.FromSeconds(5);

    /// <summary>Serves at most <c>maxChunk</c> bytes per read; at <c>pauseAt</c> it waits, honoring cancellation.</summary>
    private sealed class ChunkedStream(byte[] data, int maxChunk = int.MaxValue, int pauseAt = int.MaxValue) : Stream
    {
        public int LargestRequest { get; private set; }
        public int BytesServed { get; private set; }
        public bool IsDisposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesServed; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            LargestRequest = Math.Max(LargestRequest, buffer.Length);
            if (BytesServed >= pauseAt)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            int available = Math.Min(data.Length, pauseAt) - BytesServed;
            int count = Math.Min(Math.Min(buffer.Length, maxChunk), available);
            data.AsMemory(BytesServed, count).CopyTo(buffer);
            BytesServed += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private static string CreateCsv(int rows, string newLine = "\n")
    {
        var csv = new StringBuilder("Id,Name").Append(newLine);
        for (int i = 0; i < rows; i++)
            csv.Append(i).Append(i % 3 == 0 ? $",\"name, {i}\"" : $",name {i}").Append(newLine);
        return csv.ToString();
    }

    private static List<string> ExpectedRows(int rows)
        => [.. Enumerable.Range(0, rows).Select(i => i % 3 == 0 ? $"{i}|name, {i}" : $"{i}|name {i}")];

    private static async Task<List<string>> ReadAllAsync(IAsyncEnumerable<CsvAsyncBufferRow> records)
    {
        var rows = new List<string>();
        await foreach (var record in records)
            rows.Add($"{record.Id}|{record.Name}");
        return rows;
    }

    [Fact(Timeout = 15_000)]
    public async Task FromStreamAsync_AsksTheStreamForLargeReads()
    {
        await using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(CreateCsv(10_000)));

        var rows = await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().FromStreamAsync(stream, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ExpectedRows(10_000), rows);
        Assert.True(stream.LargestRequest >= 64 * 1024, $"Largest read request was {stream.LargestRequest} bytes.");
    }

    [Theory(Timeout = 15_000)]
    [InlineData(5)]
    [InlineData(40)]
    [InlineData(int.MaxValue)]
    public async Task FromStreamAsync_LiveStreamGoesSilent_DeliversEveryBufferedRow(int maxChunk)
    {
        byte[] data = Encoding.UTF8.GetBytes(CreateCsv(100));
        await using var stream = new ChunkedStream(data, maxChunk, pauseAt: data.Length);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var records = Csv.Read<CsvAsyncBufferRow>().FromStreamAsync(stream, cancellationToken: cts.Token).GetAsyncEnumerator(cts.Token);

        for (int i = 0; i < 100; i++)
        {
            Assert.True(await records.MoveNextAsync().AsTask().WaitAsync(waitLimit, TestContext.Current.CancellationToken));
            Assert.Equal(i, records.Current.Id);
        }

        var next = records.MoveNextAsync().AsTask();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(waitLimit, TestContext.Current.CancellationToken));
        await records.DisposeAsync().AsTask().WaitAsync(waitLimit, TestContext.Current.CancellationToken);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task FromStreamAsync_HonorsLeaveOpen(bool leaveOpen, bool leaveEarly)
    {
        await using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(CreateCsv(20_000)));

        await foreach (var _ in Csv.Read<CsvAsyncBufferRow>().FromStreamAsync(stream, leaveOpen, TestContext.Current.CancellationToken))
        {
            if (leaveEarly)
                break;
        }

        Assert.Equal(!leaveOpen, stream.IsDisposed);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(0, "\n")]
    [InlineData(1, "\n")]
    [InlineData(1, "\r\n")]
    [InlineData(20_000, "\r\n")]
    public async Task FromFileAsync_PlainAndGzip_ReadsEveryRow(int rowCount, string newLine)
    {
        byte[] data = Encoding.UTF8.GetBytes(CreateCsv(rowCount, newLine));
        string path = Path.Join(Path.GetTempPath(), $"hp-buffer-{Guid.NewGuid():N}.csv");
        string gzipPath = path + ".gz";
        try
        {
            await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
            await using (var gzip = new GZipStream(File.Create(gzipPath), CompressionLevel.Fastest))
                await gzip.WriteAsync(data, TestContext.Current.CancellationToken);

            Assert.Equal(ExpectedRows(rowCount), await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().FromFileAsync(path, TestContext.Current.CancellationToken)));
            Assert.Equal(ExpectedRows(rowCount), await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().FromFileAsync(gzipPath, TestContext.Current.CancellationToken)));
        }
        finally
        {
            File.Delete(path);
            File.Delete(gzipPath);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FromFileAsync_EmptyFile_YieldsNothing()
    {
        string path = Path.GetTempFileName();
        try
        {
            Assert.Empty(await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().FromFileAsync(path, TestContext.Current.CancellationToken)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FromFileAsync_ReleasesTheFileAfterTheLastRow_WithoutDispose()
    {
        string path = Path.Join(Path.GetTempPath(), $"hp-release-{Guid.NewGuid():N}.csv");
        try
        {
            await File.WriteAllTextAsync(path, CreateCsv(10), TestContext.Current.CancellationToken);
            var records = Csv.Read<CsvAsyncBufferRow>().FromFileAsync(path, TestContext.Current.CancellationToken)
                .GetAsyncEnumerator(TestContext.Current.CancellationToken);
            while (await records.MoveNextAsync())
            {
            }

            await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
            }

            Assert.False(await records.MoveNextAsync());
            await records.DisposeAsync();
            await records.DisposeAsync();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FromStreamAsync_CanBeEnumeratedAgain_AfterRewinding()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(CreateCsv(50)));
        var records = Csv.Read<CsvAsyncBufferRow>().FromStreamAsync(stream, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ExpectedRows(50), await ReadAllAsync(records));
        stream.Position = 0;
        Assert.Equal(ExpectedRows(50), await ReadAllAsync(records));
    }

    [Fact(Timeout = 15_000)]
    public async Task FromStreamAsync_InvalidValue_ThrowsOnceThenEnds()
    {
        await using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(HEADER + "1,a\nnot-a-number,b\n3,c\n"));
        await using var records = Csv.Read<CsvAsyncBufferRow>().FromStreamAsync(stream, leaveOpen: false, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        Assert.True(await records.MoveNextAsync());
        await Assert.ThrowsAnyAsync<Exception>(async () => await records.MoveNextAsync());
        Assert.True(stream.IsDisposed);
        Assert.False(await records.MoveNextAsync());
    }

    [Fact(Timeout = 15_000)]
    public async Task FromStreamAsync_CanceledBetweenBufferedRows_Throws()
    {
        await using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(CreateCsv(100)));
        using var cts = new CancellationTokenSource();
        await using var records = Csv.Read<CsvAsyncBufferRow>().FromStreamAsync(stream, cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(cts.Token);

        Assert.True(await records.MoveNextAsync());
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await records.MoveNextAsync());
    }

    [Theory(Timeout = 15_000)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public async Task CreateAsyncStreamReader_FileEndsNearTheBufferEdge_ReadsEveryRow(int fileLength)
    {
        string path = Path.Join(Path.GetTempPath(), $"hp-edge-{Guid.NewGuid():N}.csv");
        try
        {
            string csv = string.Concat(Enumerable.Repeat("ab,cd\n", 1_000))[..fileLength];
            await File.WriteAllTextAsync(path, csv, TestContext.Current.CancellationToken);
            int expected = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

            await using var reader = Csv.CreateAsyncStreamReader(path, bufferSize: 4096);
            int rows = 0;
            while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
                rows++;

            Assert.Equal(expected, rows);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A comment is not a row: when a read ends inside it, the rest of its line must not become a record.
    [Theory(Timeout = 15_000)]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Comments_SplitAtEveryByte_YieldNoRecords(string newLine)
    {
        byte[] data = Encoding.UTF8.GetBytes(string.Join(newLine, "# top, 0", "Id,Name", "1,a", "# one, \"two", "2,b", "#", "3,c", "# end, 9"));
        for (int chunk = 1; chunk <= data.Length; chunk++)
        {
            await using var recordStream = new ChunkedStream(data, chunk);
            Assert.Equal(["1|a", "2|b", "3|c"], await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().WithCommentCharacter('#')
                .FromStreamAsync(recordStream, cancellationToken: TestContext.Current.CancellationToken)));

            await using var rowStream = new ChunkedStream(data, chunk);
            await using var reader = Csv.CreateAsyncStreamReader(rowStream, new CsvReadOptions { CommentCharacter = '#' });
            var rows = new List<string>();
            while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
                rows.Add(string.Join('|', reader.Current.ToStringArray()));
            Assert.Equal(["Id|Name", "1|a", "2|b", "3|c"], rows);
        }
    }

    [Theory(Timeout = 15_000)]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public async Task Comments_LongerThanTheRowLimit_AreSkipped(string newLine)
    {
        foreach (int commentLength in new[] { 19, 20, 21, 22, 23, 200, 5_000 })
        {
            byte[] data = Encoding.UTF8.GetBytes(string.Join(newLine, "Id,Name", "1,a", "#" + new string('c', commentLength), "2,b", ""));
            foreach (int chunk in new[] { 1, 7, 20, 21, 22, 23, int.MaxValue })
            {
                await using var stream = new ChunkedStream(data, chunk);
                Assert.Equal(["1|a", "2|b"], await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().WithCommentCharacter('#').WithMaxRowSize(20)
                    .FromStreamAsync(stream, cancellationToken: TestContext.Current.CancellationToken)));

                await using var rowStream = new ChunkedStream(data, chunk);
                await using var reader = Csv.CreateAsyncStreamReader(rowStream, new CsvReadOptions { CommentCharacter = '#', MaxRowSize = 20, TrackSourceLineNumbers = true });
                var lines = new List<int>();
                while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
                    lines.Add(reader.Current.SourceLineNumber);
                Assert.Equal([1, 2, 4], lines);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FromFileAsync_LargeFileWithComments_ReadsOnlyTheRecords()
    {
        string path = Path.Join(Path.GetTempPath(), $"hp-comments-{Guid.NewGuid():N}.csv");
        try
        {
            var csv = new StringBuilder(HEADER);
            for (int i = 0; i < 20_000; i++)
                csv.Append("# note, ").Append(i).Append(", with, several, commas\n").Append(i).Append(i % 3 == 0 ? $",\"name, {i}\"\n" : $",name {i}\n");
            await File.WriteAllTextAsync(path, csv.ToString(), TestContext.Current.CancellationToken);

            Assert.Equal(ExpectedRows(20_000), await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().WithCommentCharacter('#').FromFileAsync(path, TestContext.Current.CancellationToken)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A caller's FileStream may still be written to, so only a read that returns nothing ends it.
    [Fact(Timeout = 15_000)]
    public async Task FromStreamAsync_FileGrowsWhileReading_ReturnsTheAppendedRow()
    {
        string path = Path.Join(Path.GetTempPath(), $"hp-grow-{Guid.NewGuid():N}.csv");
        try
        {
            await File.WriteAllTextAsync(path, HEADER + "1,a\n", TestContext.Current.CancellationToken);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await using var records = Csv.Read<CsvAsyncBufferRow>().FromStreamAsync(stream, cancellationToken: TestContext.Current.CancellationToken)
                .GetAsyncEnumerator(TestContext.Current.CancellationToken);

            Assert.True(await records.MoveNextAsync());
            await using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                await writer.WriteAsync("2,b\n"u8.ToArray(), TestContext.Current.CancellationToken);

            Assert.True(await records.MoveNextAsync());
            Assert.Equal(2, records.Current.Id);
            Assert.False(await records.MoveNextAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }

    // The limits sit well below the 64 KB read size, so one read already holds more than they allow.
    [Theory(Timeout = 15_000)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public async Task FromStreamAsync_RowOverMaxRowSize_Throws(int maxChunk)
    {
        byte[] data = Encoding.UTF8.GetBytes(HEADER + "1," + new string('x', 200_000) + "\n");
        await using var stream = new ChunkedStream(data, maxChunk);

        await Assert.ThrowsAsync<CsvException>(() => ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().WithMaxRowSize(1_000).FromStreamAsync(stream, cancellationToken: TestContext.Current.CancellationToken)));

        Assert.True(stream.BytesServed <= 2 * 64 * 1024, $"Read {stream.BytesServed} bytes before enforcing the limit.");
    }

    [Theory(Timeout = 15_000)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public async Task FromStreamAsync_InputOverMaxInputSize_Throws(int maxChunk)
    {
        byte[] data = Encoding.UTF8.GetBytes(CreateCsv(500));
        await using var allowed = new ChunkedStream(data, maxChunk);
        await using var rejected = new ChunkedStream(data, maxChunk);

        Assert.Equal(ExpectedRows(500), await ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().WithMaxInputSize(data.Length).FromStreamAsync(allowed, cancellationToken: TestContext.Current.CancellationToken)));
        await Assert.ThrowsAsync<CsvException>(() => ReadAllAsync(Csv.Read<CsvAsyncBufferRow>().WithMaxInputSize(data.Length - 1).FromStreamAsync(rejected, cancellationToken: TestContext.Current.CancellationToken)));
    }
}

[GenerateBinder]
public sealed class CsvAsyncBufferRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}
