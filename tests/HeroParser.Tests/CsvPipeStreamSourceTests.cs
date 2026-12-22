using System.IO.Pipelines;
using System.Text;
using HeroParser.SeparatedValues.Core;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Pins how the CSV pipe readers treat a <see cref="PipeReader"/> created over a <see cref="Stream"/>:
/// buffered rows are delivered without starting another stream read, so leaving early never has to wait
/// for (or abandon) a read that the stream refuses to cancel.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPipeStreamSourceTests
{
    private const string ROW = "abc,defghijk\n";
    private static readonly TimeSpan waitLimit = TimeSpan.FromSeconds(5);

    /// <summary>Serves scripted chunks, then hands every further read to <c>onExhausted</c>.</summary>
    private sealed class ScriptedStream(byte[] data, Func<int> nextChunk, Func<CancellationToken, ValueTask<int>> onExhausted) : Stream
    {
        private int position;

        public int ReadsStarted { get; private set; }
        public bool IsDisposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => position; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadsStarted++;
            if (position == data.Length)
                return onExhausted(cancellationToken);

            int count = Math.Min(Math.Min(buffer.Length, nextChunk()), data.Length - position);
            data.AsMemory(position, count).CopyTo(buffer);
            position += count;
            return ValueTask.FromResult(count);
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

    /// <summary>Returns the first chunk, then waits (honoring cancellation) until <see cref="Resume"/>.</summary>
    private sealed class PausingStream(byte[] data, int firstChunk) : MemoryStream(data)
    {
        private readonly TaskCompletionSource resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Resume() => resumed.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= firstChunk)
                await resumed.Task.WaitAsync(Timeout.InfiniteTimeSpan, cancellationToken);
            else
                buffer = buffer[..Math.Min(buffer.Length, firstChunk - (int)Position)];

            return Read(buffer.Span);
        }
    }

    private static byte[] RowBytes(int length)
        => Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(ROW, length / ROW.Length + 1)))[..length];

    private static ScriptedStream NeverEndingStream(int availableBytes)
    {
        var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        return new ScriptedStream(RowBytes(availableBytes), static () => int.MaxValue, _ => new ValueTask<int>(never.Task));
    }

    // 4096 and 8192 fill the default pipe buffer exactly, so "the last read was short" cannot be used
    // to tell that the stream has nothing more to give.
    [Theory(Timeout = 15_000)]
    [InlineData(3000)]
    [InlineData(4096)]
    [InlineData(8192)]
    public async Task ReadFromPipeReader_LeftEarly_DoesNotWaitForUncancellableRead(int availableBytes)
    {
        await using var stream = NeverEndingStream(availableBytes);
        var rows = Csv.ReadFromPipeReaderAsync(PipeReader.Create(stream), cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        Assert.True(await rows.MoveNextAsync().AsTask().WaitAsync(waitLimit, TestContext.Current.CancellationToken));
        Assert.Equal("abc", rows.Current[0].ToString());

        await rows.DisposeAsync().AsTask().WaitAsync(waitLimit, TestContext.Current.CancellationToken);
        Assert.True(stream.IsDisposed);
        Assert.Equal(1, stream.ReadsStarted);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(3000)]
    [InlineData(4096)]
    [InlineData(8192)]
    public async Task PipeSequenceReader_LeftEarly_DoesNotWaitForUncancellableRead(int availableBytes)
    {
        await using var stream = NeverEndingStream(availableBytes);
        var reader = Csv.CreatePipeSequenceReader(PipeReader.Create(stream));

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(waitLimit, TestContext.Current.CancellationToken));

        await reader.DisposeAsync().AsTask().WaitAsync(waitLimit, TestContext.Current.CancellationToken);
        Assert.True(stream.IsDisposed);
        Assert.Equal(1, stream.ReadsStarted);
    }

    [Fact(Timeout = 15_000)]
    public async Task ReadFromPipeReader_LeftEarly_ReleasesAsyncFileBeforeDisposeReturns()
    {
        string path = Path.Join(Path.GetTempPath(), $"hp-pipe-{Guid.NewGuid():N}.csv");
        await File.WriteAllBytesAsync(path, RowBytes(400_000), TestContext.Current.CancellationToken);
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 4096, FileOptions.Asynchronous);
            await foreach (var row in Csv.ReadFromPipeReaderAsync(PipeReader.Create(file), cancellationToken: TestContext.Current.CancellationToken))
            {
                Assert.Equal(2, row.ColumnCount);
                break;
            }

            using var reopened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(400_000, reopened.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ReadFromPipeReader_StreamFailsAfterBufferedRows_DeliversRowsThenThrows()
    {
        await using var stream = new ScriptedStream(
            RowBytes(ROW.Length * 200), static () => int.MaxValue, static _ => ValueTask.FromException<int>(new IOException("link lost")));
        int count = 0;

        var error = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var row in Csv.ReadFromPipeReaderAsync(PipeReader.Create(stream), cancellationToken: TestContext.Current.CancellationToken))
            {
                Assert.Equal("defghijk", row[1].ToString());
                count++;
            }
        });

        Assert.Equal("link lost", error.Message);
        Assert.Equal(200, count);
        Assert.True(stream.IsDisposed);
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeSequenceReader_CanceledWaitThenRetried_LosesNoRows()
    {
        // The first chunk (2,000 bytes) ends inside a row. The next read honors cancellation and yields
        // nothing; the retry then gets the rest of the same data.
        const int FIRST_CHUNK = 2000;
        byte[] data = RowBytes(ROW.Length * 300);
        await using var stream = new PausingStream(data, FIRST_CHUNK);
        await using var reader = Csv.CreatePipeSequenceReader(PipeReader.Create(stream));
        int rows = 0;
        while (rows < FIRST_CHUNK / ROW.Length)
        {
            Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
            rows++;
        }

        using var cancel = new CancellationTokenSource();
        ValueTask<bool> waiting = reader.MoveNextAsync(cancel.Token);
        Assert.False(waiting.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);

        stream.Resume();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal("abc", reader.Current[0].ToString());
            Assert.Equal("defghijk", reader.Current[1].ToString());
            rows++;
        }

        Assert.Equal(300, rows);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task PipeReaders_RandomChunksWithQuotesAndCrLf_MatchInMemoryParser(int seed)
    {
        var random = new Random(seed);
        var csv = new StringBuilder();
        for (int row = 0; row < 3000; row++)
        {
            csv.Append(row).Append(",\"q\"\"").Append('x', random.Next(0, 40)).Append(random.Next(3) == 0 ? "\r\n" : ",").Append("é\",")
                .Append('y', random.Next(0, 60)).Append("\r\n");
        }

        byte[] data = Encoding.UTF8.GetBytes(csv.ToString());
        var options = new CsvReadOptions { AllowNewlinesInsideQuotes = true, TrackSourceLineNumbers = true };
        var expected = new List<string>();
        foreach (var row in Csv.ReadFromByteSpan(data, options))
            expected.Add($"{row.LineNumber}/{row.SourceLineNumber}|{row[0].UnquoteToString()}|{row[1].UnquoteToString()}|{row[2].UnquoteToString()}");

        ScriptedStream Source() => new(
            data,
            () => random.Next(4) == 0 ? random.Next(1, 40) : random.Next(1, 9000),
            static _ => ValueTask.FromResult(0));

        var viaRows = new List<string>();
        await foreach (var row in Csv.ReadFromPipeReaderAsync(PipeReader.Create(Source()), options, TestContext.Current.CancellationToken))
            viaRows.Add($"{row.RowNumber}/{row.SourceLineNumber}|{row[0].ToUnquotedString()}|{row[1].ToUnquotedString()}|{row[2].ToUnquotedString()}");
        Assert.Equal(expected, viaRows);

        var viaSequence = new List<string>();
        await using var reader = Csv.CreatePipeSequenceReader(PipeReader.Create(Source()), options);
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            var row = reader.Current;
            viaSequence.Add($"{row.RowNumber}/{row.SourceLineNumber}|{row[0].ToString()}|{row[1].ToString()}|{row[2].ToString()}");
        }

        Assert.Equal(expected, viaSequence);
    }
}
