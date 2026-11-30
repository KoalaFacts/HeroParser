using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed partial class PipeReaderAdvanceRecoveryAndEncodingTests
{
    [GenerateBinder]
    public sealed class Utf16LineRecord
    {
        [PositionalMap(Start = 0, Length = 2)]
        public string? Code { get; set; }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_CanceledReadWhenAdvanceToForwardsThenThrows_RetrySucceedsAcrossAllReaders()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("a,b\n1,2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Reader.CancelPendingRead();

            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var seqReader = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions());

            var advanceEx = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.NotEmpty(advanceEx.Message);

            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", seqReader.Current[0].ToString());
            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("1", seqReader.Current[0].ToString());
            Assert.False(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. Csv.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("a,b\n1,2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Reader.CancelPendingRead();

            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions(), ct).GetAsyncEnumerator(ct);

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", enumerator.Current[0].ToString());
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("1", enumerator.Current[0].ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Reader.CancelPendingRead();

            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(
                proxy,
                new FixedWidthReadOptions { HasHeaderRow = false },
                ct).GetAsyncEnumerator(ct);

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", enumerator.Current.ToDecodedString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 4. Jsonl.ReadLinesAsync
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("{\"id\":1}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Reader.CancelPendingRead();

            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"id\":1}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_NormalRefillWhenAdvanceToThrowsBeforeForwarding_RetryAndDisposeReleaseActiveRead()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool useOce in new[] { false, true })
        {
            // 1. Csv.CreatePipeSequenceReader: throw twice before forwarding on partial-line AdvanceTo, then recover on 3rd attempt.
            {
                var pipe = new Pipe();
                await pipe.Writer.WriteAsync("a,"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 2, forwardBeforeThrow: false, useOce: useOce);
                await using var csvSeq = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions());

                await AssertThrowsExpectedAdvanceFaultAsync(() => csvSeq.MoveNextAsync(ct), useOce, ct);
                await AssertThrowsExpectedAdvanceFaultAsync(() => csvSeq.MoveNextAsync(ct), useOce, ct);

                await pipe.Writer.WriteAsync("b\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(await csvSeq.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", csvSeq.Current[0].ToString());
                Assert.Equal("b", csvSeq.Current[1].ToString());
                Assert.False(await csvSeq.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            // 2. Csv.ReadFromPipeReaderAsync retry after pre-forward AdvanceTo fault on partial line.
            {
                var pipe = new Pipe();
                await pipe.Writer.WriteAsync("a,"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: false, useOce: useOce);
                await using var csvEnum = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions(), ct).GetAsyncEnumerator(ct);

                await AssertThrowsExpectedAdvanceFaultAsync(csvEnum.MoveNextAsync, useOce, ct);

                await pipe.Writer.WriteAsync("b\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("b", csvEnum.Current[1].ToString());
                Assert.False(await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            // 3. FixedWidth.ReadFromPipeReaderAsync retry after 2 pre-forward AdvanceTo faults on partial line.
            {
                var pipe = new Pipe();
                await pipe.Writer.WriteAsync("RO"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 2, forwardBeforeThrow: false, useOce: useOce);
                await using var fwEnum = FixedWidth.ReadFromPipeReaderAsync(
                    proxy,
                    new FixedWidthReadOptions { HasHeaderRow = false },
                    ct).GetAsyncEnumerator(ct);

                await AssertThrowsExpectedAdvanceFaultAsync(fwEnum.MoveNextAsync, useOce, ct);
                await AssertThrowsExpectedAdvanceFaultAsync(fwEnum.MoveNextAsync, useOce, ct);

                await pipe.Writer.WriteAsync("W1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", fwEnum.Current.ToDecodedString());
                Assert.False(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            // 4. Jsonl.ReadLinesAsync: Subcase A retry on same enumerator; Subcase B DisposeAsync then reopen inner PipeReader.
            {
                var pipeA = new Pipe();
                await pipeA.Writer.WriteAsync("{\"id\":"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                var proxyA = new FaultingAdvancePipeReader(pipeA.Reader, throwsRemaining: 2, forwardBeforeThrow: false, useOce: useOce);
                await using var enumA = Jsonl.ReadLinesAsync(proxyA, cancellationToken: ct).GetAsyncEnumerator(ct);

                await AssertThrowsExpectedAdvanceFaultAsync(enumA.MoveNextAsync, useOce, ct);
                await AssertThrowsExpectedAdvanceFaultAsync(enumA.MoveNextAsync, useOce, ct);

                await pipeA.Writer.WriteAsync("10}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipeA.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("{\"id\":10}", enumA.Current.ToString());
                Assert.False(await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await pipeA.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                var pipeB = new Pipe();
                await pipeB.Writer.WriteAsync("{\"id\":"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                var proxyB = new FaultingAdvancePipeReader(pipeB.Reader, throwsRemaining: 1, forwardBeforeThrow: false, useOce: useOce);
                await using (var enumB = Jsonl.ReadLinesAsync(proxyB, cancellationToken: ct).GetAsyncEnumerator(ct))
                {
                    await AssertThrowsExpectedAdvanceFaultAsync(enumB.MoveNextAsync, useOce, ct);
                }

                await pipeB.Writer.WriteAsync("20}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipeB.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                List<string> reopened = [];
                await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipeB.Reader, cancellationToken: ct))
                {
                    reopened.Add(line.ToString());
                }

                Assert.Equal(["{\"id\":20}"], reopened);
                await pipeB.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidth_StaticDeserializeRecordsAsync_PipeReaderUtf16LineMode_DecodesRecordsCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new FixedWidthReadOptions { HasHeaderRow = false };

        foreach (bool useBigEndian in new[] { false, true })
        {
            foreach (bool includeBom in new[] { false, true })
            {
                Encoding encoding = useBigEndian
                    ? new UnicodeEncoding(bigEndian: true, byteOrderMark: includeBom)
                    : new UnicodeEncoding(bigEndian: false, byteOrderMark: includeBom);
                byte[] preamble = includeBom ? encoding.GetPreamble() : [];
                byte[] body = encoding.GetBytes("AA\r\nBB\r\n");
                byte[] payload = [.. preamble, .. body];

                foreach (int chunkSize in new[] { payload.Length, 3 })
                {
                    var staticPipe = new Pipe();
                    _ = WriteInChunksAsync(staticPipe.Writer, payload, chunkSize, ct);
                    List<string?> staticCodes = [];
                    await foreach (var record in FixedWidth.DeserializeRecordsAsync<Utf16LineRecord>(
                        staticPipe.Reader,
                        options,
                        encoding,
                        cancellationToken: ct))
                    {
                        staticCodes.Add(record.Code);
                    }

                    var builderPipe = new Pipe();
                    _ = WriteInChunksAsync(builderPipe.Writer, payload, chunkSize, ct);
                    List<string?> builderCodes = [];
                    await foreach (var record in FixedWidth.Read<Utf16LineRecord>()
                        .WithoutHeader()
                        .WithEncoding(encoding)
                        .FromPipeReaderAsync(builderPipe.Reader, ct))
                    {
                        builderCodes.Add(record.Code);
                    }

                    Assert.Equal(["AA", "BB"], staticCodes);
                    Assert.Equal(builderCodes, staticCodes);
                }
            }
        }
    }

    private static async Task WriteInChunksAsync(PipeWriter writer, byte[] payload, int chunkSize, CancellationToken ct)
    {
        try
        {
            for (int offset = 0; offset < payload.Length; offset += chunkSize)
            {
                int count = Math.Min(chunkSize, payload.Length - offset);
                await writer.WriteAsync(payload.AsMemory(offset, count), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    private static async Task AssertThrowsExpectedAdvanceFaultAsync(Func<ValueTask<bool>> invokeMoveNext, bool useOce, CancellationToken ct)
    {
        if (useOce)
        {
            var ex = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await invokeMoveNext().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);
        }
        else
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await invokeMoveNext().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);
        }
    }

    private sealed class FaultingAdvancePipeReader(
        PipeReader inner,
        int throwsRemaining,
        bool forwardBeforeThrow,
        bool useOce) : PipeReader
    {
        private int remainingThrows = throwsRemaining;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (remainingThrows > 0)
            {
                remainingThrows--;
                if (forwardBeforeThrow)
                {
                    inner.AdvanceTo(consumed, examined);
                }

                throw useOce
                    ? new OperationCanceledException("transient-advance")
                    : new InvalidOperationException("transient-advance");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);
        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
    }
}
