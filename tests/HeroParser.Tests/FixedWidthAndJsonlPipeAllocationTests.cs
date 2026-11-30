using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.Tests.Memory;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// <c>Clone()</c>, pre-cancellation cleanup, and true multi-segment tests for zero-copy Fixed-Width and JSONL <see cref="PipeReader"/> streaming.
/// </summary>
[Collection(MemoryRegressionCollection.NAME)]
public class FixedWidthAndJsonlPipeAllocationTests
{
    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidth_ReadFromPipeReader_CloneAcrossMultiSegmentChunks_PreservesAllRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        var sb = new StringBuilder();
        var expected = new List<string>();
        for (int i = 0; i < 120; i++)
        {
            string line = i == 40
                ? $"{i:D4}Long_{new string('x', 320)}_{i:D3}"
                : $"{i:D4}Record_{i:D3}_Data";
            expected.Add(line);
            sb.Append(line).Append("\r\n");
        }

        byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
        var pipeReader = new MultiSegmentPipeReader(payload, segmentSize: 7, segmentsPerRead: 2);
        var cloned = new List<FixedWidthPipeRow>();

        await foreach (var row in FixedWidth.ReadFromPipeReaderAsync(pipeReader, cancellationToken: ct))
        {
            Assert.Equal(expected[cloned.Count], row.ToDecodedString());
            cloned.Add(row.Clone());
        }

        Assert.True(pipeReader.SawMultiSegmentBuffer);
        Assert.Equal(expected.Count, cloned.Count);
        for (int i = 0; i < cloned.Count; i++)
        {
            Assert.Equal(i + 1, cloned[i].RecordNumber);
            Assert.Equal(expected[i], cloned[i].ToDecodedString());
        }

        Assert.Equal(0, default(FixedWidthPipeRow).Clone().Length);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task Jsonl_ReadLinesAsync_CloneAcrossMultiSegmentChunksAndBom_PreservesAllLines()
    {
        var ct = TestContext.Current.CancellationToken;
        var sb = new StringBuilder();
        var expected = new List<string>();
        for (int i = 0; i < 120; i++)
        {
            string line = i == 40
                ? $"{{\"id\":{i},\"name\":\"User_{new string('y', 320)}_{i:D3}\"}}"
                : $"{{\"id\":{i},\"name\":\"User_{i:D3}\"}}";
            expected.Add(line);
            if (i < 119)
            {
                sb.Append(line).Append('\n');
            }
            else
            {
                sb.Append(line); // exercise non-newline-terminated EOF line
            }
        }

        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] payload = [.. bom, .. Encoding.UTF8.GetBytes(sb.ToString())];
        var pipeReader = new MultiSegmentPipeReader(payload, segmentSize: 9, segmentsPerRead: 2);
        var cloned = new List<JsonlLine>();

