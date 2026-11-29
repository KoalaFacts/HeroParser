using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// <c>Clone()</c>, pre-cancellation cleanup, and true multi-segment tests for zero-copy Fixed-Width and JSONL <see cref="PipeReader"/> streaming.
/// </summary>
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
    public async Task FixedWidth_ReadFromPipeReader_PreCanceled_CompletesPipeReaderAndUnblocksBackpressuredWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
        ValueTask<FlushResult> pausedFlush = pipe.Writer.WriteAsync(new byte[32], ct);
        Assert.False(pausedFlush.IsCompleted);

        using var preCanceledCts = new CancellationTokenSource();
        await preCanceledCts.CancelAsync();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in FixedWidth.ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: preCanceledCts.Token))
                {
                }
            });

            FlushResult flushResult = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(flushResult.IsCanceled);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    private sealed class MultiSegmentPipeReader : PipeReader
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
}
