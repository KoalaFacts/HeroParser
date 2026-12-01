using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using HeroParser.SeparatedValues.Core;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Unit tests covering pooled <see cref="CsvPipeRow"/> streaming, <see cref="CsvPipeRow.Clone"/>,
/// O(1) allocation guarantees, <see cref="CsvPipeSequenceReader"/> <see cref="CsvReadOptions.MaxInputSize"/>
/// accounting, and enumerator cancellation.
/// </summary>
public class CsvPipeSlabAndLimitTests
{
    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task ReadFromPipeReader_ClonedRowsAcrossHeaderWidths_PreserveAllColumns()
    {
        var ct = TestContext.Current.CancellationToken;
        var expected = new List<(string Col0, string Col1)>();
        var sb = new StringBuilder();

        for (int i = 0; i < 320; i++)
        {
            string col0 = i switch
            {
                50 or 180 => $"  mid_{i}_{new string('a', 320)}  ",          // > 254 B (2-byte header)
                120 or 260 => $"huge_{i}_{new string('b', 1_400)}",          // grows pooled buffer
                290 => $"giant_{i}_{new string('c', 66_000)}",               // > 65534 B (4-byte header)
                _ => $"r{i}_short"
            };
            string col1 = $"val_{i}";
            expected.Add((col0.Trim(), col1));
            sb.Append(col0).Append(',').Append(col1).Append('\n');
        }

        byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
        var pipe = CreateChunkedPipe(payload, chunkSize: 1_024, ct);
        var options = new CsvReadOptions
        {
            TrimFields = true,
            MaxRowSize = 128 * 1024,
            MaxFieldSize = 128 * 1024
        };

        var cloned = new List<CsvPipeRow>();
        await foreach (var row in Csv.ReadFromPipeReaderAsync(pipe.Reader, options, ct))
        {
            Assert.Equal(expected[cloned.Count].Col0, row[0].ToString());
            Assert.Equal(expected[cloned.Count].Col1, row[1].ToString());
            cloned.Add(row.Clone());
        }

        Assert.Equal(expected.Count, cloned.Count);
        for (int i = 0; i < cloned.Count; i++)
        {
            Assert.Equal(i + 1, cloned[i].RowNumber);
            Assert.Equal(2, cloned[i].ColumnCount);
            Assert.Equal(expected[i].Col0, cloned[i][0].ToString());
            Assert.Equal(expected[i].Col1, cloned[i][1].ToString());
        }

        Assert.Equal(0, default(CsvPipeRow).Clone().ColumnCount);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeSequenceReader_MaxInputSize_ExactAndExceeded_EnforcedCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = Encoding.UTF8.GetBytes("a,b\n1,2\n3,4\n");

        // Exact limit succeeds
        var exactOptions = new CsvReadOptions { MaxInputSize = payload.Length };
        await using var exactReader = Csv.CreatePipeSequenceReader(
            PipeReader.Create(new MemoryStream(payload, writable: false)),
            exactOptions);
        int exactRows = 0;
        while (await exactReader.MoveNextAsync(ct))
        {
            exactRows++;
        }
        Assert.Equal(3, exactRows);

        // One byte over fails
        var overOptions = new CsvReadOptions { MaxInputSize = payload.Length - 1 };
        await using var overReader = Csv.CreatePipeSequenceReader(
            PipeReader.Create(new MemoryStream(payload, writable: false)),
            overOptions);
        var ex = await Assert.ThrowsAsync<CsvException>(async () =>
        {
            while (await overReader.MoveNextAsync(ct))
            {
            }
        });
        Assert.Equal(CsvErrorCode.InvalidOptions, ex.ErrorCode);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeSequenceReader_MaxInputSize_TracksBomAndMultiChunkRefillsAccurately(bool exceedByOneByte)
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] body = Encoding.UTF8.GetBytes("# comment row\nalpha,beta\n\ngamma,delta\nepsilon,zeta\n");
        byte[] payload = [.. bom, .. body];

        long limit = exceedByOneByte ? payload.Length - 1 : payload.Length;
        var options = new CsvReadOptions
        {
            CommentCharacter = '#',
            MaxInputSize = limit
        };