        try
        {
            await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipeReader, cancellationToken: ct))
            {
                Assert.Equal(expected[cloned.Count], line.ToString());
                cloned.Add(line.Clone());
            }
        }
        finally
        {
            await pipeReader.CompleteAsync();
        }

        Assert.True(pipeReader.SawMultiSegmentBuffer);
        Assert.Equal(expected.Count, cloned.Count);
        for (int i = 0; i < cloned.Count; i++)
        {
            Assert.Equal(i + 1, cloned[i].LineNumber);
            Assert.Equal(expected[i], cloned[i].ToString());
        }

        var emptyClone = default(JsonlLine).Clone();
        Assert.True(emptyClone.Utf8.IsEmpty);
        Assert.Equal(0, emptyClone.LineNumber);
    }


    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task JsonlPipeReader_IncompleteBuffer_ScansOnlyOncePerRefill()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] filler = new byte[128];
        Array.Fill(filler, (byte)'x');

        using var m1 = new CountingMemoryManager(filler);
        using var m2 = new CountingMemoryManager(filler);
        using var m3 = new CountingMemoryManager("}\n"u8.ToArray());

        ReadOnlyMemory<byte>[] segments = [m1.Memory, m2.Memory, m3.Memory];
        int initialSpans = m2.GetSpanCount;
        var pipeReader = new FragmentedSingleLinePipeReader(segments, m2);
        await using var enumerator = Jsonl.ReadLinesAsync(pipeReader, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(257, enumerator.Current.Utf8.Length);
        Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        // 1 incomplete refill happens over [m1, m2]; m2's GetSpan should be invoked only once during that refill.
        Assert.Equal(initialSpans + 1, pipeReader.ObservedSecondSegmentSpansBeforeThirdRead);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task JsonlPipeReader_ValidThenOversizedLineInSameSegment_ThrowsLineTooLong()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = Encoding.UTF8.GetBytes("{\"a\":1}\n" + new string('x', 200) + "\n{\"b\":2}\n");
        var options = new JsonlReadOptions { MaxLineSizeBytes = 64 };
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        await using var enumerator = Jsonl.ReadLinesAsync(pipe.Reader, options, ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("{\"a\":1}", enumerator.Current.ToString());

        var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
            await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(JsonlErrorCode.LineTooLong, ex.ErrorCode);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_FailedMultiSegmentCopy_PreservesPooledBufferOwnership()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertFailedCopyUpdatesBufferAsync(
            "AL"u8.ToArray(),
            "IC\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row =>
            {
                Assert.Equal(2, row.RecordNumber);
                Assert.Equal("head" + new string('x', 400), row.ToDecodedString());
            },
            ct);

        await AssertFailedCopyUpdatesBufferAsync(
            "a,"u8.ToArray(),
            "b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row =>
            {
                Assert.Equal(2, row.RowNumber);
                Assert.Equal("head" + new string('x', 400), row[0].ToString());
            },
            ct);

        static async Task AssertFailedCopyUpdatesBufferAsync<T>(
            byte[] row1Seg1,
            byte[] row1Seg2,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            Action<T> assertRetryRow,
            CancellationToken token)
        {
            using var throwingManager = new ThrowOnNthSpanMemoryManager(400);
            ReadOnlyMemory<byte> seg3Mem = throwingManager.Memory;
            var s1 = new SeqSegment(row1Seg1, 0);
            var s2 = s1.Append(row1Seg2);
            var s3 = s2.Append("head"u8.ToArray());
            var s4 = s3.Append(seg3Mem);
            var s5 = s4.Append("\n"u8.ToArray());

            var sequence = new ReadOnlySequence<byte>(s1, 0, s5, 1);
            var pipeReader = new SingleSequencePipeReader(sequence);
            await using var enumerator = createEnumerator(pipeReader, token);

            var field = enumerator.GetType().GetField("rentedRowBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            var firstBuffer = field.GetValue(enumerator) as byte[];
            Assert.NotNull(firstBuffer);

            throwingManager.ResetForThrowAt(2);
            ValueTask<bool> failedMove = enumerator.MoveNextAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await failedMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            var updatedBuffer = field.GetValue(enumerator) as byte[];
            Assert.NotNull(updatedBuffer);
            Assert.NotSame(firstBuffer, updatedBuffer);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            assertRetryRow(enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
        }
    }


    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_PartialFixedWidthRefill_ReadsRowWithoutRescanningPartialChunk()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("ROW1\nABCD"u8.ToArray(), ct);
        await pipe.Writer.FlushAsync(ct);

        await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

        // Second MoveNextAsync hits TryAdvanceBuffered fast path on partial "ABCD" before releasing and awaiting chunk 2.
        ValueTask<bool> pendingSecondRow = enumerator.MoveNextAsync();
        Assert.False(pendingSecondRow.IsCompleted);

        await pipe.Writer.WriteAsync("EF\nGH\n"u8.ToArray(), ct);
        await pipe.Writer.CompleteAsync();

        Assert.True(await pendingSecondRow.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("ABCDEF", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("GH", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
        Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SecondGetAsyncEnumerator_ReturnsDistinctEnumerator()
    {
        var ct = TestContext.Current.CancellationToken;

        var csvPipe = new Pipe();
        await csvPipe.Writer.CompleteAsync();
        var csvEnumerable = Csv.ReadFromPipeReaderAsync(csvPipe.Reader, cancellationToken: ct);
        await using var csvFirst = await Task.Run(() => csvEnumerable.GetAsyncEnumerator(ct), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        await using var csvSecond = csvEnumerable.GetAsyncEnumerator(ct);
        Assert.NotSame(csvEnumerable, csvFirst);
        Assert.NotSame(csvFirst, csvSecond);

        var fwPipe = new Pipe();
        await fwPipe.Writer.CompleteAsync();
        var fwEnumerable = FixedWidth.ReadFromPipeReaderAsync(fwPipe.Reader, cancellationToken: ct);
        await using var fwFirst = await Task.Run(() => fwEnumerable.GetAsyncEnumerator(ct), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        await using var fwSecond = fwEnumerable.GetAsyncEnumerator(ct);
        Assert.NotSame(fwEnumerable, fwFirst);
        Assert.NotSame(fwFirst, fwSecond);

        var jsonlPipe = new Pipe();
        await jsonlPipe.Writer.CompleteAsync();
        var jsonlEnumerable = Jsonl.ReadLinesAsync(jsonlPipe.Reader, cancellationToken: ct);
        await using var jsonlFirst = await Task.Run(() => jsonlEnumerable.GetAsyncEnumerator(ct), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        await using var jsonlSecond = jsonlEnumerable.GetAsyncEnumerator(ct);
        Assert.NotSame(jsonlEnumerable, jsonlFirst);
        Assert.NotSame(jsonlFirst, jsonlSecond);
    }


    private sealed class CountingMemoryManager(byte[] data) : MemoryManager<byte>
    {
        public int GetSpanCount { get; private set; }

        public override Span<byte> GetSpan()
        {
            GetSpanCount++;
            return data;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class FragmentedSingleLinePipeReader(ReadOnlyMemory<byte>[] segments, CountingMemoryManager secondSegment) : PipeReader
    {
        private int count;

        public int ObservedSecondSegmentSpansBeforeThirdRead { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0)
            {
                count = 2;
                return ValueTask.FromResult(new ReadResult(BuildSequence(segments[..2]), isCanceled: false, isCompleted: false));
            }

            if (count == 2)
            {
                ObservedSecondSegmentSpansBeforeThirdRead = secondSegment.GetSpanCount;
                count = 3;
                return ValueTask.FromResult(new ReadResult(BuildSequence(segments), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        private static ReadOnlySequence<byte> BuildSequence(ReadOnlySpan<ReadOnlyMemory<byte>> parts)
        {
            MemSegment? head = null;
            MemSegment? tail = null;
            foreach (var part in parts)
            {
                var seg = new MemSegment(part, tail);
                head ??= seg;
                tail = seg;
            }

            return new ReadOnlySequence<byte>(head!, 0, tail!, tail!.Memory.Length);
        }

        private sealed class MemSegment : ReadOnlySequenceSegment<byte>
        {
            public MemSegment(ReadOnlyMemory<byte> memory, MemSegment? previous)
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

    internal sealed class MultiSegmentPipeReader : PipeReader
    {
        private readonly List<byte[]> chunks = [];
        private readonly int segmentsPerRead;
        private int nextChunkIndex;
        private ByteSegment? head;
        private ByteSegment? tail;
        private int headOffset;

        public MultiSegmentPipeReader(byte[] payload, int segmentSize, int segmentsPerRead)
        {
            this.segmentsPerRead = segmentsPerRead;
            for (int offset = 0; offset < payload.Length; offset += segmentSize)
            {
                int len = Math.Min(segmentSize, payload.Length - offset);
                byte[] copy = new byte[len];
                Buffer.BlockCopy(payload, offset, copy, 0, len);
                chunks.Add(copy);
            }
        }

        public bool SawMultiSegmentBuffer { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            if (head is null && nextChunkIndex >= chunks.Count)
            {
                result = new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true);
                return true;
            }

            AppendNextChunks();
            result = BuildResult();
            return true;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendNextChunks();
            return ValueTask.FromResult(BuildResult());
        }

        public override void AdvanceTo(SequencePosition consumed)
            => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            var consumedSeg = consumed.GetObject() as ByteSegment;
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

        private void AppendNextChunks()
        {
            int target = Math.Min(chunks.Count, nextChunkIndex + segmentsPerRead);
            while (nextChunkIndex < target)
            {
                var segment = new ByteSegment(chunks[nextChunkIndex++], tail);
                head ??= segment;
                tail = segment;
            }
        }

        private ReadResult BuildResult()
        {
            if (head is null || tail is null)
            {
                return new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: nextChunkIndex >= chunks.Count);
            }

            var sequence = new ReadOnlySequence<byte>(head, headOffset, tail, tail.Memory.Length);
            if (!sequence.IsSingleSegment)
            {
                SawMultiSegmentBuffer = true;
            }

            return new ReadResult(sequence, isCanceled: false, isCompleted: nextChunkIndex >= chunks.Count);
        }

        private sealed class ByteSegment : ReadOnlySequenceSegment<byte>
        {
            public ByteSegment(ReadOnlyMemory<byte> memory, ByteSegment? previous)
            {
                Memory = memory;
                if (previous is not null)
                {
                    RunningIndex = previous.RunningIndex + previous.Memory.Length;
                    previous.Next = this;
                }
            }

            public ByteSegment? NextSegment => Next as ByteSegment;
        }
    }


    private sealed class ThrowOnNthSpanMemoryManager(int size) : MemoryManager<byte>
    {
        private readonly byte[] bytes = [.. Enumerable.Repeat((byte)'x', size)];
        private int spanCalls;
        private int throwAtCall = -1;

        public void ResetForThrowAt(int callNumber)
        {
            spanCalls = 0;
            throwAtCall = callNumber;
        }

        public override Span<byte> GetSpan()
        {
            if (++spanCalls == throwAtCall)
            {
                throw new InvalidOperationException("MemoryManager.GetSpan failed");
            }

            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class SeqSegment : ReadOnlySequenceSegment<byte>
    {
        public SeqSegment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public SeqSegment Append(ReadOnlyMemory<byte> nextMemory)
        {
            var next = new SeqSegment(nextMemory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    private sealed class SingleSequencePipeReader(ReadOnlySequence<byte> sequence) : PipeReader
    {
        private bool served;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!served)
            {
                served = true;
                return ValueTask.FromResult(new ReadResult(sequence, isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SuspendedRealPipeReads_AvoidsOnCompletedClosureAllocations()
    {
        var ct = TestContext.Current.CancellationToken;
        const int warmupLines = 50;
        const int measuredLines = 1_000;

        byte[] jsonlLine = "{\"k\":1}\n"u8.ToArray();
        byte[] fwLine = "ABCD1234\n"u8.ToArray();
        byte[] csvLine = "a,b,c\n"u8.ToArray();

        long jsonlBytes = await Task.Run(() => MeasureRealPipePerRowAllocationAsync(
            jsonlLine,
            warmupLines,
            measuredLines,
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct), ct);
        long fwBytes = await Task.Run(() => MeasureRealPipePerRowAllocationAsync(
            fwLine,
            warmupLines,
            measuredLines,
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct), ct);
        long csvBytes = await Task.Run(() => MeasureRealPipePerRowAllocationAsync(
            csvLine,
            warmupLines,
            measuredLines,
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct), ct);

        Assert.InRange(jsonlBytes, 0, measuredLines * 16);
        Assert.InRange(fwBytes, 0, measuredLines * 16);
        Assert.InRange(csvBytes, 0, measuredLines * 16);

        static async Task<long> MeasureRealPipePerRowAllocationAsync<T>(
            byte[] lineBytes,
            int warmupCount,
            int measuredCount,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            CancellationToken token)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            CancellationToken boundedToken = timeoutCts.Token;

            var pipe = new Pipe(new PipeOptions(
                readerScheduler: PipeScheduler.Inline,
                writerScheduler: PipeScheduler.Inline,
                useSynchronizationContext: false));

            await using var enumerator = createEnumerator(pipe.Reader, boundedToken);
            try
            {
                for (int i = 0; i < warmupCount; i++)
                {
                    ValueTask<bool> pending = enumerator.MoveNextAsync();
                    Assert.False(pending.IsCompleted);
                    pipe.Writer.Write(lineBytes);
                    await pipe.Writer.FlushAsync(boundedToken);
                    Assert.True(await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), boundedToken));
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < measuredCount; i++)
                {
                    ValueTask<bool> pending = enumerator.MoveNextAsync();
                    if (!pending.IsCompleted)
                    {
                        pipe.Writer.Write(lineBytes);
                        ValueTask<FlushResult> flushTask = pipe.Writer.FlushAsync(boundedToken);
                        FlushResult flushResult = flushTask.IsCompletedSuccessfully
                            ? flushTask.Result
                            : await flushTask;
                        if (flushResult.IsCanceled)
                        {
                            throw new OperationCanceledException(boundedToken);
                        }
                    }

                    bool hasRow = pending.IsCompletedSuccessfully
                        ? pending.Result
                        : await pending;
                    if (!hasRow)
                    {
                        throw new InvalidOperationException("Unexpected EOF during suspended read test.");
                    }
                }

                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvPipeRow_Clone_UsesSinglePackedAllocationAndDecodesAllRowSizes()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Short (<=254B, 1-byte header), medium (>254B, 2-byte header), large (>65534B, 4-byte header), plus TrimFields.
        string shortRow = " a , \"b\" ,c\n";
        string mediumCol0 = new('m', 260);
        string largeCol0 = new('L', 70_000);
        string mediumRow = $" {mediumCol0} ,end\n";
        string largeRow = $"{largeCol0},tail\n";

        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(shortRow + mediumRow + largeRow), ct);
        await pipe.Writer.CompleteAsync();

        var clonedRows = new List<CsvPipeRow>();
        await foreach (var row in Csv.ReadFromPipeReaderAsync(
            pipe.Reader,
            new CsvReadOptions { TrimFields = true, MaxRowSize = 128 * 1024 },
            ct))
        {
            CsvPipeRow cloned = row.Clone();
            clonedRows.Add(cloned);
            Assert.Equal(cloned[0].ToString(), cloned.Clone()[0].ToString());
        }

        Assert.Equal(3, clonedRows.Count);
        Assert.Equal("a", clonedRows[0][0].Span.SequenceEqual("a"u8) ? "a" : string.Empty);
        Assert.Equal("b", clonedRows[0][1].ToUnquotedString());
        Assert.Equal("c", clonedRows[0][2].ToString());
        Assert.Equal(mediumCol0, clonedRows[1][0].ToString());
        Assert.Equal("end", clonedRows[1][1].ToString());
        Assert.Equal(largeCol0, clonedRows[2][0].ToString());
        Assert.Equal("tail", clonedRows[2][1].ToString());
        Assert.Equal(0, default(CsvPipeRow).Clone().ColumnCount);

        // 2. Retaining 1,000 short wide rows (100 1-byte columns = 199 bytes) must pack header + data into a single byte[].
        const int rowCount = 1_000;
        const int colCount = 100;
        string singleRow = string.Join(',', Enumerable.Repeat("x", colCount)) + "\n";
        byte[] singleRowPayload = Encoding.UTF8.GetBytes(singleRow);
        byte[] widePayload = new byte[singleRowPayload.Length * rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            singleRowPayload.CopyTo(widePayload, i * singleRowPayload.Length);
        }

        // Warmup once first.
        _ = await CloneWideRowsAndMeasureBytesAsync(singleRowPayload, 1, ct);

        long allocatedBytes = await CloneWideRowsAndMeasureBytesAsync(widePayload, rowCount, ct);
        // Single packed byte[101 + 199] is ~328 bytes/row (~328 KB total); two-array split would be ~656 KB+.
        Assert.InRange(allocatedBytes, 200_000, 450_000);

        static async Task<long> CloneWideRowsAndMeasureBytesAsync(byte[] data, int expectedRows, CancellationToken token)
        {
            var p = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
            await p.Writer.WriteAsync(data, token);
            await p.Writer.CompleteAsync();

            var kept = new CsvPipeRow[expectedRows];
            int idx = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            await foreach (var r in Csv.ReadFromPipeReaderAsync(p.Reader, new CsvReadOptions { MaxRowCount = expectedRows + 10 }, token))
            {
                kept[idx++] = r.Clone();
            }

            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(expectedRows, idx);
            Assert.Equal("x", kept[expectedRows - 1][colCount - 1].ToString());
            return after - before;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeMemoryTrust_IncrementalMultiSegmentRefills_WalkLinearlyAndIsolateUntrustedTail()
    {
        var ct = TestContext.Current.CancellationToken;
        const int segmentCount = 200;

        using var smallBlockPool = new OneByteMemoryPool();
        var trustPipe = new Pipe(new PipeOptions(pool: smallBlockPool, minimumSegmentSize: 1, pauseWriterThreshold: 0));
        long totalVisited = 0;
        ReadOnlySequence<byte> previousWindow = default;

        for (int i = 0; i < segmentCount; i++)
        {
            await trustPipe.Writer.WriteAsync("B"u8.ToArray(), ct);
            await trustPipe.Writer.FlushAsync(ct);

            Assert.True(trustPipe.Reader.TryRead(out ReadResult readResult));
            bool trusted = new PipeBufferWindow(readResult.Buffer).IsTrustedMemory(previousWindow, out long visited);
            Assert.True(trusted);
            totalVisited += visited;
            previousWindow = readResult.Buffer;
            trustPipe.Reader.AdvanceTo(readResult.Buffer.Start, readResult.Buffer.End);
        }

        // 200 incremental appends over System.IO.Pipelines.Pipe segments visit ~2 segments per step (~399), whereas quadratic walks visit ~20,100.
        Assert.InRange(totalVisited, segmentCount - 1, 500);
        await trustPipe.Writer.CompleteAsync();
        await trustPipe.Reader.CompleteAsync();

        var head = new ChainSegment("A"u8.ToArray(), 0);
        ChainSegment tail = head;
        for (int i = 1; i < 4; i++)
        {
            var next = new ChainSegment("B"u8.ToArray(), tail.RunningIndex + tail.Memory.Length);
            tail.SetNext(next);
            tail = next;
        }

        var customTrustedSeq = new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length);
        using var untrustedManager = new CustomAsyncMutatingMemoryManager("C\n"u8.ToArray());
        var untrustedTail = new ChainSegment(untrustedManager.Memory, tail.RunningIndex + tail.Memory.Length);
        tail.SetNext(untrustedTail);

        var untrustedSequence = new ReadOnlySequence<byte>(head, 0, untrustedTail, untrustedTail.Memory.Length);
        Assert.False(new PipeBufferWindow(untrustedSequence).IsTrustedMemory(customTrustedSeq, out _));

        // Verify full end-to-end AsyncLocal isolation across FixedWidth, CSV, and JSONL when an untrusted tail segment is appended.
        var asyncLocal = new AsyncLocal<string?> { Value = "caller" };
        untrustedManager.OnAccess = () => asyncLocal.Value = "mutated";

        using var untrustedCsvManager = new CustomAsyncMutatingMemoryManager("b\n"u8.ToArray());
        var csvHead = new ChainSegment("a,"u8.ToArray(), 0);
        var csvTail = new ChainSegment(untrustedCsvManager.Memory, csvHead.Memory.Length);
        csvHead.SetNext(csvTail);
        var csvSeq = new ReadOnlySequence<byte>(csvHead, 0, csvTail, csvTail.Memory.Length);
        untrustedCsvManager.OnAccess = () => asyncLocal.Value = "mutated";
        await using (var pipeEnum = Csv.ReadFromPipeReaderAsync(new TwoSegmentRefillPipeReader(csvHead, csvSeq), cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            Assert.True(await pipeEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", pipeEnum.Current[0].ToString());
            Assert.Equal("b", pipeEnum.Current[1].ToString());
            Assert.False(await pipeEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("caller", asyncLocal.Value);
        }

        await using (var fwEnum = FixedWidth.ReadFromPipeReaderAsync(new TwoSegmentRefillPipeReader(head, untrustedSequence), cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            Assert.True(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(5, fwEnum.Current.Length);
            Assert.False(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("caller", asyncLocal.Value);
        }

        await using (var jsonlEnum = Jsonl.ReadLinesAsync(new TwoSegmentRefillPipeReader(head, untrustedSequence), cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            Assert.True(await jsonlEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(5, jsonlEnum.Current.Utf8.Length);
            Assert.False(await jsonlEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("caller", asyncLocal.Value);
        }

        // Verify interior custom segment mutation preserving Start/End segment references never bypasses AsyncLocal isolation.
        foreach (string mode in new[] { "csv", "fw", "jsonl" })
        {
            using var swappedManager = new CustomAsyncMutatingMemoryManager(mode == "csv" ? ","u8.ToArray() : "x"u8.ToArray());
            ReadOnlyMemory<byte> swappedMemory = swappedManager.Memory;
            swappedManager.OnAccess = () => asyncLocal.Value = "mutated";

            var swapHead = new ChainSegment("a"u8.ToArray(), 0);
            var swapMiddle = new ChainSegment(mode == "csv" ? ","u8.ToArray() : "x"u8.ToArray(), 1);
            var swapTail = new ChainSegment("b\n"u8.ToArray(), 2);
            swapHead.SetNext(swapMiddle);
            swapMiddle.SetNext(swapTail);

            var swapPipe = new InteriorSwapPipeReader(swapHead, swapMiddle, swapTail, swappedMemory);
            if (mode == "csv")
            {
                await using var e = Csv.ReadFromPipeReaderAsync(swapPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
                Assert.True(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", e.Current[0].ToString());
                Assert.Equal("b", e.Current[1].ToString());
                Assert.False(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            else if (mode == "fw")
            {
                await using var e = FixedWidth.ReadFromPipeReaderAsync(swapPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
                Assert.True(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("axb", Encoding.UTF8.GetString(e.Current.RawRecord));
                Assert.False(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            else
            {
                await using var e = Jsonl.ReadLinesAsync(swapPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
                Assert.True(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("axb", e.Current.ToString());
                Assert.False(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            Assert.Equal("caller", asyncLocal.Value);
        }
    }

    private sealed class OneByteMemoryPool : MemoryPool<byte>
    {
        public override int MaxBufferSize => 1;

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
            => new SingleByteOwner();

        protected override void Dispose(bool disposing) { }

        private sealed class SingleByteOwner : IMemoryOwner<byte>
        {
            private byte[]? buffer = new byte[1];
            public Memory<byte> Memory => buffer ?? throw new ObjectDisposedException(nameof(SingleByteOwner));
            public void Dispose() => buffer = null;
        }
    }

    private sealed class ChainSegment : ReadOnlySequenceSegment<byte>
    {
        public ChainSegment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public void SetNext(ChainSegment next) => Next = next;
        public void SetMemory(ReadOnlyMemory<byte> memory) => Memory = memory;
    }

    private sealed class InteriorSwapPipeReader(
        ChainSegment head,
        ChainSegment middle,
        ChainSegment tail,
        ReadOnlyMemory<byte> swappedMiddleMemory) : PipeReader
    {
        private int step;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int current = step++;
            if (current == 0)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(head, 0, tail, 1), isCanceled: false, isCompleted: false));
            }

            if (current == 1)
            {
                middle.SetMemory(swappedMiddleMemory);
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class CustomAsyncMutatingMemoryManager(byte[] data) : MemoryManager<byte>
    {
        public Action? OnAccess { get; set; }
        public override Memory<byte> Memory
        {
            get
            {
                OnAccess?.Invoke();
                return base.Memory;
            }
        }

        public override Span<byte> GetSpan()
        {
            OnAccess?.Invoke();
            return data;
        }
        public override MemoryHandle Pin(int elementIndex = 0) => default;
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class TwoSegmentRefillPipeReader(ChainSegment head, ReadOnlySequence<byte> completedSequence) : PipeReader
    {
        private int step;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int current = step++;
            if (current == 0)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(head, 0, head, head.Memory.Length), isCanceled: false, isCompleted: false));
            }

            if (current == 1)
            {
                return ValueTask.FromResult(new ReadResult(completedSequence, isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvPipeSequenceReader_WithMaxInputSize_AllocatesZeroExtraBytesOverUnbounded()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("123,Alice,true\n", 64)));

        // Warmup both modes so lazy JIT/statics do not skew thread allocation counts.
        _ = await DrainAndMeasureBytesAsync(payload, maxInputSize: null, ct);
        _ = await DrainAndMeasureBytesAsync(payload, maxInputSize: 64 * 1024, ct);

        long unboundedBytes = await DrainAndMeasureBytesAsync(payload, maxInputSize: null, ct);
        long boundedBytes = await DrainAndMeasureBytesAsync(payload, maxInputSize: 64 * 1024, ct);
        Assert.Equal(unboundedBytes, boundedBytes);

        static async Task<long> DrainAndMeasureBytesAsync(byte[] data, long? maxInputSize, CancellationToken token)
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(data, token);
            await pipe.Writer.CompleteAsync();

            var options = new CsvReadOptions { MaxInputSize = maxInputSize };
            long before = GC.GetAllocatedBytesForCurrentThread();
            await using var reader = Csv.CreatePipeSequenceReader(pipe.Reader, options);
            while (await reader.MoveNextAsync(token))
            {
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeSequenceReader_DefaultUtf8WithHeaderOrSkipRows_SkipsAuxStateWhileStrictUtf8Validates()
    {
        var ct = TestContext.Current.CancellationToken;
        FieldInfo? auxField = typeof(FixedWidthPipeSequenceReader)
            .GetField("auxState", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(auxField);

        var defaultUtf8Options = new FixedWidthReadOptions { HasHeaderRow = true, SkipRows = 1 };
        var pipe1 = new Pipe();
        byte[] payload1 = [0xFF, (byte)'\n', .. "HDR\nROW1\n"u8];
        await pipe1.Writer.WriteAsync(payload1, ct);
        await pipe1.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

        await using (var reader = new FixedWidthPipeSequenceReader(pipe1.Reader, defaultUtf8Options, Encoding.UTF8))
        {
            Assert.Null(auxField.GetValue(reader));
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(reader.Current.ToOwnedRow().RawRecord));
            Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // Strict UTF-8 must still allocate AuxState and reject malformed bytes in discarded skipped/header rows.
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var pipe2 = new Pipe();
        byte[] payload2 = [0xFF, (byte)'\n', .. "ROW1\n"u8];
        await pipe2.Writer.WriteAsync(payload2, ct);
        await pipe2.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

        await using var strictReader = new FixedWidthPipeSequenceReader(
            pipe2.Reader,
            new FixedWidthReadOptions { HasHeaderRow = true },
            strictUtf8);
        Assert.NotNull(auxField.GetValue(strictReader));
        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
            await strictReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }
}
