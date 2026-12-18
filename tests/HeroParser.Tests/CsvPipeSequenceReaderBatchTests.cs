using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using Xunit;

namespace HeroParser.Tests;

[Collection("HardwareCaps")]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPipeSequenceReaderBatchTests
{
    [Theory(Timeout = 15_000)]
    [InlineData(7, 4096, false)]
    [InlineData(7, 4096, true)]
    [InlineData(17, 64, false)]
    [InlineData(17, 64, true)]
    [InlineData(4093, 4096, false)]
    public async Task CurrentBatch_MatchesMoveNextAcrossTrickledSegments(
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

        var expected = await ReadAsync(utf8, options, useBatch: false, cancellationToken, chunk, segment);
        var actual = await ReadAsync(utf8, options, useBatch: true, cancellationToken, chunk, segment);

        Assert.Equal(expected, actual);
        Assert.Equal(81, actual.Count);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CurrentBatch_WorksOnCommentAndSimdOffFallbackPaths(bool useComment)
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

        var expected = await ReadAsync(utf8, options, useBatch: false, cancellationToken, chunk: 7, segment: 64);
        var actual = await ReadAsync(utf8, options, useBatch: true, cancellationToken, chunk: 7, segment: 64);

        Assert.Equal(expected, actual);
        Assert.Equal(3, actual.Count);
        Assert.EndsWith(":a|b|c", actual[0]);
        Assert.EndsWith(":1|2|3", actual[1]);
        Assert.EndsWith(":4|5|6", actual[2]);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(12)]
    [InlineData(256)]
    public async Task CurrentBatch_RespectsSkipRowsAcrossBatches(int segment)
    {
        const string csv = "a,b\n1,2\n3,4\n5,6\n7,8\n9,10\n";
        var options = new CsvReadOptions { MaxColumnCount = 8 };
        var utf8 = Encoding.UTF8.GetBytes(csv);
        var cancellationToken = TestContext.Current.CancellationToken;

        var expected = await ReadAsync(utf8, options, useBatch: false, cancellationToken, chunk: 5, segment: segment, skipRows: 2);
        var actual = await ReadAsync(utf8, options, useBatch: true, cancellationToken, chunk: 5, segment: segment, skipRows: 2);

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
        var pipe = PipeReader.Create(stream);
        await using var reader = Csv.CreatePipeSequenceReader(pipe, options);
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
        var pipe = PipeReader.Create(stream);
        var reader = Csv.CreatePipeSequenceReader(pipe);
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.Throws<InvalidOperationException>(() => _ = reader.CurrentBatch);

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
        var pipe = PipeReader.Create(stream);
        await using var reader = Csv.CreatePipeSequenceReader(pipe, options);
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.True(await reader.MoveNextAsync(cancellationToken));
        var firstPass = new List<string>();
        foreach (var row in reader.CurrentBatch)
            firstPass.Add(Format(row));
        Assert.Equal(["1:1:a|b", "2:2:1|2", "3:3:3|4"], firstPass);

        Assert.Equal("3:3:3|4", Format(reader.Current));
        var tail = new List<string>();
        foreach (var row in reader.CurrentBatch)
            tail.Add(Format(row));
        Assert.Equal(["3:3:3|4"], tail);

        Assert.False(await reader.MoveNextAsync(cancellationToken));
    }

    [Theory(Timeout = 15_000)]
    [InlineData(7, 64, false)]
    [InlineData(17, 4096, true)]
    [InlineData(4093, 4096, false)]
    public async Task CurrentBatch_RawRecordAndColumnsMatchAcrossWindows(
        int chunk,
        int segment,
        bool trimFields)
    {
        const string csv = "id,text,note\r\n1,\"a,b\",x\r\n2,plain,y\r\n3,\"quoted\",z\r\n";
        var utf8 = Encoding.UTF8.GetBytes(csv);
        var options = new CsvReadOptions
        {
            MaxColumnCount = 8,
            TrimFields = trimFields,
        };
        var cancellationToken = TestContext.Current.CancellationToken;

        var expected = await ReadRawAsync(utf8, options, useBatch: false, cancellationToken, chunk, segment);
        var actual = await ReadRawAsync(utf8, options, useBatch: true, cancellationToken, chunk, segment);

        Assert.Equal(expected, actual);
        Assert.Equal(4, actual.Count);
        Assert.StartsWith("id,text,note::", actual[0]);
        Assert.Contains("1,\"a,b\",x::", actual[1]);
        Assert.Contains("2,plain,y::", actual[2]);
        Assert.Contains("3,\"quoted\",z::", actual[3]);
    }

    private static async Task<List<string>> ReadAsync(
        byte[] utf8,
        CsvReadOptions options,
        bool useBatch,
        CancellationToken cancellationToken,
        int chunk,
        int segment,
        int skipRows = 0)
    {
        using var stream = new TrickleStream(utf8, chunk);
        var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(
            bufferSize: segment,
            minimumReadSize: Math.Min(segment, 16),
            leaveOpen: true));
        await using var reader = skipRows == 0
            ? Csv.CreatePipeSequenceReader(pipe, options)
            : new CsvPipeSequenceReader(pipe, options, skipRows);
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

    private static string Format(CsvPipeSequenceRow row)
    {
        var cells = new string[row.ColumnCount];
        for (int i = 0; i < cells.Length; i++)
            cells[i] = row[i].ToString();
        return $"{row.RowNumber}:{row.SourceLineNumber}:{string.Join('|', cells)}";
    }

    private static async Task<List<string>> ReadRawAsync(
        byte[] utf8,
        CsvReadOptions options,
        bool useBatch,
        CancellationToken cancellationToken,
        int chunk,
        int segment)
    {
        using var stream = new TrickleStream(utf8, chunk);
        var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(
            bufferSize: segment,
            minimumReadSize: Math.Min(segment, 16),
            leaveOpen: true));
        await using var reader = Csv.CreatePipeSequenceReader(pipe, options);
        var rows = new List<string>();

        while (await reader.MoveNextAsync(cancellationToken))
        {
            if (useBatch)
            {
                foreach (var row in reader.CurrentBatch)
                    rows.Add(SnapshotWithRawRecord(row));
            }
            else
            {
                rows.Add(SnapshotWithRawRecord(reader.Current));
            }
        }

        return rows;
    }

    private static string SnapshotWithRawRecord(CsvPipeSequenceRow row)
        => $"{Encoding.UTF8.GetString(row.RawRecord.ToArray())}::{Format(row)}";

    /// <summary>A stream that returns at most <c>chunk</c> bytes per read so pipes refill in odd increments.</summary>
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