        // Feed scripted 11-byte chunks deterministically so BOM, comments, partial rows,
        // and cumulative byte accounting across multiple refills are always exercised.
        var scriptedReader = new ScriptedChunkPipeReader(payload, chunkSize: 11);
        await using var reader = Csv.CreatePipeSequenceReader(scriptedReader, options);

        if (exceedByOneByte)
        {
            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
            {
                while (await reader.MoveNextAsync(ct))
                {
                }
            });
            Assert.Equal(CsvErrorCode.InvalidOptions, ex.ErrorCode);
            Assert.True(scriptedReader.ReadCount > 1);
        }
        else
        {
            var rows = new List<(string A, string B)>();
            while (await reader.MoveNextAsync(ct))
            {
                rows.Add((reader.Current[0].ToString(), reader.Current[1].ToString()));
            }

            Assert.Equal([("alpha", "beta"), ("gamma", "delta"), ("epsilon", "zeta")], rows);
            Assert.True(scriptedReader.ReadCount > 1);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task ReadFromPipeReader_PreCanceledAndAsyncCanceled_ThrowsOperationCanceledException()
    {
        var ct = TestContext.Current.CancellationToken;

        // Synchronous fast-path pre-canceled check
        using var preCanceledCts = new CancellationTokenSource();
        await preCanceledCts.CancelAsync();
        var prePipe = new Pipe();
        await prePipe.Writer.CompleteAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in Csv.ReadFromPipeReaderAsync(prePipe.Reader, cancellationToken: preCanceledCts.Token))
            {
            }
        });

        // Asynchronous slow-path cancellation while awaiting more pipe data
        var slowPipe = new Pipe();
        await slowPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("a,b\n"), ct);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var enumerator = Csv.ReadFromPipeReaderAsync(slowPipe.Reader, cancellationToken: linkedCts.Token)
            .GetAsyncEnumerator(linkedCts.Token);

        try
        {
            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal("a", enumerator.Current[0].ToString());

            var pendingNext = enumerator.MoveNextAsync();
            Assert.False(pendingNext.IsCompleted);
            await linkedCts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await pendingNext.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            await enumerator.DisposeAsync();
            await slowPipe.Writer.CompleteAsync();
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvPipeReaders_ExactMaxRowSizeWithSplitCrLf_SucceedsAcrossSingleAndMultiSegment()
    {
        var ct = TestContext.Current.CancellationToken;
        const int maxRowSize = 16;
        string row1Payload = new('a', maxRowSize);
        string row2Payload = new('b', maxRowSize);

        var options = new CsvReadOptions
        {
            MaxRowSize = maxRowSize
        };

        // Single-segment ReadFromPipeReaderAsync with \r at end of chunk 1 and \n at start of chunk 2.
        await AssertSplitCrLfReadFromPipeReaderAsync(
            Encoding.UTF8.GetBytes(row1Payload + "\r\n" + row2Payload + "\n"),
            maxRowSize + 1,
            options,
            ct);

        // Exact maxRowSize row where '\r' arrives at the end of a separate segment and '\n' in the next segment.
        {
            byte[] singleSeg1 = Encoding.UTF8.GetBytes(row1Payload);
            byte[] singleSeg2 = "\r"u8.ToArray();
            byte[] singleSeg3 = Encoding.UTF8.GetBytes("\n" + row2Payload + "\n");
            var s1 = new SeqSegment(singleSeg1, 0);
            var s2 = s1.Append(singleSeg2);
            var s3 = s2.Append(singleSeg3);
            var seq = new ReadOnlySequence<byte>(s1, 0, s3, singleSeg3.Length);
            var seqPipe = new FixedReadSequencePipeReader(seq);

            await using var seqReader = Csv.CreatePipeSequenceReader(seqPipe, options);
            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(row1Payload, seqReader.Current[0].ToString());
            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(row2Payload, seqReader.Current[0].ToString());
            Assert.False(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // Exact maxRowSize row terminating cleanly with split CRLF on PipeSequenceReader chunks.
        {
            var chunkPipe = new ScriptedChunkPipeReader(
                Encoding.UTF8.GetBytes(row1Payload + "\r\n" + row2Payload + "\n"),
                chunkSize: maxRowSize + 1);
            await using var chunkReader = Csv.CreatePipeSequenceReader(chunkPipe, options);
            Assert.True(await chunkReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(row1Payload, chunkReader.Current[0].ToString());
            Assert.True(await chunkReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(row2Payload, chunkReader.Current[0].ToString());
            Assert.False(await chunkReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        static async Task AssertSplitCrLfReadFromPipeReaderAsync(byte[] payload, int chunkSize, CsvReadOptions opts, CancellationToken token)
        {
            var chunkPipe = new ScriptedChunkPipeReader(payload, chunkSize);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(chunkPipe, opts, token).GetAsyncEnumerator(token);
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(new string('a', maxRowSize), enumerator.Current[0].ToString());

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(new string('b', maxRowSize), enumerator.Current[0].ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
        }
    }

    private sealed class SeqSegment : ReadOnlySequenceSegment<byte>
    {
        public SeqSegment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public SeqSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new SeqSegment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    private sealed class FixedReadSequencePipeReader(ReadOnlySequence<byte> sequence) : PipeReader
    {
        private bool delivered;

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (delivered)
            {
                return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
            }

            delivered = true;
            return ValueTask.FromResult(new ReadResult(sequence, isCanceled: false, isCompleted: true));
        }

        public override bool TryRead(out ReadResult result)
        {
            if (delivered)
            {
                result = new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true);
                return true;
            }

            delivered = true;
            result = new ReadResult(sequence, isCanceled: false, isCompleted: true);
            return true;
        }
    }

    private static Pipe CreateChunkedPipe(byte[] data, int chunkSize, CancellationToken ct)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
        _ = Task.Run(async () =>
        {
            try
            {
                for (int offset = 0; offset < data.Length; offset += chunkSize)
                {
                    int len = Math.Min(chunkSize, data.Length - offset);
                    await pipe.Writer.WriteAsync(data.AsMemory(offset, len), ct).ConfigureAwait(false);
                    await Task.Yield();
                }

                await pipe.Writer.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await pipe.Writer.CompleteAsync(ex).ConfigureAwait(false);
            }
        }, ct);

        return pipe;
    }

    private sealed class ScriptedChunkPipeReader : PipeReader
    {
        private readonly byte[] payload;
        private readonly int chunkSize;
        private int nextOffset;
        private ChunkSegment? head;
        private ChunkSegment? tail;
        private int headOffset;

        public ScriptedChunkPipeReader(byte[] payload, int chunkSize)
        {
            this.payload = payload;
            this.chunkSize = chunkSize;
        }

        public int ReadCount { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCount++;

            if (nextOffset < payload.Length)
            {
                int len = Math.Min(chunkSize, payload.Length - nextOffset);
                var mem = payload.AsMemory(nextOffset, len);
                nextOffset += len;

                var segment = new ChunkSegment(mem, tail);
                head ??= segment;
                tail = segment;
            }

            bool isCompleted = nextOffset >= payload.Length;
            ReadOnlySequence<byte> sequence = head is null || tail is null
                ? ReadOnlySequence<byte>.Empty
                : new ReadOnlySequence<byte>(head, headOffset, tail, tail.Memory.Length);
            return ValueTask.FromResult(new ReadResult(sequence, isCanceled: false, isCompleted));
        }

        public override void AdvanceTo(SequencePosition consumed)
            => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            var consumedSeg = consumed.GetObject() as ChunkSegment;
            if (consumedSeg is null)
            {
                head = null;
                tail = null;
                headOffset = 0;
                return;
            }

            int offset = consumed.GetInteger();
            while (consumedSeg is not null && offset >= consumedSeg.Memory.Length)
            {
                offset -= consumedSeg.Memory.Length;
                consumedSeg = consumedSeg.NextSegment;
            }

            head = consumedSeg;
            headOffset = offset;
            if (head is null)
            {
                tail = null;
            }
        }

        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null) { }

        private sealed class ChunkSegment : ReadOnlySequenceSegment<byte>
        {
            public ChunkSegment(ReadOnlyMemory<byte> memory, ChunkSegment? previous)
            {
                Memory = memory;
                if (previous is not null)
                {
                    RunningIndex = previous.RunningIndex + previous.Memory.Length;
                    previous.Next = this;
                }
            }

            public ChunkSegment? NextSegment => Next as ChunkSegment;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvPipeReaders_TrailingCrInsideQuotesOrEscape_EnforcesMaxRowSizeImmediately()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Single-segment open quote with trailing CR exceeding MaxRowSize must fail immediately before EOF.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("\"abc\r"u8.ToArray(), ct);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(
                pipe.Reader,
                new CsvReadOptions { MaxRowSize = 4, AllowNewlinesInsideQuotes = true },
                ct).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(CsvErrorCode.ParseError, ex.ErrorCode);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 2. Single-segment escaped trailing CR exceeding MaxRowSize must fail immediately before EOF.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("abc\\\r"u8.ToArray(), ct);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(
                pipe.Reader,
                new CsvReadOptions { MaxRowSize = 4, EscapeCharacter = '\\' },
                ct).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(CsvErrorCode.ParseError, ex.ErrorCode);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 3. Multi-segment open quote with trailing CR exceeding MaxRowSize (without and with CommentCharacter) must fail before EOF.
        foreach (char? commentChar in new char?[] { null, '#' })
        {
            var pipe = new ScriptedNonCompletedTwoSegmentPipeReader("\"ab"u8.ToArray(), "c\r"u8.ToArray());
            await using var reader = Csv.CreatePipeSequenceReader(
                pipe,
                new CsvReadOptions
                {
                    MaxRowSize = 4,
                    AllowNewlinesInsideQuotes = true,
                    CommentCharacter = commentChar
                });

            // Read 1 accumulates first segment ("ab"); read 2 adds second segment ("c\r") -> 5 bytes inside open quotes > MaxRowSize 4.
            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(CsvErrorCode.ParseError, ex.ErrorCode);
        }

        // 4. Multi-segment escaped trailing CR exceeding MaxRowSize must fail before EOF.
        {
            var pipe = new ScriptedNonCompletedTwoSegmentPipeReader("ab"u8.ToArray(), "c\\\r"u8.ToArray());
            await using var reader = Csv.CreatePipeSequenceReader(
                pipe,
                new CsvReadOptions { MaxRowSize = 4, EscapeCharacter = '\\' });

            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(CsvErrorCode.ParseError, ex.ErrorCode);
        }

        // 5. Genuine 4-byte row ending in split CRLF (5 buffered bytes total) still waits for LF and succeeds.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("abcd\r"u8.ToArray(), ct);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(
                pipe.Reader,
                new CsvReadOptions { MaxRowSize = 4, AllowNewlinesInsideQuotes = true },
                ct).GetAsyncEnumerator(ct);

            ValueTask<bool> pending = enumerator.MoveNextAsync();
            await Task.Delay(50, ct);
            Assert.False(pending.IsCompleted);

            await pipe.Writer.WriteAsync("\n"u8.ToArray(), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("abcd", enumerator.Current[0].ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    private sealed class ScriptedNonCompletedTwoSegmentPipeReader(byte[] seg1, byte[] seg2) : PipeReader
    {
        private int step;
        private SimpleSegment? head;
        private SimpleSegment? tail;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = step++;
            if (call == 0)
            {
                head = new SimpleSegment(seg1, null);
                tail = head;
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(head, 0, tail, seg1.Length), isCanceled: false, isCompleted: false));
            }

            if (call == 1)
            {
                tail = new SimpleSegment(seg2, head);
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(head!, 0, tail, seg2.Length), isCanceled: false, isCompleted: false));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        private sealed class SimpleSegment : ReadOnlySequenceSegment<byte>
        {
            public SimpleSegment(ReadOnlyMemory<byte> memory, SimpleSegment? previous)
            {
                Memory = memory;
                if (previous is not null)
                {
                    RunningIndex = previous.RunningIndex + previous.Memory.Length;
                    previous.Next = this;
                }
            }
        }
    }
}
