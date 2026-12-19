using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.SeparatedValues.Core;
using Xunit;

namespace HeroParser.Tests;

[Collection("HardwareCaps")]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPipeRowBlockTests
{
    [Theory(Timeout = 15_000)]
    [InlineData(7, 4096, false)]
    [InlineData(7, 4096, true)]
    [InlineData(17, 64, false)]
    [InlineData(17, 64, true)]
    [InlineData(4093, 4096, false)]
    public async Task Blocks_MatchRowByRowAcrossTrickledSegments(
        int chunk,
        int segment,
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

        var expected = await ReadAsync(utf8, options, blocks: false, cancellationToken, chunk, segment);
        var actual = await ReadAsync(utf8, options, blocks: true, cancellationToken, chunk, segment);

        Assert.Equal(expected, actual);
        Assert.Equal(81, actual.Count);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Blocks_WorkOnCommentAndSimdOffFallbackPaths(bool useComment)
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

        var expected = await ReadAsync(utf8, options, blocks: false, cancellationToken, chunk: 7, segment: 64);
        var actual = await ReadAsync(utf8, options, blocks: true, cancellationToken, chunk: 7, segment: 64);

        Assert.Equal(expected, actual);
        Assert.Equal(3, actual.Count);
    }

    [Fact(Timeout = 15_000)]
    public async Task Blocks_ReportRowCountLimitAfterRowsBeforeTheOffendingRow()
    {
        var utf8 = Encoding.UTF8.GetBytes("a,b\n1,2\n3,4\n");
        var options = new CsvReadOptions { MaxColumnCount = 8, MaxRowCount = 2 };
        var cancellationToken = TestContext.Current.CancellationToken;

        int yielded = 0;
        var exception = await Assert.ThrowsAsync<CsvException>(async () =>
        {
            await foreach (var block in ReadBlocksAsync(utf8, options, cancellationToken, chunk: 7, segment: 4096))
            {
                foreach (var row in block.Span)
                {
                    yielded++;
                    Assert.Equal(2, row.ColumnCount);
                }
            }
        });

        Assert.Equal(2, yielded);
        Assert.Equal(CsvErrorCode.TooManyRows, exception.ErrorCode);
    }

    [Fact(Timeout = 15_000)]
    public async Task Blocks_ObservePreCanceledToken()
    {
        Assert.False(TestContext.Current.CancellationToken.IsCancellationRequested);
        var utf8 = Encoding.UTF8.GetBytes("a,b\n");
        var options = new CsvReadOptions { MaxColumnCount = 8 };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var block in ReadBlocksAsync(utf8, options, cts.Token, chunk: 7, segment: 64))
            {
                Assert.True(block.Count > 0);
            }
        });
    }

    [Fact(Timeout = 15_000)]
    public async Task Blocks_ObserveCancellationBetweenBlocksFromOneWindow()
    {
        Assert.False(TestContext.Current.CancellationToken.IsCancellationRequested);
        var utf8 = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("a,b\n", 300)));
        var options = new CsvReadOptions { MaxColumnCount = 4, MaxRowCount = 1_000 };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stream = new MemoryStream(utf8, writable: false);
        var pipe = PipeReader.Create(stream);
        await using var enumerator = Csv.ReadFromPipeReaderBlocksAsync(pipe, options, cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(256, enumerator.Current.Count);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await enumerator.MoveNextAsync());
    }

    private static async Task<List<string>> ReadAsync(
        byte[] utf8,
        CsvReadOptions options,
        bool blocks,
        CancellationToken cancellationToken,
        int chunk,
        int segment)
    {
        var rows = new List<string>();
        if (blocks)
        {
            await foreach (var block in ReadBlocksAsync(utf8, options, cancellationToken, chunk, segment))
            {
                foreach (var row in block.Span)
                    rows.Add(Format(row));
            }
        }
        else
        {
            await foreach (var row in ReadRowByRowAsync(utf8, options, cancellationToken, chunk, segment))
                rows.Add(Format(row));
        }

        return rows;
    }

    private static async IAsyncEnumerable<CsvPipeRowBlock> ReadBlocksAsync(
        byte[] utf8,
        CsvReadOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        int chunk,
        int segment)
    {
        using var stream = new TrickleStream(utf8, chunk);
        var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(
            bufferSize: segment,
            minimumReadSize: Math.Min(segment, 16),
            leaveOpen: true));
        await foreach (var block in Csv.ReadFromPipeReaderBlocksAsync(pipe, options, cancellationToken))
            yield return block;
    }

    private static async IAsyncEnumerable<CsvPipeRow> ReadRowByRowAsync(
        byte[] utf8,
        CsvReadOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        int chunk,
        int segment)
    {
        using var stream = new TrickleStream(utf8, chunk);
        var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(
            bufferSize: segment,
            minimumReadSize: Math.Min(segment, 16),
            leaveOpen: true));
        await foreach (var row in Csv.ReadFromPipeReaderAsync(pipe, options, cancellationToken))
            yield return row;
    }

    private static string Format(CsvPipeRow row)
    {
        var cells = new string[row.ColumnCount];
        for (int i = 0; i < cells.Length; i++)
            cells[i] = row[i].ToUnquotedString();
        return $"{row.RowNumber}:{row.SourceLineNumber}:{string.Join('|', cells)}";
    }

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
