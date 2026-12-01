using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks.Sources;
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

        // 5. Jsonl.ReadLinesAsync early DisposeAsync transient AdvanceTo fault -> repeat DisposeAsync releases active read.
        foreach (bool forwardBeforeThrow in new[] { false, true })
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("{}\n[]\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow, useOce: false);
            var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{}", enumerator.Current.ToString());

            var firstDisposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", firstDisposeEx.Message);

            // Second DisposeAsync retries releasing the unadvanced read cleanly.
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            List<string> reopened = [];
            await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
            {
                reopened.Add(line.ToString());
            }

            Assert.Equal(["[]"], reopened);
            await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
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

        // Verify PipeStreamCleanupScope disposes the PipeReader's AsStream adapter exactly once on both normal completion and fault.
        {
            var normalProxy = new SingleDisposePipeStreamReader(Encoding.Unicode.GetBytes("AA\r\nBB\r\n"));
            List<string?> codes = [];
            await foreach (var record in FixedWidth.DeserializeRecordsAsync<Utf16LineRecord>(
                normalProxy,
                options,
                Encoding.Unicode,
                cancellationToken: ct))
            {
                codes.Add(record.Code);
            }

            Assert.Equal(["AA", "BB"], codes);
            Assert.Equal(1, normalProxy.AdapterStream.DisposeCalls);
            Assert.Equal(1, normalProxy.CompleteCalls);

            var faultProxy = new SingleDisposePipeStreamReader(Encoding.Unicode.GetBytes("AA\r\nBB\r\n"));
            var faultEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in FixedWidth.DeserializeRecordsAsync<Utf16LineRecord>(
                    faultProxy,
                    options,
                    Encoding.Unicode,
                    cancellationToken: ct))
                {
                    throw new InvalidOperationException("consumer-abort");
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.Equal("consumer-abort", faultEx.Message);
            Assert.Equal(1, faultProxy.AdapterStream.DisposeCalls);
            Assert.Equal(1, faultProxy.CompleteCalls);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvPipeReaders_BatchRefillWhenAdvanceToThrows_ResetsWindowConsumedOnRetry()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool forwardBeforeThrow in new[] { false, true })
        {
            // 1. Csv.CreatePipeSequenceReader
            {
                var pipe = new Pipe();
                await pipe.Writer.WriteAsync("a,1\nbb,"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                var proxy = new ConditionalFaultAdvancePipeReader(pipe.Reader, forwardBeforeThrow);
                await using var seqReader = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

                Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", seqReader.Current[0].ToString());
                Assert.Equal("1", seqReader.Current[1].ToString());

                // Batch drains after row 1 and hits RefillNeeded with windowConsumed=4; AdvanceTo throws once.
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await pipe.Writer.WriteAsync("2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("bb", seqReader.Current[0].ToString());
                Assert.Equal("2", seqReader.Current[1].ToString());
                Assert.False(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            // 2. Csv.ReadFromPipeReaderAsync
            {
                var pipe = new Pipe();
                await pipe.Writer.WriteAsync("a,1\nbb,"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                var proxy = new ConditionalFaultAdvancePipeReader(pipe.Reader, forwardBeforeThrow);
                await using var enumerator = Csv.ReadFromPipeReaderAsync(
                    proxy,
                    new CsvReadOptions { UseSimdIfAvailable = true },
                    ct).GetAsyncEnumerator(ct);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", enumerator.Current[0].ToString());
                Assert.Equal("1", enumerator.Current[1].ToString());

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await pipe.Writer.WriteAsync("2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("bb", enumerator.Current[0].ToString());
                Assert.Equal("2", enumerator.Current[1].ToString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_ForwardThenThrowAdvanceAfterFullSegment_DoesNotDropBytesFromRecycledPipeSegment()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader: consume full segment "a,1\n" -> AdvanceTo forwards & throws -> writer flushes "b,2\n" into recycled segment.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("a,1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxy = new ConditionalFaultAdvancePipeReader(pipe.Reader, forwardBeforeThrow: true);
            await using var seqReader = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions());

            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", seqReader.Current[0].ToString());
            Assert.Equal("1", seqReader.Current[1].ToString());

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await pipe.Writer.WriteAsync("b,2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("b", seqReader.Current[0].ToString());
            Assert.Equal("2", seqReader.Current[1].ToString());
            Assert.False(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. Csv.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("a,1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxy = new ConditionalFaultAdvancePipeReader(pipe.Reader, forwardBeforeThrow: true);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions(), ct).GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", enumerator.Current[0].ToString());

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await pipe.Writer.WriteAsync("b,2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("b", enumerator.Current[0].ToString());
            Assert.Equal("2", enumerator.Current[1].ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxy = new ConditionalFaultAdvancePipeReader(pipe.Reader, forwardBeforeThrow: true);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(
                proxy,
                new FixedWidthReadOptions { HasHeaderRow = false },
                ct).GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", enumerator.Current.ToDecodedString());

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await pipe.Writer.WriteAsync("ROW2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", enumerator.Current.ToDecodedString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 4. Jsonl.ReadLinesAsync: Subcase A retry MoveNextAsync, Subcase B DisposeAsync + reopen inner PipeReader.
        {
            var pipeA = new Pipe();
            await pipeA.Writer.WriteAsync("[]\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxyA = new ConditionalFaultAdvancePipeReader(pipeA.Reader, forwardBeforeThrow: true);
            await using var enumA = Jsonl.ReadLinesAsync(proxyA, cancellationToken: ct).GetAsyncEnumerator(ct);

            Assert.True(await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("[]", enumA.Current.ToString());

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await pipeA.Writer.WriteAsync("{\"k\":2}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipeA.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":2}", enumA.Current.ToString());
            Assert.False(await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            await pipeA.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var pipeB = new Pipe();
            await pipeB.Writer.WriteAsync("[]\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxyB = new ConditionalFaultAdvancePipeReader(pipeB.Reader, forwardBeforeThrow: true);
            await using (var enumB = Jsonl.ReadLinesAsync(proxyB, cancellationToken: ct).GetAsyncEnumerator(ct))
            {
                Assert.True(await enumB.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("[]", enumB.Current.ToString());

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumB.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                // Write fresh data into the recycled segment BEFORE disposing so repeat-dispose/reopen both exercise it.
                await pipeB.Writer.WriteAsync("{\"k\":3}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipeB.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            List<string> reopened = [];
            await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipeB.Reader, cancellationToken: ct))
            {
                reopened.Add(line.ToString());
            }

            Assert.Equal(["{\"k\":3}"], reopened);
            await pipeB.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_RegistrationAbortWhenDrainAdvanceThrowsBeforeForwarding_RecoversOnRetryAndReopen()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool forwardCancel in new[] { true, false })
        {
            // Subcase 1: Same Jsonl enumerator retries MoveNextAsync after registration abort + pre-forward drain AdvanceTo fault.
            {
                var pipe = new Pipe(new PipeOptions(readerScheduler: PipeScheduler.Inline, useSynchronizationContext: false));
                var proxy = new RegistrationAbortWithAdvanceFaultPipeReader(pipe.Reader, forwardCancel);
                await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

                ValueTask<bool> pendingFirst = enumerator.MoveNextAsync();
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await pendingFirst.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                await pipe.Writer.WriteAsync("{\"k\":1}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                // Second AdvanceTo succeeds when retrying MoveNextAsync, draining the stranded read and reading "{\"k\":1}".
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("{\"k\":1}", enumerator.Current.ToString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // Subcase 2: DisposeAsync + reopen inner PipeReader recovers cleanly without stranding the active read.
            {
                var pipe = new Pipe(new PipeOptions(readerScheduler: PipeScheduler.Inline, useSynchronizationContext: false));
                var proxy = new RegistrationAbortWithAdvanceFaultPipeReader(pipe.Reader, forwardCancel);

                await using (var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct))
                {
                    ValueTask<bool> pendingFirst = enumerator.MoveNextAsync();
                    var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await pendingFirst.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("reg-fault", regEx.Message);

                    await pipe.Writer.WriteAsync("{\"k\":2}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                }

                List<string> reopened = [];
                await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
                {
                    reopened.Add(line.ToString());
                }

                Assert.Equal(["{\"k\":2}"], reopened);
                await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task StreamBackedPipeReaders_AdvanceFaultBeforeAndAfterForwarding_PreservesExactRowsAndEof()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool forwardBeforeThrow in new[] { false, true })
        {
            // 1. Multi-row single-buffer refill (partial consumed) + no-trailing-newline EOF on StreamPipeReader
            // CSV (CreatePipeSequenceReader + ReadFromPipeReaderAsync)
            {
                await using var stream = new MemoryStream("a,1\nb,2"u8.ToArray());
                var proxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(stream), forwardBeforeThrow);
                await using var seqReader = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

                Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", seqReader.Current[0].ToString());
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", ex.Message);

                Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("b", seqReader.Current[0].ToString());
                Assert.False(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            {
                await using var stream = new MemoryStream("a,1\nb,2"u8.ToArray());
                var proxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(stream), forwardBeforeThrow);
                await using var enumerator = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions { UseSimdIfAvailable = true }, ct).GetAsyncEnumerator(ct);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", enumerator.Current[0].ToString());
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", ex.Message);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("b", enumerator.Current[0].ToString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            // FixedWidth
            {
                await using var stream = new MemoryStream("ROW1\nROW2"u8.ToArray());
                var proxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(stream), forwardBeforeThrow);
                await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", ex.Message);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            // JSONL
            {
                await using var stream = new MemoryStream("{\"k\":1}\n{\"k\":2}"u8.ToArray());
                var proxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(stream), forwardBeforeThrow);
                await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("{\"k\":1}", enumerator.Current.ToString());
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", ex.Message);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            // 2. Multi-chunk (>4096 bytes) refill across StreamPipeReader chunks without duplicate or dropped rows
            string largeCsv = string.Concat(Enumerable.Range(0, 600).Select(i => $"r{i:D3},v{i:D3}\n"));
            await using var largeCsvStream = new MemoryStream(Encoding.UTF8.GetBytes(largeCsv));
            var largeCsvProxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(largeCsvStream), forwardBeforeThrow);
            List<string> actualCsvKeys = [];
            await using (var enumerator = Csv.ReadFromPipeReaderAsync(largeCsvProxy, new CsvReadOptions { MaxRowCount = 1_000, UseSimdIfAvailable = true }, ct).GetAsyncEnumerator(ct))
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    }
                    catch (InvalidOperationException ex) when (ex.Message == "transient-advance")
                    {
                        continue;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    actualCsvKeys.Add(enumerator.Current[0].ToString());
                }
            }

            Assert.Equal(Enumerable.Range(0, 600).Select(i => $"r{i:D3}"), actualCsvKeys);

            string largeJsonl = string.Concat(Enumerable.Range(0, 600).Select(i => $"{{\"k\":{i}}}\n"));
            await using var largeJsonlStream = new MemoryStream(Encoding.UTF8.GetBytes(largeJsonl));
            var largeJsonlProxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(largeJsonlStream), forwardBeforeThrow);
            List<string> actualJsonl = [];
            await using (var enumerator = Jsonl.ReadLinesAsync(largeJsonlProxy, cancellationToken: ct).GetAsyncEnumerator(ct))
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    }
                    catch (InvalidOperationException ex) when (ex.Message == "transient-advance")
                    {
                        continue;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    actualJsonl.Add(enumerator.Current.ToString());
                }
            }

            Assert.Equal(Enumerable.Range(0, 600).Select(i => $"{{\"k\":{i}}}"), actualJsonl);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlReadLinesAsync_DisposeWhenUnadvancedReadReleaseThrows_SurfacesErrorAndRecoversOnRepeatDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("{\"k\":1}\n{\"k\":2"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

        var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 2, forwardBeforeThrow: false, useOce: false);
        var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);
        try
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            // Second line is incomplete, so MoveNextAsync calls AdvanceTo to refill and faults (#1),
            // leaving HasUnadvancedRead = true at the start of "{\"k\":2".
            var advanceEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advanceEx.Message);

            await pipe.Writer.WriteAsync("}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Second AdvanceTo fault (#2) happens on first DisposeAsync() while releasing HasUnadvancedRead;
            // DisposeAsync must surface the failure while retaining HasUnadvancedRead for retry.
            var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", disposeEx.Message);

            // Third AdvanceTo succeeds on repeat DisposeAsync(), releasing the unadvanced read cleanly.
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        List<string> remaining = [];
        await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
        {
            remaining.Add(line.ToString());
        }

        Assert.Equal(["{\"k\":2}"], remaining);
        await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncOnlyPipeReader_AdvanceFaultBeforeForwarding_RecoversOnRetryAndDispose()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1a. JSONL retry MoveNextAsync after pre-forward AdvanceTo fault when TryRead always returns false.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("{\"value\":"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            var advanceEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advanceEx.Message);

            await pipe.Writer.WriteAsync("1}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"value\":1}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 1b. JSONL DisposeAsync + reopen inner PipeReader after pre-forward AdvanceTo fault when TryRead always returns false.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("{\"value\":"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);

            await using (var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct))
            {
                var advanceEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", advanceEx.Message);
            }

            await pipe.Writer.WriteAsync("1}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            List<string> lines = [];
            await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
            {
                lines.Add(line.ToString());
            }

            Assert.Equal(["{\"value\":1}"], lines);
            await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 2. CSV (CreatePipeSequenceReader) retry + dispose/reopen when TryRead always returns false.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("a,1\nbb,"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", csv.Current[0].ToString());

            var advanceEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advanceEx.Message);

            await pipe.Writer.WriteAsync("2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("bb", csv.Current[0].ToString());
            Assert.Equal("2", csv.Current[1].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. FixedWidth (ReadFromPipeReaderAsync) retry + dispose when TryRead always returns false.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("ROW1\nROW"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advanceEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advanceEx.Message);

            await pipe.Writer.WriteAsync("2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task StreamBackedPipeReaders_AdvanceFaultAfterEarlierExaminedRefill_PreservesExactRows()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool forwardBeforeThrow in new[] { false, true })
        {
            foreach (bool fullConsumeSecondRead in new[] { false, true })
            {
                // CSV: Read 1 ("a,1\nb,2") refills with examined=End (Call 1 succeeds, setting _isExamined=true),
                // Read 2 adds "\n" (full consume) or "\nc,3" (partial consume) and faults on AdvanceTo Call 2,
                // then Read 3 delivers "d,4\n".
                {
                    byte[] c1 = "a,1\nb,2"u8.ToArray();
                    byte[] c2 = fullConsumeSecondRead ? "\n"u8.ToArray() : "\nc,3"u8.ToArray();
                    byte[] c3 = fullConsumeSecondRead ? "d,4\n"u8.ToArray() : "\nd,4\n"u8.ToArray();
                    await using var stream = new ChunkedMemoryStream([c1, c2, c3]);
                    var proxy = new FaultOnNthAdvancePipeReader(PipeReader.Create(stream), faultCallNumber: 2, forwardBeforeThrow);
                    await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

                    List<string> actual = [];
                    while (true)
                    {
                        bool moved;
                        try
                        {
                            moved = await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                        }
                        catch (InvalidOperationException ex) when (ex.Message == "nth-advance-fault")
                        {
                            continue;
                        }

                        if (!moved)
                        {
                            break;
                        }

                        actual.Add($"{csv.Current[0].ToString()}:{csv.Current[1].ToString()}");
                    }

                    string[] expected = fullConsumeSecondRead
                        ? ["a:1", "b:2", "d:4"]
                        : ["a:1", "b:2", "c:3", "d:4"];
                    Assert.Equal(expected, actual);
                }

                // FixedWidth: Same multi-read StreamPipeReader transition with fault on AdvanceTo Call 2.
                {
                    byte[] c1 = "ROW1\nRO"u8.ToArray();
                    byte[] c2 = fullConsumeSecondRead ? "W2\n"u8.ToArray() : "W2\nROW"u8.ToArray();
                    byte[] c3 = fullConsumeSecondRead ? "ROW4\n"u8.ToArray() : "3\nROW4\n"u8.ToArray();
                    await using var stream = new ChunkedMemoryStream([c1, c2, c3]);
                    var proxy = new FaultOnNthAdvancePipeReader(PipeReader.Create(stream), faultCallNumber: 2, forwardBeforeThrow);
                    await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

                    List<string> actual = [];
                    while (true)
                    {
                        bool moved;
                        try
                        {
                            moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                        }
                        catch (InvalidOperationException ex) when (ex.Message == "nth-advance-fault")
                        {
                            continue;
                        }

                        if (!moved)
                        {
                            break;
                        }

                        actual.Add(Encoding.UTF8.GetString(enumerator.Current.RawRecord));
                    }

                    string[] expected = fullConsumeSecondRead
                        ? ["ROW1", "ROW2", "ROW4"]
                        : ["ROW1", "ROW2", "ROW3", "ROW4"];
                    Assert.Equal(expected, actual);
                }

                // JSONL: Same multi-read StreamPipeReader transition with fault on AdvanceTo Call 2.
                {
                    byte[] c1 = "{\"k\":1}\n{\"k\":2"u8.ToArray();
                    byte[] c2 = fullConsumeSecondRead ? "}\n"u8.ToArray() : "}\n{\"k\":3"u8.ToArray();
                    byte[] c3 = fullConsumeSecondRead ? "{\"k\":4}\n"u8.ToArray() : "}\n{\"k\":4}\n"u8.ToArray();
                    await using var stream = new ChunkedMemoryStream([c1, c2, c3]);
                    var proxy = new FaultOnNthAdvancePipeReader(PipeReader.Create(stream), faultCallNumber: 2, forwardBeforeThrow);
                    await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

                    List<string> actual = [];
                    while (true)
                    {
                        bool moved;
                        try
                        {
                            moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                        }
                        catch (InvalidOperationException ex) when (ex.Message == "nth-advance-fault")
                        {
                            continue;
                        }

                        if (!moved)
                        {
                            break;
                        }

                        actual.Add(enumerator.Current.ToString());
                    }

                    string[] expected = fullConsumeSecondRead
                        ? ["{\"k\":1}", "{\"k\":2}", "{\"k\":4}"]
                        : ["{\"k\":1}", "{\"k\":2}", "{\"k\":3}", "{\"k\":4}"];
                    Assert.Equal(expected, actual);
                }
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task StreamBackedPipeReaders_EmptyEofForwardThenThrowAdvance_RecoversOnRetryAndDispose()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader on empty StreamPipeReader when forwardBeforeThrow=true AdvanceTo throws at EOF
        {
            await using var stream = new MemoryStream([]);
            var proxy = new FaultingAdvancePipeReader(PipeReader.Create(stream), throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);

            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync on empty StreamPipeReader when forwardBeforeThrow=true AdvanceTo throws at EOF
        {
            await using var stream = new MemoryStream([]);
            var proxy = new FaultingAdvancePipeReader(PipeReader.Create(stream), throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);

            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync on empty StreamPipeReader when forwardBeforeThrow=true AdvanceTo throws at EOF
        {
            await using var stream = new MemoryStream([]);
            var proxy = new FaultingAdvancePipeReader(PipeReader.Create(stream), throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);

            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task StreamBackedPipeReaders_AdvanceFaultFollowedByCancelPendingRead_PreservesCancellation()
    {
        var ct = TestContext.Current.CancellationToken;

        // CSV
        {
            await using var stream = new ChunkedMemoryStream(["a,1\n"u8.ToArray(), "b,2\n"u8.ToArray()]);
            var proxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(stream), forwardBeforeThrow: false);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            proxy.CancelPendingRead();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("b", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // FixedWidth
        {
            await using var stream = new ChunkedMemoryStream(["ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray()]);
            var proxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(stream), forwardBeforeThrow: false);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            proxy.CancelPendingRead();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // JSONL
        {
            await using var stream = new ChunkedMemoryStream(["{\"k\":1}\n"u8.ToArray(), "{\"k\":2}\n"u8.ToArray()]);
            var proxy = new ConditionalFaultAdvancePipeReader(PipeReader.Create(stream), forwardBeforeThrow: false);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            proxy.CancelPendingRead();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_CleanupErrorAfterSuccessfulRetryFollowingIoException_IsNotSuppressed()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader: transient IOException -> retry succeeds -> CompleteAsync throws on dispose.
        {
            var pipe = new TransientIoThenCleanupFaultPipeReader("a,1\n"u8.ToArray(), throwOnAdvanceOnDispose: false);
            var csv = Csv.CreatePipeSequenceReader(pipe, new CsvReadOptions());
            await Assert.ThrowsAsync<IOException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            pipe.ArmCleanupFault();
            var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("cleanup-boom", disposeEx.Message);
        }

        // 2. FixedWidthPipeSequenceReader: transient IOException -> retry succeeds -> CompleteAsync throws on dispose.
        {
            var pipe = new TransientIoThenCleanupFaultPipeReader("ROW1\n"u8.ToArray(), throwOnAdvanceOnDispose: false);
            var reader = new FixedWidthPipeSequenceReader(pipe, new FixedWidthReadOptions { HasHeaderRow = false });
            await Assert.ThrowsAsync<IOException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", reader.Current.ToOwnedRow().ToDecodedString());
            Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            pipe.ArmCleanupFault();
            var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("cleanup-boom", disposeEx.Message);
        }

        // 3. Jsonl.ReadLinesAsync: transient IOException -> retry yields line 1 -> early break -> AdvanceTo throws on dispose.
        {
            var pipe = new TransientIoThenCleanupFaultPipeReader("{\"k\":1}\n{\"k\":2}\n"u8.ToArray(), throwOnAdvanceOnDispose: true);
            var enumerator = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
            await Assert.ThrowsAsync<IOException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            pipe.ArmCleanupFault();
            var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("cleanup-boom", disposeEx.Message);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task InMemoryPipeReaders_ForwardAdvanceThrowThenRecycleAndCancelPendingRead_PreservesFreshRow()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            await pipe.Writer.WriteAsync("a,1\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("b,2\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);
            await pipe.Writer.CompleteAsync();

            proxy.CancelPendingRead();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("b", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("ROW2\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);
            await pipe.Writer.CompleteAsync();

            proxy.CancelPendingRead();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("{\"k\":1}\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("{\"k\":2}\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);
            await pipe.Writer.CompleteAsync();

            proxy.CancelPendingRead();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncOnlyPipeReaders_ZeroLengthTerminalSegmentAdvanceFaultBeforeForward_ReleasesReadOnRetryAndDispose()
    {
        var ct = TestContext.Current.CancellationToken;

        static async Task<Pipe> CreateEmptyZeroLengthTerminalSegmentPipeAsync(CancellationToken token)
        {
            var pipe = new Pipe();
            _ = pipe.Writer.GetMemory(16);
            pipe.Writer.Advance(0);
            await pipe.Writer.FlushAsync(token).ConfigureAwait(false);
            await pipe.Writer.CompleteAsync().ConfigureAwait(false);
            return pipe;
        }

        // 1a. CSV retry to EOF
        {
            Pipe pipe = await CreateEmptyZeroLengthTerminalSegmentPipeAsync(ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);

            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 1b. CSV dispose after fault
        {
            Pipe pipe = await CreateEmptyZeroLengthTerminalSegmentPipeAsync(ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);

            await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 2a. FixedWidth retry to EOF
        {
            Pipe pipe = await CreateEmptyZeroLengthTerminalSegmentPipeAsync(ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);

            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2b. FixedWidth dispose after fault
        {
            Pipe pipe = await CreateEmptyZeroLengthTerminalSegmentPipeAsync(ct);
            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex.Message);

            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 3a. JSONL retry to EOF + reopen caller-owned pipe
        {
            Pipe pipe = await CreateEmptyZeroLengthTerminalSegmentPipeAsync(ct);
            try
            {
                var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
                await using (var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct))
                {
                    var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("transient-advance", ex.Message);

                    Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                }

                ReadResult followUp = await pipe.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                pipe.Reader.AdvanceTo(followUp.Buffer.End);
            }
            finally
            {
                await pipe.Reader.CompleteAsync();
            }
        }

        // 3b. JSONL dispose after fault + reopen caller-owned pipe
        {
            Pipe pipe = await CreateEmptyZeroLengthTerminalSegmentPipeAsync(ct);
            try
            {
                var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
                var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", ex.Message);

                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                ReadResult followUp = await pipe.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                pipe.Reader.AdvanceTo(followUp.Buffer.End);
            }
            finally
            {
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvReadFromPipeReaderAsync_TransientIoExceptionOnAdvanceTo_KeepsPipeOpenForRetry()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Synchronous MoveNextAsync path
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: false, useOce: false, useIo: true);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions { UseSimdIfAvailable = true }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("a,"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            var ioEx = await Assert.ThrowsAsync<IOException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ioEx.Message);

            FlushResult secondFlush = await pipe.Writer.WriteAsync("1\n"u8.ToArray(), ct);
            Assert.False(secondFlush.IsCompleted);
            await pipe.Writer.CompleteAsync();

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", enumerator.Current[0].ToString());
            Assert.Equal("1", enumerator.Current[1].ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. Suspended PendingMoveNext path
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: false, useOce: false, useIo: true);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions { UseSimdIfAvailable = true }, ct).GetAsyncEnumerator(ct);

            ValueTask<bool> pendingMoveNext = enumerator.MoveNextAsync();
            Assert.False(pendingMoveNext.IsCompleted);

            await pipe.Writer.WriteAsync("a,"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            var ioEx = await Assert.ThrowsAsync<IOException>(async () =>
                await pendingMoveNext.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ioEx.Message);

            FlushResult secondFlush = await pipe.Writer.WriteAsync("1\n"u8.ToArray(), ct);
            Assert.False(secondFlush.IsCompleted);
            await pipe.Writer.CompleteAsync();

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", enumerator.Current[0].ToString());
            Assert.Equal("1", enumerator.Current[1].ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_ForwardAdvanceThrowThenFlushAfterTryReadFalse_DoesNotDropFreshBytes()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            var proxy = new FlushAfterFalseTryReadPipeReader(pipe.Reader, () =>
            {
                pipe.Writer.Write("ROW2_LONG\n"u8);
                pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                pipe.Writer.Complete();
            });
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            await pipe.Writer.WriteAsync("r1\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            proxy.ArmFlushOnFalseTryRead();
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2_LONG", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new FlushAfterFalseTryReadPipeReader(pipe.Reader, () =>
            {
                pipe.Writer.Write("ROW2_LONG\n"u8);
                pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                pipe.Writer.Complete();
            });
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("r1\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            proxy.ArmFlushOnFalseTryRead();
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2_LONG", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync
        {
            var pipe = new Pipe();
            var proxy = new FlushAfterFalseTryReadPipeReader(pipe.Reader, () =>
            {
                pipe.Writer.Write("{\"k\":\"ROW2_LONG\"}\n"u8);
                pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                pipe.Writer.Complete();
            });
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("{\"k\":1}\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            proxy.ArmFlushOnFalseTryRead();
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":\"ROW2_LONG\"}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_SyncIoExceptionFromReadAsyncAfterAdvanceRecovery_CompletesPipe()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new AdvanceFaultThenSyncReadIoPipeReader(pipe.Reader);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions { UseSimdIfAvailable = true }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("a,"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            var ioEx = await Assert.ThrowsAsync<IOException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("sync-read-boom", ioEx.Message);
            Assert.Equal(1, proxy.CompleteCalls);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new AdvanceFaultThenSyncReadIoPipeReader(pipe.Reader);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("PART"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            var ioEx = await Assert.ThrowsAsync<IOException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("sync-read-boom", ioEx.Message);
            Assert.Equal(1, proxy.CompleteCalls);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlReadLinesAsync_OversizedUnterminatedLine_ReleasesBackpressuredWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8, useSynchronizationContext: false));
        try
        {
            byte[] payload = new byte[32];
            Array.Fill(payload, (byte)'a');
            pipe.Writer.Write(payload);
            Task<FlushResult> flushTask = pipe.Writer.FlushAsync(ct).AsTask();
            Assert.False(flushTask.IsCompleted);

            await using var enumerator = Jsonl.ReadLinesAsync(pipe.Reader, new JsonlReadOptions { MaxLineSizeBytes = 16 }, ct).GetAsyncEnumerator(ct);
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(JsonlErrorCode.LineTooLong, ex.ErrorCode);

            FlushResult flushResult = await flushTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(flushResult.IsCompleted);
            Assert.False(flushResult.IsCanceled);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_ForwardAdvanceThrowThenGetMemoryReuseBeforeFlush_DoesNotDropFreshBytes()
    {
        var ct = TestContext.Current.CancellationToken;

        static string WriteFilledRecycledSegmentWithGetMemory(PipeWriter writer, string prefix, string suffix)
        {
            Memory<byte> firstMem = writer.GetMemory(4096);
            int totalFirst = firstMem.Length;
            byte[] prefixBytes = Encoding.UTF8.GetBytes(prefix);
            prefixBytes.CopyTo(firstMem.Span);
            firstMem.Span[prefixBytes.Length..].Fill((byte)'X');
            writer.Advance(totalFirst);

            // Allocating a second segment commits firstMem's length on the recycled BufferSegment BEFORE FlushAsync.
            Memory<byte> secondMem = writer.GetMemory(4096);
            byte[] suffixBytes = Encoding.UTF8.GetBytes(suffix);
            suffixBytes.CopyTo(secondMem.Span);
            writer.Advance(suffixBytes.Length);

            return prefix + new string('X', totalFirst - prefixBytes.Length);
        }

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            await pipe.Writer.WriteAsync("r1\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            string expectedBody = WriteFilledRecycledSegmentWithGetMemory(pipe.Writer, "ROW2_START", "\n");
            Task<bool> pendingMove = csv.MoveNextAsync(ct).AsTask();
            await pipe.Writer.FlushAsync(ct);
            await pipe.Writer.CompleteAsync();

            Assert.True(await pendingMove.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(expectedBody, csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("r1\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            string expectedBody = WriteFilledRecycledSegmentWithGetMemory(pipe.Writer, "ROW2_START", "\n");
            Task<bool> pendingMove = enumerator.MoveNextAsync().AsTask();
            await pipe.Writer.FlushAsync(ct);
            await pipe.Writer.CompleteAsync();

            Assert.True(await pendingMove.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(expectedBody, Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync
        {
            var pipe = new Pipe();
            var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("{\"k\":1}\n"u8.ToArray(), ct);
            await pipe.Writer.FlushAsync(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            string expectedPrefix = WriteFilledRecycledSegmentWithGetMemory(pipe.Writer, "{\"k\":\"ROW2_START", "\"}\n");
            Task<bool> pendingMove = enumerator.MoveNextAsync().AsTask();
            await pipe.Writer.FlushAsync(ct);
            await pipe.Writer.CompleteAsync();

            Assert.True(await pendingMove.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(expectedPrefix + "\"}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlReadLinesAsync_OversizedTerminatedLineWithTrailingData_ReleasesBackpressuredWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8, useSynchronizationContext: false));
        try
        {
            byte[] payload = new byte[17 + 1 + 32];
            Array.Fill(payload, (byte)'a');
            payload[17] = (byte)'\n';
            pipe.Writer.Write(payload);
            Task<FlushResult> flushTask = pipe.Writer.FlushAsync(ct).AsTask();
            Assert.False(flushTask.IsCompleted);

            await using var enumerator = Jsonl.ReadLinesAsync(pipe.Reader, new JsonlReadOptions { MaxLineSizeBytes = 16 }, ct).GetAsyncEnumerator(ct);
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(JsonlErrorCode.LineTooLong, ex.ErrorCode);

            FlushResult flushResult = await flushTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(flushResult.IsCompleted);
            Assert.False(flushResult.IsCanceled);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlReadLinesAsync_RepeatDisposeWhenReleaseKeepsFailing_SurfacesEachErrorUntilRecovered()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("{\"k\":1}\n{\"k\":2"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

        var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 3, forwardBeforeThrow: false, useOce: false);
        var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);
        try
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex1.Message);

            await pipe.Writer.WriteAsync("}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            // First DisposeAsync throws #2
            var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex2.Message);

            // Second DisposeAsync throws #3 instead of silently succeeding
            var ex3 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex3.Message);

            // Third DisposeAsync succeeds and releases the read
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        List<string> remaining = [];
        await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
        {
            remaining.Add(line.ToString());
        }

        Assert.Equal(["{\"k\":2}"], remaining);
        await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncStreamPipeReaders_PreForwardAdvanceFaultOnSecondRead_AdvancesWithoutDuplicatingPreviousRow()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            await using var stream = new AsyncChunkedMemoryStream(["a,1\nb,"u8.ToArray(), "2\nc,"u8.ToArray(), "3\n"u8.ToArray()]);
            var proxy = new FaultOnNthAdvancePipeReader(PipeReader.Create(stream), faultCallNumber: 2, forwardBeforeThrow: false);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", csv.Current[0].ToString());
            Assert.Equal("1", csv.Current[1].ToString());

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("b", csv.Current[0].ToString());
            Assert.Equal("2", csv.Current[1].ToString());

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("nth-advance-fault", ex.Message);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("c", csv.Current[0].ToString());
            Assert.Equal("3", csv.Current[1].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            await using var stream = new AsyncChunkedMemoryStream(["ROW1\nRO"u8.ToArray(), "W2\nRO"u8.ToArray(), "W3\n"u8.ToArray()]);
            var proxy = new FaultOnNthAdvancePipeReader(PipeReader.Create(stream), faultCallNumber: 2, forwardBeforeThrow: false);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("nth-advance-fault", ex.Message);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW3", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync
        {
            await using var stream = new AsyncChunkedMemoryStream(["{\"k\":1}\n{\"k\":"u8.ToArray(), "2}\n{\"k\":"u8.ToArray(), "3}\n"u8.ToArray()]);
            var proxy = new FaultOnNthAdvancePipeReader(PipeReader.Create(stream), faultCallNumber: 2, forwardBeforeThrow: false);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":2}", enumerator.Current.ToString());

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("nth-advance-fault", ex.Message);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":3}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncOnlyPipeReaders_ForwardAdvanceThrowThenFlushRecycledSegment_DoesNotDropFreshRow()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            var proxy = new AsyncOnlyForwardFaultAdvancePipeReader(pipe.Reader);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            await pipe.Writer.WriteAsync("r1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("r2\nr3\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r2", csv.Current[0].ToString());
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r3", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new AsyncOnlyForwardFaultAdvancePipeReader(pipe.Reader);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("ROW2\nROW3\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW3", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync
        {
            var pipe = new Pipe();
            var proxy = new AsyncOnlyForwardFaultAdvancePipeReader(pipe.Reader);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("{\"k\":1}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("{\"k\":2}\n{\"k\":3}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":3}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncOnlyPipeReaders_ForwardAdvanceThrowAfterImmediateRecycleFlush_DoesNotDropFreshRow()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            var proxy = new AsyncOnlyForwardThenFlushAndThrowPipeReader(pipe.Reader, () =>
            {
                pipe.Writer.Write("r2\nr3\n"u8);
                pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                pipe.Writer.Complete();
            });
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            await pipe.Writer.WriteAsync("r1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r2", csv.Current[0].ToString());
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r3", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new AsyncOnlyForwardThenFlushAndThrowPipeReader(pipe.Reader, () =>
            {
                pipe.Writer.Write("ROW2\nROW3\n"u8);
                pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                pipe.Writer.Complete();
            });
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW3", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3a. Jsonl.ReadLinesAsync retry MoveNextAsync
        {
            var pipe = new Pipe();
            var proxy = new AsyncOnlyForwardThenFlushAndThrowPipeReader(pipe.Reader, () =>
            {
                pipe.Writer.Write("{\"k\":2}\n{\"k\":3}\n"u8);
                pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                pipe.Writer.Complete();
            });
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("{\"k\":1}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":3}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3b. Jsonl.ReadLinesAsync DisposeAsync + reopen inner PipeReader
        {
            var pipe = new Pipe();
            try
            {
                var proxy = new AsyncOnlyForwardThenFlushAndThrowPipeReader(pipe.Reader, () =>
                {
                    pipe.Writer.Write("{\"k\":2}\n{\"k\":3}\n"u8);
                    pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                    pipe.Writer.Complete();
                });

                await pipe.Writer.WriteAsync("{\"k\":1}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                await using (var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct))
                {
                    Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

                    var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("transient-advance", advEx.Message);
                }

                List<string> remaining = [];
                await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
                {
                    remaining.Add(line.ToString());
                }

                Assert.Equal(["{\"k\":2}", "{\"k\":3}"], remaining);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncOnlyPipeReaders_PreForwardAdvanceFaultOnBackpressuredPipe_UnblocksWriterOnRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8, useSynchronizationContext: false));
        try
        {
            byte[] chunk = new byte[32];
            Array.Fill(chunk, (byte)'a');
            pipe.Writer.Write(chunk);
            Task<FlushResult> flushTask = pipe.Writer.FlushAsync(ct).AsTask();
            Assert.False(flushTask.IsCompleted);

            var proxy = new AsyncOnlyFaultAdvancePipeReader(pipe.Reader);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);
            Assert.False(flushTask.IsCompleted);

            Task<bool> pendingMove = csv.MoveNextAsync(ct).AsTask();
            FlushResult flushResult = await flushTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(flushResult.IsCompleted);

            await pipe.Writer.WriteAsync("\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await pendingMove.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(new string('a', 32), csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvReaders_MaxRowCountAtIntMaxValue_ThrowsTooManyRowsAndDisposesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new CsvReadOptions { MaxRowCount = int.MaxValue, UseSimdIfAvailable = true };

        // 1. Csv.CreatePipeSequenceReader
        {
            byte[] payload = "a,1\nb,2\n"u8.ToArray();
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            await using var csv = Csv.CreatePipeSequenceReader(pipe.Reader, options);
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", csv.Current[0].ToString());

            System.Reflection.FieldInfo rowNumberField = typeof(CsvPipeSequenceReader).GetField(
                "rowNumber",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            rowNumberField.SetValue(csv, int.MaxValue);

            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(CsvErrorCode.TooManyRows, ex.ErrorCode);
            await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 2. Csv.ReadFromPipeReaderAsync
        {
            byte[] payload = "a,1\nb,2\n"u8.ToArray();
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var enumerator = Csv.ReadFromPipeReaderAsync(pipe.Reader, options, ct).GetAsyncEnumerator(ct);
            try
            {
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", enumerator.Current[0].ToString());

                System.Reflection.FieldInfo seqField = enumerator.GetType().GetField(
                    "sequenceReader",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                object? seqReader = seqField.GetValue(enumerator);
                Assert.NotNull(seqReader);

                System.Reflection.FieldInfo rowNumberField = typeof(CsvPipeSequenceReader).GetField(
                    "rowNumber",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                rowNumberField.SetValue(seqReader, int.MaxValue);

                var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(CsvErrorCode.TooManyRows, ex.ErrorCode);
            }
            finally
            {
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
        }

        // 3. Csv.CreateAsyncStreamReader
        {
            await using var stream = new MemoryStream("a,1\nb,2\n"u8.ToArray());
            await using var reader = Csv.CreateAsyncStreamReader(stream, options, leaveOpen: true);

            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", reader.Current[0].ToString());

            System.Reflection.FieldInfo rowCountField = reader.GetType().GetField(
                "rowCount",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            rowCountField.SetValue(reader, int.MaxValue);

            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(CsvErrorCode.TooManyRows, ex.ErrorCode);
            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_ForwardAdvanceThrowWithOpenIdlePartialRow_RespectsCancellationAndDisposesImmediately()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader (AsyncOnly wrapper forwarding AdvanceTo with partial row left buffered)
        {
            var pipe = new Pipe();
            try
            {
                var proxy = new AsyncOnlyForwardFaultAdvancePipeReader(pipe.Reader);
                await pipe.Writer.WriteAsync("r1\npart"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });
                Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("r1", csv.Current[0].ToString());

                var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", advEx.Message);

                using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                retryCts.CancelAfter(TimeSpan.FromMilliseconds(100));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await csv.MoveNextAsync(retryCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync (FaultingAdvancePipeReader forwarding AdvanceTo with partial row left buffered)
        {
            var pipe = new Pipe();
            try
            {
                var proxy = new FaultingAdvancePipeReader(pipe.Reader, throwsRemaining: 1, forwardBeforeThrow: true, useOce: false);
                await pipe.Writer.WriteAsync("ROW1\nPART"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

                var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("transient-advance", advEx.Message);

                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }

        // 3. Jsonl.ReadLinesAsync (cancelable retry + immediate dispose while writer stays open and idle)
        {
            var pipe = new Pipe();
            try
            {
                var proxy = new AsyncOnlyForwardFaultAdvancePipeReader(pipe.Reader);
                await pipe.Writer.WriteAsync("{\"k\":1}\n{\"k\":2"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await using (var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: retryCts.Token).GetAsyncEnumerator(ct))
                {
                    Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

                    var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("transient-advance", advEx.Message);

                    retryCts.CancelAfter(TimeSpan.FromMilliseconds(100));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                    await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                }

                await pipe.Writer.WriteAsync("}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                List<string> remaining = [];
                await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
                {
                    remaining.Add(line.ToString());
                }

                Assert.Equal(["{\"k\":2}"], remaining);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task NotSupportedTryReadPipeReaders_ForwardAdvanceThrowWithPartialRow_DoesNotStuckReplay()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            var proxy = new NotSupportedTryReadForwardFaultPipeReader(pipe.Reader);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            await pipe.Writer.WriteAsync("r1\npar"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("t2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("part2", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync
        {
            var pipe = new Pipe();
            var proxy = new NotSupportedTryReadForwardFaultPipeReader(pipe.Reader);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(proxy, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("ROW1\nPAR"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("T2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("PART2", Encoding.UTF8.GetString(enumerator.Current.RawRecord));
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync
        {
            var pipe = new Pipe();
            var proxy = new NotSupportedTryReadForwardFaultPipeReader(pipe.Reader);
            await using var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);

            await pipe.Writer.WriteAsync("{\"k\":1}\n{\"k\":"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("2}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PooledValueTaskReacquirePipeReader_PreForwardAdvanceFault_DoesNotDoubleConsumeValueTask()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Csv.CreatePipeSequenceReader
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("r1\npar"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var proxy = new PooledSingleUseValueTaskPipeReader(pipe.Reader);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("r1", csv.Current[0].ToString());

            var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", advEx.Message);

            await pipe.Writer.WriteAsync("t2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("part2", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. Jsonl.ReadLinesAsync dispose recovery
        {
            var pipe = new Pipe();
            try
            {
                await pipe.Writer.WriteAsync("{\"k\":1}\n{\"k\":"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                var proxy = new PooledSingleUseValueTaskPipeReader(pipe.Reader);
                await using (var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct))
                {
                    Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

                    var advEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("transient-advance", advEx.Message);
                }

                await pipe.Writer.WriteAsync("2}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                List<string> remaining = [];
                await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
                {
                    remaining.Add(line.ToString());
                }

                Assert.Equal(["{\"k\":2}"], remaining);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncYieldingReacquirePipeReader_SecondAdvanceFault_PreservesRecoveryStateOnRetryAndDispose()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Retry MoveNextAsync with second AdvanceTo fault inside async FinishPipeReacquireAndReadAsync
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("a,1\nb,"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var proxy = new AsyncYieldingMultiFaultAdvancePipeReader(pipe.Reader, nonDefaultAdvanceFaults: 2);
            await using var csv = Csv.CreatePipeSequenceReader(proxy, new CsvReadOptions { UseSimdIfAvailable = true });

            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", csv.Current[0].ToString());

            var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex1.Message);

            await pipe.Writer.WriteAsync("2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Second AdvanceTo fault occurs after awaiting async reacquire, before AdvanceTo forwards.
            var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("transient-advance", ex2.Message);

            // Third MoveNextAsync still has HasUnadvancedRead preserved and recovers cleanly.
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("b", csv.Current[0].ToString());
            Assert.Equal("2", csv.Current[1].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. Jsonl DisposeAsync with second AdvanceTo fault inside PendingReacquireRelease
        {
            var pipe = new Pipe();
            try
            {
                await pipe.Writer.WriteAsync("{\"k\":1}\n{\"k\":"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await pipe.Writer.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                var proxy = new AsyncYieldingMultiFaultAdvancePipeReader(pipe.Reader, nonDefaultAdvanceFaults: 2);
                var enumerator = Jsonl.ReadLinesAsync(proxy, cancellationToken: ct).GetAsyncEnumerator(ct);
                try
                {
                    Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("{\"k\":1}", enumerator.Current.ToString());

                    var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("transient-advance", ex1.Message);

                    await pipe.Writer.WriteAsync("2}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                    // First DisposeAsync must surface the fault from PendingReacquireRelease and retain HasUnadvancedRead.
                    var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("transient-advance", disposeEx.Message);

                    // Repeat DisposeAsync succeeds cleanly and releases the unadvanced read.
                    await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                finally
                {
                    await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                }

                List<string> remaining = [];
                await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
                {
                    remaining.Add(line.ToString());
                }

                Assert.Equal(["{\"k\":2}"], remaining);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidthReaders_MaxRecordCountAtIntMaxValue_ThrowsTooManyRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixedOptions = new FixedWidthReadOptions { MaxRecordCount = int.MaxValue, MaxInputSize = null, RecordLength = 4, HasHeaderRow = false };
        var lineOptions = new FixedWidthReadOptions { MaxRecordCount = int.MaxValue, MaxInputSize = null, HasHeaderRow = false };

        // 1. FixedWidthPipeSequenceReader (fixed-length complete record)
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("AAAABBBB"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            await using var reader = new FixedWidthPipeSequenceReader(pipe.Reader, fixedOptions);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("AAAA", reader.Current.ToOwnedRow().ToDecodedString());

            System.Reflection.FieldInfo countField = typeof(FixedWidthPipeSequenceReader).GetField(
                "recordCount",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            countField.SetValue(reader, int.MaxValue);

            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 2. FixedWidthPipeSequenceReader (fixed-length trailing partial EOF record)
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("AAAABB"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            await using var reader = new FixedWidthPipeSequenceReader(pipe.Reader, fixedOptions);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("AAAA", reader.Current.ToOwnedRow().ToDecodedString());

            System.Reflection.FieldInfo countField = typeof(FixedWidthPipeSequenceReader).GetField(
                "recordCount",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            countField.SetValue(reader, int.MaxValue);

            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 3. FixedWidthPipeSequenceReader (line-delimited record)
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("AAA\nBBB\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            await using var reader = new FixedWidthPipeSequenceReader(pipe.Reader, lineOptions);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("AAA", reader.Current.ToOwnedRow().ToDecodedString());

            System.Reflection.FieldInfo countField = typeof(FixedWidthPipeSequenceReader).GetField(
                "recordCount",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            countField.SetValue(reader, int.MaxValue);

            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 4. FixedWidth.CreateAsyncStreamReader (fixed-length & line-delimited)
        foreach ((FixedWidthReadOptions opts, byte[] bytes, string first) in new[]
        {
            (fixedOptions, "AAAABBBB"u8.ToArray(), "AAAA"),
            (lineOptions, "AAA\nBBB\n"u8.ToArray(), "AAA")
        })
        {
            await using var stream = new MemoryStream(bytes);
            await using var reader = FixedWidth.CreateAsyncStreamReader(stream, opts, leaveOpen: true);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(first, reader.Current.RawRecord.ToString());

            System.Reflection.FieldInfo countField = reader.GetType().GetField(
                "recordCount",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            countField.SetValue(reader, int.MaxValue);

            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    private sealed class FlushAfterFalseTryReadPipeReader(PipeReader inner, Action onFalseTryRead) : PipeReader
    {
        private bool advanceFaultPending = true;
        private bool flushArmed;

        public void ArmFlushOnFalseTryRead() => flushArmed = true;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            inner.AdvanceTo(consumed, examined);
            if (advanceFaultPending)
            {
                advanceFaultPending = false;
                throw new InvalidOperationException("transient-advance");
            }
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (flushArmed)
            {
                flushArmed = false;
                onFalseTryRead();
            }

            return inner.ReadAsync(cancellationToken);
        }

        public override bool TryRead(out ReadResult result)
        {
            bool got = inner.TryRead(out result);
            if (!got && flushArmed)
            {
                flushArmed = false;
                onFalseTryRead();
            }

            return got;
        }
    }

    private sealed class AdvanceFaultThenSyncReadIoPipeReader(PipeReader inner) : PipeReader
    {
        private bool advanceFaultPending = true;
        private bool armReadIoFault;
        public int CompleteCalls { get; private set; }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (advanceFaultPending)
            {
                advanceFaultPending = false;
                armReadIoFault = true;
                throw new InvalidOperationException("transient-advance");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            CompleteCalls++;
            inner.Complete(exception);
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            CompleteCalls++;
            return inner.CompleteAsync(exception);
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (armReadIoFault)
            {
                armReadIoFault = false;
                throw new IOException("sync-read-boom");
            }

            return inner.ReadAsync(cancellationToken);
        }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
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
        bool useOce,
        bool useIo = false) : PipeReader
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

                if (useIo)
                {
                    throw new IOException("transient-advance");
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

    private sealed class SingleDisposePipeStreamReader(byte[] payload) : PipeReader
    {
        public SingleDisposeStream AdapterStream { get; } = new(payload);
        public int CompleteCalls { get; private set; }

        public override Stream AsStream(bool leaveOpen = false) => AdapterStream;
        public override void AdvanceTo(SequencePosition consumed) => throw new NotSupportedException();
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => throw new NotSupportedException();
        public override void CancelPendingRead() => throw new NotSupportedException();

        public override void Complete(Exception? exception = null) => CompleteCalls++;

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            CompleteCalls++;
            return ValueTask.CompletedTask;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override bool TryRead(out ReadResult result) => throw new NotSupportedException();
    }

    private sealed class SingleDisposeStream(byte[] payload) : MemoryStream(payload, writable: false)
    {
        public int DisposeCalls { get; private set; }

        public override ValueTask DisposeAsync()
        {
            DisposeCalls++;
            if (DisposeCalls > 1)
            {
                return ValueTask.FromException(new IOException("Duplicate adapter stream disposal."));
            }

            return base.DisposeAsync();
        }
    }

    private sealed class ConditionalFaultAdvancePipeReader(
        PipeReader inner,
        bool forwardBeforeThrow) : PipeReader
    {
        private SequencePosition lastReadStart;
        private bool faulted;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (!faulted && !consumed.Equals(lastReadStart))
            {
                faulted = true;
                if (forwardBeforeThrow)
                {
                    inner.AdvanceTo(consumed, examined);
                }

                throw new InvalidOperationException("transient-advance");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            ReadResult result = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            lastReadStart = result.Buffer.Start;
            return result;
        }

        public override bool TryRead(out ReadResult result)
        {
            if (inner.TryRead(out result))
            {
                lastReadStart = result.Buffer.Start;
                return true;
            }

            return false;
        }
    }

    private sealed class RegistrationAbortWithAdvanceFaultPipeReader(
        PipeReader inner,
        bool forwardCancel) : PipeReader, IValueTaskSource<ReadResult>
    {
        private int readCount;
        private int onCompletedCount;
        private bool armDrainAdvanceFault;
        private ValueTask<ReadResult> pendingInnerRead;
        private ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter innerAwaiter;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (armDrainAdvanceFault)
            {
                armDrainAdvanceFault = false;
                throw new InvalidOperationException("drain-advance-boom");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead()
        {
            if (forwardCancel)
            {
                inner.CancelPendingRead();
            }
        }
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref readCount) == 1)
            {
                pendingInnerRead = inner.ReadAsync(cancellationToken);
                innerAwaiter = pendingInnerRead.ConfigureAwait(false).GetAwaiter();
                return new ValueTask<ReadResult>(this, token: 0);
            }

            return inner.ReadAsync(cancellationToken);
        }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);

        public ReadResult GetResult(short token)
        {
            ReadResult result = innerAwaiter.GetResult();
            innerAwaiter = default;
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            if (innerAwaiter.IsCompleted)
            {
                return pendingInnerRead.IsFaulted
                    ? ValueTaskSourceStatus.Faulted
                    : pendingInnerRead.IsCanceled
                        ? ValueTaskSourceStatus.Canceled
                        : ValueTaskSourceStatus.Succeeded;
            }

            return ValueTaskSourceStatus.Pending;
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (Interlocked.Increment(ref onCompletedCount) == 1)
            {
                armDrainAdvanceFault = true;
                throw new InvalidOperationException("reg-fault");
            }

            if ((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) == 0)
            {
                innerAwaiter.UnsafeOnCompleted(() => continuation(state));
            }
            else
            {
                innerAwaiter.OnCompleted(() => continuation(state));
            }
        }
    }

    private sealed class AsyncOnlyFaultAdvancePipeReader(PipeReader inner) : PipeReader
    {
        private bool faulted;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (!faulted)
            {
                faulted = true;
                throw new InvalidOperationException("transient-advance");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }

    private sealed class AsyncOnlyForwardFaultAdvancePipeReader(PipeReader inner) : PipeReader
    {
        private bool faulted;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            inner.AdvanceTo(consumed, examined);
            if (!faulted)
            {
                faulted = true;
                throw new InvalidOperationException("transient-advance");
            }
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }

    private sealed class AsyncOnlyForwardThenFlushAndThrowPipeReader(PipeReader inner, Action onBeforeThrow) : PipeReader
    {
        private bool faulted;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            inner.AdvanceTo(consumed, examined);
            if (!faulted)
            {
                faulted = true;
                onBeforeThrow();
                throw new InvalidOperationException("transient-advance");
            }
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }

    private sealed class NotSupportedTryReadForwardFaultPipeReader(PipeReader inner) : PipeReader
    {
        private bool faulted;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            inner.AdvanceTo(consumed, examined);
            if (!faulted)
            {
                faulted = true;
                throw new InvalidOperationException("transient-advance");
            }
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public override bool TryRead(out ReadResult result)
            => throw new NotSupportedException("tryread-unsupported");
    }

    private sealed class PooledSingleUseValueTaskPipeReader(PipeReader inner) : PipeReader
    {
        private bool faulted;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (!faulted && !(consumed.Equals(default) && examined.Equals(default)))
            {
                faulted = true;
                throw new InvalidOperationException("transient-advance");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            ValueTask<ReadResult> innerTask = inner.ReadAsync(cancellationToken);
            if (!innerTask.IsCompletedSuccessfully)
            {
                return innerTask;
            }

            var source = new SingleUseCompletedSource(innerTask.Result);
            return new ValueTask<ReadResult>(source, source.Version);
        }

        private sealed class SingleUseCompletedSource : IValueTaskSource<ReadResult>
        {
            private ManualResetValueTaskSourceCore<ReadResult> core;

            public SingleUseCompletedSource(ReadResult result)
            {
                core.SetResult(result);
            }

            public short Version => core.Version;

            public ReadResult GetResult(short token)
            {
                try
                {
                    return core.GetResult(token);
                }
                finally
                {
                    core.Reset();
                }
            }

            public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
                => core.OnCompleted(continuation, state, token, flags);
        }
    }

    private sealed class AsyncYieldingMultiFaultAdvancePipeReader(PipeReader inner, int nonDefaultAdvanceFaults) : PipeReader
    {
        private int remainingFaults = nonDefaultAdvanceFaults;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (!(consumed.Equals(default) && examined.Equals(default)) && remainingFaults > 0)
            {
                remainingFaults--;
                throw new InvalidOperationException("transient-advance");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }

    private sealed class FaultOnNthAdvancePipeReader(
        PipeReader inner,
        int faultCallNumber,
        bool forwardBeforeThrow) : PipeReader
    {
        private int advanceCalls;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (Interlocked.Increment(ref advanceCalls) == faultCallNumber)
            {
                if (forwardBeforeThrow)
                {
                    inner.AdvanceTo(consumed, examined);
                }

                throw new InvalidOperationException("nth-advance-fault");
            }

            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);
        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
    }

    private sealed class ChunkedMemoryStream(byte[][] chunks) : Stream
    {
        private int chunkIndex;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (chunkIndex >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            byte[] chunk = chunks[chunkIndex++];
            if (chunk.Length > buffer.Length)
            {
                throw new InvalidOperationException($"Destination buffer ({buffer.Length}) smaller than chunk ({chunk.Length}).");
            }

            chunk.CopyTo(buffer);
            return ValueTask.FromResult(chunk.Length);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class AsyncChunkedMemoryStream(byte[][] chunks) : Stream
    {
        private int chunkIndex;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();

            if (chunkIndex >= chunks.Length)
            {
                return 0;
            }

            byte[] chunk = chunks[chunkIndex++];
            if (chunk.Length > buffer.Length)
            {
                throw new InvalidOperationException($"Destination buffer ({buffer.Length}) smaller than chunk ({chunk.Length}).");
            }

            chunk.CopyTo(buffer);
            return chunk.Length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class TransientIoThenCleanupFaultPipeReader(
        byte[] payload,
        bool throwOnAdvanceOnDispose) : PipeReader
    {
        private int reads;
        private bool cleanupFaultArmed;

        public void ArmCleanupFault() => cleanupFaultArmed = true;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (throwOnAdvanceOnDispose && cleanupFaultArmed)
            {
                throw new InvalidOperationException("cleanup-boom");
            }
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            if (!throwOnAdvanceOnDispose && cleanupFaultArmed)
            {
                return ValueTask.FromException(new InvalidOperationException("cleanup-boom"));
            }

            return default;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref reads);
            if (call == 1)
            {
                return ValueTask.FromException<ReadResult>(new IOException("transient-io"));
            }

            if (call == 2)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }
}
