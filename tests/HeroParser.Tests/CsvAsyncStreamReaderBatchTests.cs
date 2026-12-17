using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Streaming;
using System.Text;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvAsyncStreamReaderBatchTests
{
    [Theory(Timeout = 15_000)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(64, false)]
    [InlineData(64, true)]
    [InlineData(4096, false)]
    [InlineData(4096, true)]
    public async Task CurrentBatch_MatchesMoveNextAcrossBuffersAndLineTracking(
        int bufferSize,
        bool trackLineNumbers)
    {
        const string csv = "id,name,note\n1,alpha,\"hello, world\"\n2,beta,\"line1\nline2\"\n3,gamma,plain\n";
        var options = new CsvReadOptions
        {
            MaxColumnCount = 8,
            AllowNewlinesInsideQuotes = true,
            TrackSourceLineNumbers = trackLineNumbers,
        };
        var utf8 = Encoding.UTF8.GetBytes(csv);
        var cancellationToken = TestContext.Current.CancellationToken;

        var expected = await ReadAsync(utf8, options, bufferSize, useBatch: false, cancellationToken);
        var actual = await ReadAsync(utf8, options, bufferSize, useBatch: true, cancellationToken);

        Assert.Equal(expected, actual);
        Assert.Equal(4, actual.Count);
        Assert.Contains("|alpha|\"hello, world\"", actual[1]);
        Assert.Contains("line1\nline2", actual[2]);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(7, false)]
    [InlineData(7, true)]
    [InlineData(4093, false)]
    public async Task CurrentBatch_MatchesMoveNextAcrossTrickledRefillsAndFallbacks(
        int chunk,
        bool trackLineNumbers)
    {
        var sb = new StringBuilder();
        sb.Append("id,text\r\n");
        for (int i = 0; i < 80; i++)
            sb.Append(i).Append(",\"").Append('x', 70 + i % 7).Append("\nline").Append(i).Append("\"\r\n");
        var utf8 = Encoding.UTF8.GetBytes(sb.ToString());
        var options = new CsvReadOptions
        {
            MaxColumnCount = 8,
            MaxRowCount = 200,
            AllowNewlinesInsideQuotes = true,
            TrackSourceLineNumbers = trackLineNumbers,
        };
        var cancellationToken = TestContext.Current.CancellationToken;

        var expected = await ReadAsync(utf8, options, bufferSize: 4096, useBatch: false, cancellationToken, trickleChunk: chunk);
        var actual = await ReadAsync(utf8, options, bufferSize: 4096, useBatch: true, cancellationToken, trickleChunk: chunk);

        Assert.Equal(expected, actual);
        Assert.Equal(81, actual.Count);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentBatch_WorksOnCommentAndPerRowFallbackPaths(bool useComment)
    {
        var csv = useComment
            ? "# header comment\na,b,c\n1,2,3\n# middle comment\n4,5,6\n"
            : "a,b,c\n1,2,3\n4,5,6\n";
        var options = new CsvReadOptions
        {
            MaxColumnCount = 8,
            CommentCharacter = useComment ? '#' : null,
            UseSimdIfAvailable = useComment,
        };
        var utf8 = Encoding.UTF8.GetBytes(csv);
        var cancellationToken = TestContext.Current.CancellationToken;

        var expected = await ReadAsync(utf8, options, bufferSize: 16, useBatch: false, cancellationToken);
        var actual = await ReadAsync(utf8, options, bufferSize: 16, useBatch: true, cancellationToken);

        Assert.Equal(expected, actual);
        Assert.Equal(3, actual.Count);
        Assert.EndsWith(":a|b|c", actual[0]);
        Assert.EndsWith(":1|2|3", actual[1]);
        Assert.EndsWith(":4|5|6", actual[2]);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(12)]
    [InlineData(256)]
    public async Task CurrentBatch_RespectsSkipRowsAcrossBuffers(int bufferSize)
    {
        const string csv = "a,b\n1,2\n3,4\n5,6\n7,8\n9,10\n";
        var options = new CsvReadOptions { MaxColumnCount = 8 };
        var utf8 = Encoding.UTF8.GetBytes(csv);
        var cancellationToken = TestContext.Current.CancellationToken;

        var expected = await ReadAsync(utf8, options, bufferSize, useBatch: false, cancellationToken, skipRows: 2);
        var actual = await ReadAsync(utf8, options, bufferSize, useBatch: true, cancellationToken, skipRows: 2);

        Assert.Equal(expected, actual);
        Assert.Equal(4, actual.Count);
        Assert.StartsWith("3:3:", actual[0]);
        Assert.StartsWith("4:4:", actual[1]);
        Assert.StartsWith("5:5:", actual[2]);
        Assert.StartsWith("6:6:", actual[3]);
    }

    [Fact(Timeout = 15_000)]
    public async Task CurrentBatch_ThrowsWhenAPendingRowExceedsRowCountLimit()
    {
        var utf8 = Encoding.UTF8.GetBytes("a,b\n1,2\n3,4\n");
        var options = new CsvReadOptions { MaxColumnCount = 8, MaxRowCount = 2 };
        using var stream = new MemoryStream(utf8, writable: false);
        await using var reader = Csv.CreateAsyncStreamReader(stream, options, leaveOpen: true, bufferSize: 1024);
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.True(await reader.MoveNextAsync(cancellationToken));
        int yielded = 0;
        var exception = Assert.Throws<CsvException>(() =>
        {
            foreach (var row in reader.CurrentBatch)
            {
                yielded++;
                Assert.Equal(2, row.ColumnCount);
            }
        });

        Assert.Equal(2, yielded);
        Assert.Equal(CsvErrorCode.TooManyRows, exception.ErrorCode);
        Assert.Throws<InvalidOperationException>(() => _ = reader.Current);
        Assert.Throws<InvalidOperationException>(() => _ = reader.CurrentBatch);
    }

    [Fact(Timeout = 15_000)]
    public async Task CurrentBatch_RequiresAReadAndAUsableReader()
    {
        var utf8 = Encoding.UTF8.GetBytes("a,b\n");
        using var stream = new MemoryStream(utf8, writable: false);
        var reader = Csv.CreateAsyncStreamReader(stream, leaveOpen: true, bufferSize: 64);

        Assert.Throws<InvalidOperationException>(() => _ = reader.CurrentBatch);

        var cancellationToken = TestContext.Current.CancellationToken;
        Assert.True(await reader.MoveNextAsync(cancellationToken));
        Assert.False(await reader.MoveNextAsync(cancellationToken));
        Assert.Throws<InvalidOperationException>(() => _ = reader.CurrentBatch);

        await reader.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => _ = reader.CurrentBatch);
    }

    [Fact(Timeout = 15_000)]
    public async Task CurrentBatch_SequenceIsExhaustibleAndReusableFromTheLastCurrentRow()
    {
        var utf8 = Encoding.UTF8.GetBytes("a,b\n1,2\n3,4\n");
        var options = new CsvReadOptions { MaxColumnCount = 8 };
        using var stream = new MemoryStream(utf8, writable: false);
        await using var reader = Csv.CreateAsyncStreamReader(stream, options, leaveOpen: true, bufferSize: 1024);
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.True(await reader.MoveNextAsync(cancellationToken));
        var firstPass = new List<string>();
        foreach (var row in reader.CurrentBatch)
            firstPass.Add(string.Join('|', row.ToStringArray()));
        Assert.Equal(["a|b", "1|2", "3|4"], firstPass);

        // Current still points at the last row of the batch and remains borrowable until the next advance.
        Assert.Equal("3|4", string.Join('|', reader.Current.ToStringArray()));
        var tail = new List<string>();
        foreach (var row in reader.CurrentBatch)
            tail.Add(string.Join('|', row.ToStringArray()));
        Assert.Equal(["3|4"], tail);

        Assert.False(await reader.MoveNextAsync(cancellationToken));
    }

    private static async Task<List<string>> ReadAsync(
        byte[] utf8,
        CsvReadOptions options,
        int bufferSize,
        bool useBatch,
        CancellationToken cancellationToken,
        int skipRows = 0,
        int trickleChunk = 0)
    {
        using Stream stream = trickleChunk > 0
            ? new TrickleStream(utf8, trickleChunk)
            : new MemoryStream(utf8, writable: false);
        await using var reader = skipRows == 0
            ? Csv.CreateAsyncStreamReader(stream, options, leaveOpen: true, bufferSize: bufferSize)
            : new CsvAsyncStreamReader(stream, options, leaveOpen: true, initialBufferSize: bufferSize, skipRows: skipRows);
        var rows = new List<string>();

        while (await reader.MoveNextAsync(cancellationToken))
        {
            if (useBatch)
            {
                foreach (var row in reader.CurrentBatch)
                    rows.Add(Format(row));
            }
            else
            {
                rows.Add(Format(reader.Current));
            }
        }

        return rows;
    }

    private static string Format(CsvRow<byte> row)
        => $"{row.LineNumber}:{row.SourceLineNumber}:{string.Join('|', row.ToStringArray())}";

    /// <summary>A stream that returns at most <c>chunk</c> bytes per read so buffers refill in odd increments.</summary>
    private sealed class TrickleStream(byte[] data, int chunk) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(Math.Min(count, chunk), data.Length - position);
            Array.Copy(data, position, buffer, offset, n);
            position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = Math.Min(Math.Min(buffer.Length, chunk), data.Length - position);
            data.AsSpan(position, n).CopyTo(buffer.Span);
            position += n;
            return ValueTask.FromResult(n);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
