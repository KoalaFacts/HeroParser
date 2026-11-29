using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;
using HeroParser.JsonLines;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Lifecycle, disposal, cancellation, execution-context isolation, and inline scheduling tests for <see cref="PipeReader"/> pipelines.
/// </summary>
public class FixedWidthAndJsonlPipeLifecycleTests
{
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

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidth_ReadFromPipeReader_ManualEnumerator_CompletesPipeReaderBeforeDisposeOnCancelAndEof()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Pre-canceled manual enumerator must complete the PipeReader before DisposeAsync() runs.
        {
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
            ValueTask<FlushResult> pausedFlush = pipe.Writer.WriteAsync(new byte[32], ct);
            Assert.False(pausedFlush.IsCompleted);

            using var preCanceledCts = new CancellationTokenSource();
            await preCanceledCts.CancelAsync();

            try
            {
                await using var enumerator = FixedWidth
                    .ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: preCanceledCts.Token)
                    .GetAsyncEnumerator(ct);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                // Writer must unblock BEFORE leaving the enumerator's await using scope.
                FlushResult flushResult = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(flushResult.IsCanceled);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
            }
        }

        // 2. Mid-stream cancellation during suspended async refill must complete the PipeReader before DisposeAsync() runs.
        {
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
            await pipe.Writer.WriteAsync("ROW1\npart"u8.ToArray(), ct);
            ValueTask<FlushResult> pausedFlush = pipe.Writer.WriteAsync(new byte[32], ct);
            Assert.False(pausedFlush.IsCompleted);

            using var midStreamCts = new CancellationTokenSource();
            try
            {
                await using var enumerator = FixedWidth
                    .ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: midStreamCts.Token)
                    .GetAsyncEnumerator(ct);

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", enumerator.Current.ToDecodedString());

                ValueTask<bool> pendingSecond = enumerator.MoveNextAsync();
                Assert.False(pendingSecond.IsCompleted);

                await midStreamCts.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await pendingSecond.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                FlushResult flushResult = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(flushResult.IsCanceled);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
            }
        }

        // 3. Both sync and async EOF must complete a stream-backed PipeReader before DisposeAsync() and never double-complete.
        foreach (bool delayCompletion in new[] { false, true })
        {
            using var stream = new TrackingStream("ROW1\n"u8.ToArray());
            PipeReader pipeReader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: false));
            var countingReader = new TrackingCompletePipeReader(pipeReader, delayFirstFlush: delayCompletion);

            await using (var enumerator = FixedWidth.ReadFromPipeReaderAsync(countingReader, cancellationToken: ct).GetAsyncEnumerator(ct))
            {
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", enumerator.Current.ToDecodedString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                Assert.Equal(1, countingReader.CompleteCount);
                Assert.True(stream.Disposed);
            }

            Assert.Equal(1, countingReader.CompleteCount);
        }

        // 4. Synchronous AsyncLocal mutation inside pre-canceled CompleteAsync must not leak back to caller.
        {
            var local = new AsyncLocal<string?> { Value = "caller" };
            var mutatingReader = new MutatingCompletePipeReader(() => local.Value = "mutated");
            using var preCanceledCts = new CancellationTokenSource();
            await preCanceledCts.CancelAsync();

            await using var enumerator = FixedWidth
                .ReadFromPipeReaderAsync(mutatingReader, cancellationToken: preCanceledCts.Token)
                .GetAsyncEnumerator(ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.Equal("caller", local.Value);
            Assert.Equal(1, mutatingReader.CompleteCount);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidth_ReadFromPipeReader_CancelPendingRead_RemainsRetryableOnSyncAndAsyncPaths()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Synchronous ReadAsync with pre-signaled CancelPendingRead() preserves unread bytes for retry.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct);
            pipe.Reader.CancelPendingRead();

            try
            {
                await using var enumerator = FixedWidth
                    .ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: ct)
                    .GetAsyncEnumerator(ct);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", enumerator.Current.ToDecodedString());

                await pipe.Writer.CompleteAsync();
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
            }
        }

        // 2. Suspended async ReadAsync interrupted by CancelPendingRead() remains retryable when data arrives.
        {
            var pipe = new Pipe();
            try
            {
                await using var enumerator = FixedWidth
                    .ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: ct)
                    .GetAsyncEnumerator(ct);

                ValueTask<bool> pending = enumerator.MoveNextAsync();
                Assert.False(pending.IsCompleted);

                pipe.Reader.CancelPendingRead();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await pipe.Writer.WriteAsync("ROW2\n"u8.ToArray(), ct);
                await pipe.Writer.CompleteAsync();

                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW2", enumerator.Current.ToDecodedString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidth_ReadFromPipeReader_InvalidDataAndThrowingDispose_CompleteSafely()
    {
        var ct = TestContext.Current.CancellationToken;

        // Pre-canceled read preserves cancellation when stream Dispose throws IOException.
        {
            using var throwingDisposeStream = new ThrowingOnDisposeStream("ROW1\n"u8.ToArray(), throwOnDispose: true);
            PipeReader disposePipe = PipeReader.Create(throwingDisposeStream, new StreamPipeReaderOptions(leaveOpen: false));
            using var preCanceled = new CancellationTokenSource();
            await preCanceled.CancelAsync();

            await using var preCanceledEnum = FixedWidth
                .ReadFromPipeReaderAsync(disposePipe, cancellationToken: preCanceled.Token)
                .GetAsyncEnumerator(ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await preCanceledEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(throwingDisposeStream.DisposeAttempted);
        }

        // Non-FixedWidth/non-IO terminal read failures (InvalidDataException) close the underlying stream before throwing.
        foreach (bool suspendBeforeFault in new[] { false, true })
        {
            using var faultStream = new FaultingReadStream(suspendBeforeFault);
            PipeReader faultPipe = PipeReader.Create(faultStream, new StreamPipeReaderOptions(leaveOpen: false));
            await using var faultEnum = FixedWidth
                .ReadFromPipeReaderAsync(faultPipe, cancellationToken: ct)
                .GetAsyncEnumerator(ct);

            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await faultEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            // Stream must already be disposed BEFORE leaving DisposeAsync().
            Assert.True(faultStream.Disposed);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_TerminalReadFailure_CompletesPipeReaderAndUnblocksBackpressuredWriterBeforeMoveNextThrows()
    {
        var ct = TestContext.Current.CancellationToken;

        // Synchronous and suspended async refill read failure paths on Fixed-Width and CSV real pipes.
        await AssertTerminalFailureUnblocksWriterBeforeDisposeAsync<FixedWidthPipeRow, FixedWidthException>(
            firstChunk: null,
            r => FixedWidth.ReadFromPipeReaderAsync(r, new FixedWidthReadOptions { MaxInputSize = 8 }, ct).GetAsyncEnumerator(ct),
            ct);
        await AssertTerminalFailureUnblocksWriterBeforeDisposeAsync<CsvPipeRow, CsvException>(
            firstChunk: null,
            r => Csv.ReadFromPipeReaderAsync(r, new CsvReadOptions { MaxInputSize = 8 }, ct).GetAsyncEnumerator(ct),
            ct);
        await AssertTerminalFailureUnblocksWriterBeforeDisposeAsync<FixedWidthPipeRow, FixedWidthException>(
            firstChunk: "abcd"u8.ToArray(),
            r => FixedWidth.ReadFromPipeReaderAsync(r, new FixedWidthReadOptions { MaxInputSize = 8 }, ct).GetAsyncEnumerator(ct),
            ct);
        await AssertTerminalFailureUnblocksWriterBeforeDisposeAsync<CsvPipeRow, CsvException>(
            firstChunk: "a,b,"u8.ToArray(),
            r => Csv.ReadFromPipeReaderAsync(r, new CsvReadOptions { MaxInputSize = 8 }, ct).GetAsyncEnumerator(ct),
            ct);

        // Buffered CSV fast-path MaxRowCount failure after yielding first row must also complete PipeReader before throwing.
        {
            var fastPipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
            await fastPipe.Writer.WriteAsync("a,1\nb,2\n"u8.ToArray(), ct);
            ValueTask<FlushResult> pausedFlush = fastPipe.Writer.WriteAsync(new byte[32], ct);
            Assert.False(pausedFlush.IsCompleted);

            await using var fastEnumerator = Csv.ReadFromPipeReaderAsync(
                fastPipe.Reader,
                new CsvReadOptions { MaxRowCount = 1 },
                ct).GetAsyncEnumerator(ct);
            try
            {
                Assert.True(await fastEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", fastEnumerator.Current[0].ToString());

                await Assert.ThrowsAsync<CsvException>(async () =>
                    await fastEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                FlushResult flush = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(flush.IsCanceled);
            }
            finally
            {
                await fastPipe.Writer.CompleteAsync();
            }
        }

        static async Task AssertTerminalFailureUnblocksWriterBeforeDisposeAsync<TRow, TException>(
            byte[]? firstChunk,
            Func<PipeReader, IAsyncEnumerator<TRow>> createEnumerator,
            CancellationToken token)
            where TException : Exception
        {
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
            ValueTask<FlushResult> pausedFlush;
            ValueTask<bool> pendingMove;
            if (firstChunk is not null)
            {
                await pipe.Writer.WriteAsync(firstChunk, token);
                await using var enumerator = createEnumerator(pipe.Reader);
                pendingMove = enumerator.MoveNextAsync();
                Assert.False(pendingMove.IsCompleted);
                pausedFlush = pipe.Writer.WriteAsync(new byte[32], token);
                Assert.False(pausedFlush.IsCompleted);

                try
                {
                    await Assert.ThrowsAsync<TException>(async () =>
                        await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                    // Writer must already be unblocked BEFORE DisposeAsync() runs.
                    FlushResult flush = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.False(flush.IsCanceled);
                }
                finally
                {
                    await pipe.Writer.CompleteAsync();
                }

                return;
            }

            await using var syncEnumerator = createEnumerator(pipe.Reader);
            pausedFlush = pipe.Writer.WriteAsync(new byte[32], token);
            Assert.False(pausedFlush.IsCompleted);
            pendingMove = syncEnumerator.MoveNextAsync();

            try
            {
                await Assert.ThrowsAsync<TException>(async () =>
                    await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                // Writer must already be unblocked BEFORE DisposeAsync() runs.
                FlushResult flush = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.False(flush.IsCanceled);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_CrossThreadFragmentedRefills_CompleteWithoutHanging()
    {
        var ct = TestContext.Current.CancellationToken;

        var csvPipe = new CrossThreadTwoChunkPipeReader(
            Encoding.UTF8.GetBytes("alpha,"),
            Encoding.UTF8.GetBytes("beta\n"));
        await using (var csvEnum = Csv.ReadFromPipeReaderAsync(csvPipe, cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            Assert.True(await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("alpha", csvEnum.Current[0].ToString());
            Assert.Equal("beta", csvEnum.Current[1].ToString());
            Assert.False(await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        Assert.True(csvPipe.SuspendedReads >= 2);

        var fwPipe = new CrossThreadTwoChunkPipeReader(
            Encoding.UTF8.GetBytes("AL"),
            Encoding.UTF8.GetBytes("ICE\n"));
        await using (var fwEnum = FixedWidth.ReadFromPipeReaderAsync(fwPipe, cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            Assert.True(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ALICE", fwEnum.Current.ToDecodedString());
            Assert.False(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        Assert.True(fwPipe.SuspendedReads >= 2);

        var jsonlPipe = new CrossThreadTwoChunkPipeReader(
            Encoding.UTF8.GetBytes("{\"id\":"),
            Encoding.UTF8.GetBytes("42}\n"));
        await using var jsonlEnum = Jsonl.ReadLinesAsync(jsonlPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await jsonlEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("{\"id\":42}", jsonlEnum.Current.ToString());
        Assert.False(await jsonlEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.True(jsonlPipe.SuspendedReads >= 2);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_InlineRegistrationsAfterSuspension_DoNotRecurseStack()
    {
        var ct = TestContext.Current.CancellationToken;
        const int inlineRefills = 320;

        await AssertNoStackGrowthAsync(
            inlineRefills,
            chunkByte: (byte)'a',
            finalBytes: Encoding.UTF8.GetBytes(",b\n"),
            reader => Csv.ReadFromPipeReaderAsync(reader, cancellationToken: ct).GetAsyncEnumerator(ct),
            row => Assert.Equal("b", row[1].ToString()),
            ct);

        await AssertNoStackGrowthAsync(
            inlineRefills,
            chunkByte: (byte)'x',
            finalBytes: Encoding.UTF8.GetBytes("\n"),
            reader => FixedWidth.ReadFromPipeReaderAsync(reader, cancellationToken: ct).GetAsyncEnumerator(ct),
            row => Assert.Equal(inlineRefills, row.Length),
            ct);

        await AssertNoStackGrowthAsync(
            inlineRefills,
            chunkByte: (byte)' ',
            finalBytes: Encoding.UTF8.GetBytes("{\"ok\":true}\n"),
            reader => Jsonl.ReadLinesAsync(reader, cancellationToken: ct).GetAsyncEnumerator(ct),
            line => Assert.Contains("\"ok\":true", line.ToString(), StringComparison.Ordinal),
            ct);

        static async Task AssertNoStackGrowthAsync<T>(
            int refills,
            byte chunkByte,
            byte[] finalBytes,
            Func<PipeReader, IAsyncEnumerator<T>> createEnumerator,
            Action<T> assertRow,
            CancellationToken token)
        {
            var pipe = new InlineAfterSuspendPipeReader(refills, chunkByte, finalBytes);
            await using var enumerator = createEnumerator(pipe);
            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            Assert.False(pendingMove.IsCompleted);
            pipe.TriggerSuspendedRead();
            Assert.True(await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            assertRow(enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.InRange(pipe.MaxStackDelta, -4, 4);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SuspendedRefills_PreserveExecutionContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();
        const string expected = "trace-v2.10";

        ambient.Value = expected;
        var csvPipe = new ExecutionContextCheckingPipeReader(
            ambient,
            Encoding.UTF8.GetBytes("alpha,"),
            Encoding.UTF8.GetBytes("beta\n"));
        await using (var enumerator = Csv.ReadFromPipeReaderAsync(csvPipe, cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            ValueTask<bool> pending = enumerator.MoveNextAsync();
            csvPipe.ReleaseFirstReadOnThreadPool();
            Assert.True(await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("beta", enumerator.Current[1].ToString());
            Assert.Equal(expected, csvPipe.ObservedRefillAmbient);
        }

        ambient.Value = expected;
        var fwPipe = new ExecutionContextCheckingPipeReader(
            ambient,
            Encoding.UTF8.GetBytes("AL"),
            Encoding.UTF8.GetBytes("ICE\n"));
        await using (var enumerator = FixedWidth.ReadFromPipeReaderAsync(fwPipe, cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            ValueTask<bool> pending = enumerator.MoveNextAsync();
            fwPipe.ReleaseFirstReadOnThreadPool();
            Assert.True(await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ALICE", enumerator.Current.ToDecodedString());
            Assert.Equal(expected, fwPipe.ObservedRefillAmbient);
        }

        ambient.Value = expected;
        var jsonlPipe = new ExecutionContextCheckingPipeReader(
            ambient,
            Encoding.UTF8.GetBytes("{\"id\":"),
            Encoding.UTF8.GetBytes("7}\n"));
        await using var enumerator2 = Jsonl.ReadLinesAsync(jsonlPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
        ValueTask<bool> pending2 = enumerator2.MoveNextAsync();
        jsonlPipe.ReleaseFirstReadOnThreadPool();
        Assert.True(await pending2.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("{\"id\":7}", enumerator2.Current.ToString());
        Assert.Equal(expected, jsonlPipe.ObservedRefillAmbient);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_PreSignaledCancelPendingRead_ReturnsCanceledTask()
    {
        var ct = TestContext.Current.CancellationToken;
        using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var suppliedToken = activeCts.Token;

        var preCanceledSeq = Csv.CreatePipeSequenceReader(new PreCanceledPipeReader());
        await using (preCanceledSeq)
        {
            Task<bool> task = preCanceledSeq.MoveNextAsync(suppliedToken).AsTask();
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(task.IsCanceled);
            Assert.Equal(suppliedToken, ex.CancellationToken);
            Assert.Contains("underlying PipeReader read was canceled", ex.Message, StringComparison.Ordinal);
        }

        await using (var csvEnum = Csv.ReadFromPipeReaderAsync(new PreCanceledPipeReader(), cancellationToken: suppliedToken).GetAsyncEnumerator(suppliedToken))
        {
            Task<bool> task = csvEnum.MoveNextAsync().AsTask();
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(task.IsCanceled);
            Assert.Equal(suppliedToken, ex.CancellationToken);
        }

        await using (var fwEnum = FixedWidth.ReadFromPipeReaderAsync(new PreCanceledPipeReader(), cancellationToken: suppliedToken).GetAsyncEnumerator(suppliedToken))
        {
            Task<bool> task = fwEnum.MoveNextAsync().AsTask();
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(task.IsCanceled);
            Assert.Equal(suppliedToken, ex.CancellationToken);
        }

        await using var jsonlEnum = Jsonl.ReadLinesAsync(new PreCanceledPipeReader(), cancellationToken: suppliedToken).GetAsyncEnumerator(suppliedToken);
        Task<bool> jsonlTask = jsonlEnum.MoveNextAsync().AsTask();
        var jsonlEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await jsonlTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.True(jsonlTask.IsCanceled);
        Assert.Equal(suppliedToken, jsonlEx.CancellationToken);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_PendingReadFaultsWithOutOfMemoryException_PropagatesWithoutHanging()
    {
        var ct = TestContext.Current.CancellationToken;

        var csvPipe = new SuspendedFaultingPipeReader(ct);
        await using (var csvEnum = Csv.ReadFromPipeReaderAsync(csvPipe, cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            Task<bool> task = csvEnum.MoveNextAsync().AsTask();
            csvPipe.FaultOnThreadPool(new OutOfMemoryException("synthetic-csv-oom"));
            var ex = await Assert.ThrowsAsync<OutOfMemoryException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("synthetic-csv-oom", ex.Message);
        }

        var fwPipe = new SuspendedFaultingPipeReader(ct);
        await using (var fwEnum = FixedWidth.ReadFromPipeReaderAsync(fwPipe, cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            Task<bool> task = fwEnum.MoveNextAsync().AsTask();
            fwPipe.FaultOnThreadPool(new OutOfMemoryException("synthetic-fw-oom"));
            var ex = await Assert.ThrowsAsync<OutOfMemoryException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("synthetic-fw-oom", ex.Message);
        }

        var jsonlPipe = new SuspendedFaultingPipeReader(ct);
        await using var jsonlEnum = Jsonl.ReadLinesAsync(jsonlPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
        Task<bool> jsonlTask = jsonlEnum.MoveNextAsync().AsTask();
        jsonlPipe.FaultOnThreadPool(new OutOfMemoryException("synthetic-jsonl-oom"));
        var jsonlEx = await Assert.ThrowsAsync<OutOfMemoryException>(async () => await jsonlTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("synthetic-jsonl-oom", jsonlEx.Message);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SyncRefillAsyncLocalMutation_DoesNotLeakToCaller()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertContextIsolatedAsync(
            ambient,
            "caller-csv",
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            Encoding.UTF8.GetBytes("a,b\n"),
            ct);

        await AssertContextIsolatedAsync(
            ambient,
            "caller-fw",
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            Encoding.UTF8.GetBytes("ALICE\n"),
            ct);

        await AssertContextIsolatedAsync(
            ambient,
            "caller-jsonl",
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            Encoding.UTF8.GetBytes("{\"id\":1}\n"),
            ct);

        static async Task AssertContextIsolatedAsync<T>(
            AsyncLocal<string?> ambientLocal,
            string expectedAmbient,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            byte[] payload,
            CancellationToken token)
        {
            var originalSyncCtx = new SynchronizationContext();
            var priorSyncCtx = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(originalSyncCtx);
            try
            {
                ambientLocal.Value = expectedAmbient;
                var reader1 = new MutatingSyncPipeReader(ambientLocal, payload);
                await using (var enumerator1 = createEnumerator(reader1, token))
                {
                    ValueTask<bool> first = enumerator1.MoveNextAsync();
                    Assert.Equal(expectedAmbient, ambientLocal.Value);
                    Assert.Same(originalSyncCtx, SynchronizationContext.Current);
                    Assert.True(await first.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                }

                ambientLocal.Value = expectedAmbient;
                var reader2 = new MutatingSyncPipeReader(ambientLocal, payload);
                await using var enumerator2 = createEnumerator(reader2, token);
                ValueTask<bool> suppressedMove = MoveWithSuppressedFlow(enumerator2);
                Assert.Equal(expectedAmbient, ambientLocal.Value);
                Assert.Same(originalSyncCtx, SynchronizationContext.Current);
                Assert.True(await suppressedMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSyncCtx);
            }

            static ValueTask<bool> MoveWithSuppressedFlow(IAsyncEnumerator<T> enumerator)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    return enumerator.MoveNextAsync();
                }
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_InlineHandoff_PreservesCallbackExecutionContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertHandoffContextAsync(
            suppressFlowInCallback: false,
            suppressFlowAtCaller: false,
            expectedThirdReadAmbient: "refill-context",
            ct);

        await AssertHandoffContextAsync(
            suppressFlowInCallback: true,
            suppressFlowAtCaller: false,
            expectedThirdReadAmbient: null,
            ct);

        await AssertHandoffContextAsync(
            suppressFlowInCallback: true,
            suppressFlowAtCaller: true,
            expectedThirdReadAmbient: null,
            ct);

        async Task AssertHandoffContextAsync(
            bool suppressFlowInCallback,
            bool suppressFlowAtCaller,
            string? expectedThirdReadAmbient,
            CancellationToken token)
        {
            ambient.Value = "caller";
            var csvPipe = new InlineHandoffContextPipeReader(
                ambient,
                Encoding.UTF8.GetBytes("alpha,"),
                Encoding.UTF8.GetBytes("beta,"),
                Encoding.UTF8.GetBytes("gamma\n"),
                token,
                suppressFlowInCallback);
            await using (var csvEnum = Csv.ReadFromPipeReaderAsync(csvPipe, cancellationToken: token).GetAsyncEnumerator(token))
            {
                ValueTask<bool> csvMove = suppressFlowAtCaller ? MoveWithSuppressedFlow(csvEnum) : csvEnum.MoveNextAsync();
                Assert.True(await csvMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.Equal("gamma", csvEnum.Current[2].ToString());
                Assert.Equal(expectedThirdReadAmbient, csvPipe.ObservedThirdReadAmbient);
            }

            ambient.Value = "caller";
            var fwPipe = new InlineHandoffContextPipeReader(
                ambient,
                Encoding.UTF8.GetBytes("AL"),
                Encoding.UTF8.GetBytes("IC"),
                Encoding.UTF8.GetBytes("E\n"),
                token,
                suppressFlowInCallback);
            await using (var fwEnum = FixedWidth.ReadFromPipeReaderAsync(fwPipe, cancellationToken: token).GetAsyncEnumerator(token))
            {
                ValueTask<bool> fwMove = suppressFlowAtCaller ? MoveWithSuppressedFlow(fwEnum) : fwEnum.MoveNextAsync();
                Assert.True(await fwMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.Equal("ALICE", fwEnum.Current.ToDecodedString());
                Assert.Equal(expectedThirdReadAmbient, fwPipe.ObservedThirdReadAmbient);
            }

            ambient.Value = "caller";
            var jsonlPipe = new InlineHandoffContextPipeReader(
                ambient,
                Encoding.UTF8.GetBytes("{\"a\":"),
                Encoding.UTF8.GetBytes("1,"),
                Encoding.UTF8.GetBytes("\"b\":2}\n"),
                token,
                suppressFlowInCallback);
            await using var jsonlEnum = Jsonl.ReadLinesAsync(jsonlPipe, cancellationToken: token).GetAsyncEnumerator(token);
            ValueTask<bool> jsonlMove = suppressFlowAtCaller ? MoveWithSuppressedFlow(jsonlEnum) : jsonlEnum.MoveNextAsync();
            Assert.True(await jsonlMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("{\"a\":1,\"b\":2}", jsonlEnum.Current.ToString());
            Assert.Equal(expectedThirdReadAmbient, jsonlPipe.ObservedThirdReadAmbient);
        }

        static ValueTask<bool> MoveWithSuppressedFlow<T>(IAsyncEnumerator<T> enumerator)
        {
            using (ExecutionContext.SuppressFlow())
            {
                return enumerator.MoveNextAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_BufferedAdvanceTo_IsolatesCallerExecutionAndSyncContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertBufferedAdvanceIsolatedAsync(
            ambient,
            "caller-csv",
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            Encoding.UTF8.GetBytes("a,1\n"),
            Encoding.UTF8.GetBytes("b,2\n"),
            ct);

        await AssertBufferedAdvanceIsolatedAsync(
            ambient,
            "caller-fw",
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            Encoding.UTF8.GetBytes("ALICE\n"),
            Encoding.UTF8.GetBytes("BOB\n"),
            ct);

        await AssertBufferedAdvanceIsolatedAsync(
            ambient,
            "caller-jsonl",
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            Encoding.UTF8.GetBytes("{\"id\":1}\n"),
            Encoding.UTF8.GetBytes("{\"id\":2}\n"),
            ct);

        static async Task AssertBufferedAdvanceIsolatedAsync<T>(
            AsyncLocal<string?> ambientLocal,
            string expectedAmbient,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            byte[] chunk1,
            byte[] chunk2,
            CancellationToken token)
        {
            var originalSyncCtx = new SynchronizationContext();
            var priorSyncCtx = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(originalSyncCtx);
            try
            {
                ambientLocal.Value = expectedAmbient;
                var reader1 = new BufferedAdvanceMutatingPipeReader(ambientLocal, chunk1, chunk2);
                await using (var enumerator1 = createEnumerator(reader1, token))
                {
                    for (int step = 0; step < 3; step++)
                    {
                        ValueTask<bool> move = enumerator1.MoveNextAsync();
                        Assert.Equal(expectedAmbient, ambientLocal.Value);
                        Assert.Same(originalSyncCtx, SynchronizationContext.Current);
                        bool hasRow = await move.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                        Assert.Equal(step < 2, hasRow);
                    }
                }
                Assert.True(reader1.AdvanceCalledCount > 0);

                ambientLocal.Value = expectedAmbient;
                var reader2 = new BufferedAdvanceMutatingPipeReader(ambientLocal, chunk1, chunk2);
                await using var enumerator2 = createEnumerator(reader2, token);
                for (int step = 0; step < 3; step++)
                {
                    ValueTask<bool> suppressedMove = MoveWithSuppressedFlow(enumerator2);
                    Assert.Equal(expectedAmbient, ambientLocal.Value);
                    Assert.Same(originalSyncCtx, SynchronizationContext.Current);
                    bool hasRow = await suppressedMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(step < 2, hasRow);
                }
                Assert.True(reader2.AdvanceCalledCount > 0);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSyncCtx);
            }

            static ValueTask<bool> MoveWithSuppressedFlow(IAsyncEnumerator<T> enumerator)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    return enumerator.MoveNextAsync();
                }
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DisposeAsync_DisposesLinkedCtsWhenCompleteThrowsSynchronously()
    {
        var ct = TestContext.Current.CancellationToken;
        using var methodCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var enumCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        await methodCts.CancelAsync();
        await using (var fwPreCanceledEnum = FixedWidth.ReadFromPipeReaderAsync(
            new SyncThrowCompletePipeReader(Encoding.UTF8.GetBytes("ALICE\n")),
            cancellationToken: methodCts.Token).GetAsyncEnumerator(enumCts.Token))
        {
            var fwPreCanceledCts = GetLinkedCancellationSource(fwPreCanceledEnum);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await fwPreCanceledEnum.MoveNextAsync());
            await fwPreCanceledEnum.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => _ = fwPreCanceledCts.Token);
        }

        using var activeFwMethodCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using (var fwEnum = FixedWidth.ReadFromPipeReaderAsync(
            new SyncThrowCompletePipeReader(Encoding.UTF8.GetBytes("ALICE\n")),
            cancellationToken: activeFwMethodCts.Token).GetAsyncEnumerator(enumCts.Token))
        {
            var fwLinkedCts = GetLinkedCancellationSource(fwEnum);
            Assert.True(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await fwEnum.DisposeAsync());
            Assert.Equal("sync-complete-failure", ex.Message);
            Assert.Throws<ObjectDisposedException>(() => _ = fwLinkedCts.Token);
        }

        using var activeMethodCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var csvEnum = Csv.ReadFromPipeReaderAsync(
            new SyncThrowCompletePipeReader(Encoding.UTF8.GetBytes("a,b\n")),
            cancellationToken: activeMethodCts.Token).GetAsyncEnumerator(enumCts.Token);
        var csvLinkedCts = GetLinkedCancellationSource(csvEnum);
        Assert.True(await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        var csvEx = await Assert.ThrowsAsync<InvalidOperationException>(async () => await csvEnum.DisposeAsync());
        Assert.Equal("sync-complete-failure", csvEx.Message);
        Assert.Throws<ObjectDisposedException>(() => _ = csvLinkedCts.Token);

        static CancellationTokenSource GetLinkedCancellationSource(object enumerator)
        {
            var field = enumerator.GetType().GetField("linkedCancellationSource", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            var cts = field.GetValue(enumerator) as CancellationTokenSource;
            Assert.NotNull(cts);
            return cts;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_InlineScheduler_30000Rows_DoesNotStackOverflow()
    {
        var ct = TestContext.Current.CancellationToken;
        const int rowCount = 30_000;

        await RunInlinePipeAsync(
            "a,b\n"u8.ToArray(),
            pipe => Csv.ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct),
            rowCount,
            ct);

        await RunInlinePipeAsync(
            "ALICE\n"u8.ToArray(),
            pipe => FixedWidth.ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct),
            rowCount,
            ct);

        await RunInlinePipeAsync(
            "{\"id\":1}\n"u8.ToArray(),
            pipe => Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct),
            rowCount,
            ct);

        static async Task RunInlinePipeAsync<T>(
            byte[] rowBytes,
            Func<Pipe, IAsyncEnumerator<T>> createEnumerator,
            int totalRows,
            CancellationToken token)
        {
            var pipe = new Pipe(new PipeOptions(
                readerScheduler: PipeScheduler.Inline,
                writerScheduler: PipeScheduler.Inline,
                pauseWriterThreshold: 0));
            await using var enumerator = createEnumerator(pipe);

            int seen = 0;
            var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Pump()
            {
                try
                {
                    while (true)
                    {
                        ValueTask<bool> move = enumerator.MoveNextAsync();
                        if (!move.IsCompleted)
                        {
                            move.ConfigureAwait(false).GetAwaiter().OnCompleted(() =>
                            {
                                try
                                {
                                    if (move.GetAwaiter().GetResult())
                                    {
                                        seen++;
                                        Pump();
                                    }
                                    else
                                    {
                                        done.TrySetResult(null);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    done.TrySetResult(ex);
                                }
                            });

                            if (seen < totalRows)
                            {
                                var span = pipe.Writer.GetSpan(rowBytes.Length);
                                rowBytes.CopyTo(span);
                                pipe.Writer.Advance(rowBytes.Length);
                                _ = pipe.Writer.FlushAsync(token);
                            }
                            else
                            {
                                pipe.Writer.Complete();
                            }

                            return;
                        }

                        if (!move.Result)
                        {
                            done.TrySetResult(null);
                            return;
                        }

                        seen++;
                    }
                }
                catch (Exception ex)
                {
                    done.TrySetResult(ex);
                }
            }

            Pump();

            Exception? error = await done.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Null(error);
            Assert.Equal(totalRows, seen);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DisposeAsync_IsolatesCallerContextAndCleansUpOnThrow()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertDisposeContextIsolatedAsync(
            ambient,
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            "a,b\nc,d\n"u8.ToArray(),
            preCancel: false,
            ct);

        await AssertDisposeContextIsolatedAsync(
            ambient,
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            "ALICE\nBOB\n"u8.ToArray(),
            preCancel: false,
            ct);

        await AssertDisposeContextIsolatedAsync(
            ambient,
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            "ALICE\nBOB\n"u8.ToArray(),
            preCancel: true,
            ct);

        await AssertDisposeContextIsolatedAsync(
            ambient,
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            "{\"id\":1}\n{\"id\":2}\n"u8.ToArray(),
            preCancel: false,
            ct);

        using var methodCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var enumCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var throwReader = new FixedWidthAndJsonlPipeAllocationTests.MultiSegmentPipeReader("{\"key\":\"value\"}\n{\"next\":2}\n"u8.ToArray(), segmentSize: 4, segmentsPerRead: 2);
        var throwingAdvanceReader = new ThrowingAdvancePipeReader(throwReader);
        await using var jsonlEnum = Jsonl.ReadLinesAsync(throwingAdvanceReader, cancellationToken: methodCts.Token)
            .GetAsyncEnumerator(enumCts.Token);
        var ctsField = jsonlEnum.GetType().GetField("linkedCancellationSource", BindingFlags.Instance | BindingFlags.NonPublic);
        var bufField = jsonlEnum.GetType().GetField("rentedLineBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(ctsField);
        Assert.NotNull(bufField);
        var linkedCts = ctsField.GetValue(jsonlEnum) as CancellationTokenSource;
        Assert.NotNull(linkedCts);

        Assert.True(await jsonlEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.NotNull(bufField.GetValue(jsonlEnum));
        throwingAdvanceReader.ThrowOnAdvance = true;

        var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () => await jsonlEnum.DisposeAsync());
        Assert.Equal("advance-failure", disposeEx.Message);
        Assert.Null(bufField.GetValue(jsonlEnum));
        Assert.Throws<ObjectDisposedException>(() => _ = linkedCts.Token);

        static async Task AssertDisposeContextIsolatedAsync<T>(
            AsyncLocal<string?> ambientLocal,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            byte[] payload,
            bool preCancel,
            CancellationToken token)
        {
            var originalSyncCtx = new SynchronizationContext();
            var priorSyncCtx = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(originalSyncCtx);
            try
            {
                foreach (bool suppress in (bool[])[false, true])
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    ambientLocal.Value = "caller-dispose";
                    var pipeReader = new MutatingDisposePipeReader(ambientLocal, payload);
                    var enumerator = createEnumerator(pipeReader, cts.Token);
                    if (preCancel)
                    {
                        await cts.CancelAsync();
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
                    }
                    else
                    {
                        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                    }

                    ambientLocal.Value = "caller-dispose";
                    ValueTask disposeTask = suppress ? DisposeSuppressed(enumerator) : enumerator.DisposeAsync();
                    Assert.Equal("caller-dispose", ambientLocal.Value);
                    Assert.Same(originalSyncCtx, SynchronizationContext.Current);
                    await disposeTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.True(pipeReader.MutatedOnDispose);
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSyncCtx);
            }

            static ValueTask DisposeSuppressed(IAsyncDisposable target)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    return target.DisposeAsync();
                }
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SyncReadCanceledDuringRead_ThrowsOperationCanceled()
    {
        var ct = TestContext.Current.CancellationToken;

        using (var csvCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var csvPipe = new CancelDuringSyncReadPipeReader(csvCts, "a,b\nc,d\n"u8.ToArray());
            await using var csvEnum = Csv.ReadFromPipeReaderAsync(csvPipe, cancellationToken: csvCts.Token).GetAsyncEnumerator(ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await csvEnum.MoveNextAsync());
        }

        using var fwCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fwPipe = new CancelDuringSyncReadPipeReader(fwCts, "ALICE\nBOB\n"u8.ToArray());
        await using var fwEnum = FixedWidth.ReadFromPipeReaderAsync(fwPipe, cancellationToken: fwCts.Token).GetAsyncEnumerator(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await fwEnum.MoveNextAsync());
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_CustomMemoryManager_IsolatesBufferedRowContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertIsolatedAsync(
            ambient,
            "a,1\nb,2\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertIsolatedAsync(
            ambient,
            "ALICE\nBOB\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertIsolatedAsync(
            ambient,
            "{\"id\":1}\n{\"id\":2}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        static async Task AssertIsolatedAsync<T>(
            AsyncLocal<string?> ambientLocal,
            byte[] payload,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            CancellationToken token)
        {
            using var manager = new AmbientMutatingMemoryManager(ambientLocal, payload);
            var reader = new MemoryManagerPipeReader(manager.Memory);
            await using var enumerator = createEnumerator(reader, token);

            ambientLocal.Value = "caller-mem";
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("caller-mem", ambientLocal.Value);

            ValueTask<bool> secondMove = enumerator.MoveNextAsync();
            Assert.Equal("caller-mem", ambientLocal.Value);
            Assert.True(await secondMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            ValueTask<bool> thirdMove = enumerator.MoveNextAsync();
            Assert.Equal("caller-mem", ambientLocal.Value);
            Assert.False(await thirdMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
        }
    }


    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DisposeCompletedIValueTaskSourceAndSuppressedReadCallback_IsolatesContexts()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertIsolatedAsync(
            ambient,
            "a,b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            checkCompletedDispose: false,
            ct);

        await AssertIsolatedAsync(
            ambient,
            "ALICE\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            checkCompletedDispose: true,
            ct);

        await AssertIsolatedAsync(
            ambient,
            "{\"id\":1}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            checkCompletedDispose: false,
            ct);

        // Also verify CsvPipeSequenceReader directly when CompleteAsync returns a completed IValueTaskSource ValueTask.
        var priorSync = SynchronizationContext.Current;
        var origSync = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(origSync);
        try
        {
            ambient.Value = "caller-seq-dispose";
            var seqPipe = new CompletedDisposeAndSuppressFlowCallbackPipeReader(ambient, "a,b\n"u8.ToArray());
            var seqReader = Csv.CreatePipeSequenceReader(seqPipe);
            await seqReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("caller-seq-dispose", ambient.Value);
            Assert.Same(origSync, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(priorSync);
        }

        static async Task AssertIsolatedAsync<T>(
            AsyncLocal<string?> ambientLocal,
            byte[] payload,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            bool checkCompletedDispose,
            CancellationToken token)
        {
            var priorSync = SynchronizationContext.Current;
            var origSync = new SynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(origSync);
            try
            {
                ambientLocal.Value = "caller-producer";
                var pipeReader = new CompletedDisposeAndSuppressFlowCallbackPipeReader(ambientLocal, payload);
                await using (var enumerator = createEnumerator(pipeReader, token))
                {
                    ValueTask<bool> pending;
                    using (ExecutionContext.SuppressFlow())
                    {
                        pending = enumerator.MoveNextAsync();
                    }

                    Assert.False(pending.IsCompleted);
                    ambientLocal.Value = "producer-before-deliver";
                    SynchronizationContext.SetSynchronizationContext(origSync);
                    pipeReader.Deliver();
                    Assert.Equal("producer-before-deliver", ambientLocal.Value);
                    Assert.Same(origSync, SynchronizationContext.Current);
                    Assert.True(await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                }

                if (checkCompletedDispose)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    ambientLocal.Value = "caller-pre-cancel";
                    SynchronizationContext.SetSynchronizationContext(origSync);
                    var disposePipe = new CompletedDisposeAndSuppressFlowCallbackPipeReader(ambientLocal, payload);
                    var disposeEnum = createEnumerator(disposePipe, cts.Token);
                    await cts.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await disposeEnum.MoveNextAsync());
                    await disposeEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal("caller-pre-cancel", ambientLocal.Value);
                    Assert.Same(origSync, SynchronizationContext.Current);
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }
        }
    }

    private sealed class CrossThreadTwoChunkPipeReader(byte[] chunk1, byte[] chunk2)
        : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int step;
        private int suspendedReads;
        private readonly byte[] combined = [.. chunk1, .. chunk2];

        public int SuspendedReads => Volatile.Read(ref suspendedReads);

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            core.Reset();
            Interlocked.Increment(ref step);
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            int currentStep = Volatile.Read(ref step);
            Interlocked.Increment(ref suspendedReads);
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                if (currentStep == 1)
                {
                    core.SetResult(new ReadResult(new ReadOnlySequence<byte>(chunk1), isCanceled: false, isCompleted: false));
                }
                else
                {
                    core.SetResult(new ReadResult(new ReadOnlySequence<byte>(combined), isCanceled: false, isCompleted: true));
                }
            }, state: null);
        }
    }

    private sealed class InlineAfterSuspendPipeReader : PipeReader, IValueTaskSource<ReadResult>
    {
        private readonly byte[] buffer;
        private readonly int inlineRefills;
        private int step;
        private int baseStackLines = -1;
        private Action<object?>? pendingContinuation;
        private object? pendingState;
        private ReadResult pendingResult;
        private ManualResetValueTaskSourceCore<ReadResult> core;

        public InlineAfterSuspendPipeReader(int inlineRefills, byte chunkByte, byte[] finalBytes)
        {
            this.inlineRefills = inlineRefills;
            buffer = new byte[inlineRefills + finalBytes.Length];
            Array.Fill(buffer, chunkByte, 0, inlineRefills);
            finalBytes.CopyTo(buffer, inlineRefills);
        }

        public int MaxStackDelta { get; private set; }

        public void TriggerSuspendedRead()
        {
            var continuation = pendingContinuation!;
            var state = pendingState;
            pendingContinuation = null;
            pendingState = null;
            core.SetResult(pendingResult);
            continuation(state);
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            core.Reset();
            int current = ++step;
            bool isLast = current > inlineRefills;
            int length = isLast ? buffer.Length : current;
            pendingResult = new ReadResult(new ReadOnlySequence<byte>(buffer, 0, length), isCanceled: false, isCompleted: isLast);
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (step == 1)
            {
                pendingContinuation = continuation;
                pendingState = state;
                return;
            }

            int stackLines = Environment.StackTrace.Split('\n').Length;
            if (baseStackLines < 0)
            {
                baseStackLines = stackLines;
            }
            else
            {
                int delta = stackLines - baseStackLines;
                if (Math.Abs(delta) > Math.Abs(MaxStackDelta))
                {
                    MaxStackDelta = delta;
                }
            }

            core.SetResult(pendingResult);
            continuation(state);
        }
    }

    private sealed class ExecutionContextCheckingPipeReader(
        AsyncLocal<string?> ambient,
        byte[] chunk1,
        byte[] chunk2) : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int step;
        private readonly byte[] combined = [.. chunk1, .. chunk2];

        public string? ObservedRefillAmbient { get; private set; }

        public void ReleaseFirstReadOnThreadPool()
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
                core.SetResult(new ReadResult(new ReadOnlySequence<byte>(chunk1), isCanceled: false, isCompleted: false)),
                state: null);
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int currentStep = Interlocked.Increment(ref step);
            if (currentStep == 1)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            ObservedRefillAmbient = ambient.Value;
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(combined), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class PreCanceledPipeReader : PipeReader
    {
        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: true, isCompleted: false));

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class SuspendedFaultingPipeReader(CancellationToken testCt)
        : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;

        public void FaultOnThreadPool(Exception exception)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(5, testCt).ConfigureAwait(false);
                core.SetException(exception);
            }, testCt);
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            core.Reset();
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class MutatingSyncPipeReader(AsyncLocal<string?> ambient, byte[] payload) : PipeReader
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
            ambient.Value = "mutated-by-reader";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            if (!served)
            {
                served = true;
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class BufferedAdvanceMutatingPipeReader(AsyncLocal<string?> ambient, byte[] chunk1, byte[] chunk2) : PipeReader
    {
        private int step;

        public int AdvanceCalledCount { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            step++;
            if (step == 1)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(chunk1), isCanceled: false, isCompleted: false));
            }

            if (step == 2)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(chunk2), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed)
            => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            AdvanceCalledCount++;
            ambient.Value = "mutated-by-advance";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class InlineHandoffContextPipeReader(
        AsyncLocal<string?> ambient,
        byte[] chunk1,
        byte[] chunk2,
        byte[] chunk3,
        CancellationToken testCt,
        bool suppressFlowInCallback = false) : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int step;
        private readonly byte[] combined12 = [.. chunk1, .. chunk2];
        private readonly byte[] combined123 = [.. chunk1, .. chunk2, .. chunk3];

        public string? ObservedThirdReadAmbient { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int current = Interlocked.Increment(ref step);
            if (current == 1)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            if (current == 2)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            ObservedThirdReadAmbient = ambient.Value;
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(combined123), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => step == 1 ? ValueTaskSourceStatus.Pending : core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (step == 1)
            {
                core.SetResult(new ReadResult(new ReadOnlySequence<byte>(chunk1), isCanceled: false, isCompleted: false));
                if (suppressFlowInCallback)
                {
                    if (!ExecutionContext.IsFlowSuppressed())
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            continuation(state);
                        }
                    }
                    else
                    {
                        continuation(state);
                    }
                }
                else if (ExecutionContext.Capture() is { } captured)
                {
                    ExecutionContext.Run(captured, static tuple =>
                    {
                        var (ambientLocal, cont, st) = ((AsyncLocal<string?>, Action<object?>, object?))tuple!;
                        ambientLocal.Value = "refill-context";
                        cont(st);
                    }, (ambient, continuation, state));
                }
                else
                {
                    continuation(state);
                }

                return;
            }

            core.OnCompleted(continuation, state, token, flags);
            if (!ExecutionContext.IsFlowSuppressed())
            {
                using (ExecutionContext.SuppressFlow())
                {
                    _ = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(combined12), isCanceled: false, isCompleted: false)), testCt);
                }
            }
            else
            {
                _ = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(combined12), isCanceled: false, isCompleted: false)), testCt);
            }
        }
    }

    private sealed class MutatingDisposePipeReader(AsyncLocal<string?> ambient, byte[] payload) : PipeReader
    {
        public bool MutatedOnDispose { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: false));
        }

        public override void AdvanceTo(SequencePosition consumed) => Mutate("advance");
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => Mutate("advance");
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => Mutate("complete");

        private void Mutate(string stage)
        {
            MutatedOnDispose = true;
            ambient.Value = $"mutated-{stage}";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        }
    }

    private sealed class ThrowingAdvancePipeReader(PipeReader inner) : PipeReader
    {
        public bool ThrowOnAdvance { get; set; }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public override void AdvanceTo(SequencePosition consumed)
        {
            if (ThrowOnAdvance) throw new InvalidOperationException("advance-failure");
            inner.AdvanceTo(consumed);
        }

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (ThrowOnAdvance) throw new InvalidOperationException("advance-failure");
            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
    }

    private sealed class CancelDuringSyncReadPipeReader(CancellationTokenSource cts, byte[] payload) : PipeReader
    {
        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class AmbientMutatingMemoryManager(AsyncLocal<string?> ambient, byte[] data) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan()
        {
            ambient.Value = "mutated-by-memory-manager";
            return data;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class MemoryManagerPipeReader(ReadOnlyMemory<byte> memory) : PipeReader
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
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(memory), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }


    private sealed class SyncThrowCompletePipeReader(byte[] payload) : PipeReader
    {
        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask CompleteAsync(Exception? exception = null)
            => throw new InvalidOperationException("sync-complete-failure");
    }


    private sealed class CompletedDisposeAndSuppressFlowCallbackPipeReader(
        AsyncLocal<string?> ambient,
        byte[] payload)
        : PipeReader, IValueTaskSource, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> readCore;
        private bool delivered;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (delivered)
            {
                return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
            }

            readCore.Reset();
            return new ValueTask<ReadResult>(this, readCore.Version);
        }

        public void Deliver()
        {
            delivered = true;
            readCore.SetResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask CompleteAsync(Exception? exception = null) => new(this, 0);

        void IValueTaskSource.GetResult(short token) => Mutate("complete-get-result");
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => ValueTaskSourceStatus.Succeeded;
        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => continuation(state);

        ReadResult IValueTaskSource<ReadResult>.GetResult(short token)
        {
            Mutate("read-get-result");
            return readCore.GetResult(token);
        }

        ValueTaskSourceStatus IValueTaskSource<ReadResult>.GetStatus(short token) => readCore.GetStatus(token);
        void IValueTaskSource<ReadResult>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => readCore.OnCompleted(continuation, state, token, flags);

        private void Mutate(string stage)
        {
            ambient.Value = $"mutated-{stage}";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_PendingCompleteAsync_IsolatesGetStatusContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertPendingCompleteIsolatedAsync(
            ambient,
            "a,b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            disposeBeforeMoveNext: false,
            ct);

        await AssertPendingCompleteIsolatedAsync(
            ambient,
            "ALICE\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            disposeBeforeMoveNext: false,
            ct);

        await AssertPendingCompleteIsolatedAsync(
            ambient,
            "ALICE\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            disposeBeforeMoveNext: true,
            ct);

        // Also verify direct CsvPipeSequenceReader.DisposeAsync() isolates caller context on pending CompleteAsync.
        var directPriorSync = SynchronizationContext.Current;
        var directOrigSync = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(directOrigSync);
        try
        {
            ambient.Value = "caller-pending-seq-dispose";
            var seqPipe = new PendingCompleteMutatingPipeReader(ambient, "a,b\n"u8.ToArray());
            var seqReader = Csv.CreatePipeSequenceReader(seqPipe);
            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            ValueTask pendingSeqDispose = seqReader.DisposeAsync();
            Assert.False(pendingSeqDispose.IsCompleted);
            Assert.Equal("caller-pending-seq-dispose", ambient.Value);
            Assert.Same(directOrigSync, SynchronizationContext.Current);

            seqPipe.TriggerComplete();
            await pendingSeqDispose.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("caller-pending-seq-dispose", ambient.Value);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(directPriorSync);
        }

        static async Task AssertPendingCompleteIsolatedAsync<T>(
            AsyncLocal<string?> ambientLocal,
            byte[] payload,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            bool disposeBeforeMoveNext,
            CancellationToken token)
        {
            var priorSync = SynchronizationContext.Current;
            var origSync = new SynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(origSync);
            try
            {
                ambientLocal.Value = "caller-pending-dispose";
                var pipeReader = new PendingCompleteMutatingPipeReader(ambientLocal, payload);

                if (disposeBeforeMoveNext)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var enumerator = createEnumerator(pipeReader, cts.Token);
                    await cts.CancelAsync();
                    ValueTask<bool> canceledMove = enumerator.MoveNextAsync();
                    if (enumerator is IAsyncEnumerator<FixedWidthPipeRow>)
                    {
                        Assert.False(canceledMove.IsCompleted);
                        Assert.Equal("caller-pending-dispose", ambientLocal.Value);
                        Assert.Same(origSync, SynchronizationContext.Current);
                        pipeReader.TriggerComplete();
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                            await canceledMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                        Assert.Equal("caller-pending-dispose", ambientLocal.Value);
                        await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    }
                    else
                    {
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                            await canceledMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                        ValueTask pendingDispose = enumerator.DisposeAsync();
                        Assert.False(pendingDispose.IsCompleted);
                        Assert.Equal("caller-pending-dispose", ambientLocal.Value);
                        Assert.Same(origSync, SynchronizationContext.Current);
                        pipeReader.TriggerComplete();
                        await pendingDispose.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    }
                }
                else
                {
                    var enumerator = createEnumerator(pipeReader, token);
                    try
                    {
                        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                    }
                    finally
                    {
                        ValueTask pendingDispose = enumerator.DisposeAsync();
                        Assert.False(pendingDispose.IsCompleted);
                        Assert.Equal("caller-pending-dispose", ambientLocal.Value);
                        Assert.Same(origSync, SynchronizationContext.Current);
                        pipeReader.TriggerComplete();
                        await pendingDispose.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    }
                }

                Assert.Equal("caller-pending-dispose", ambientLocal.Value);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_ThrowingAdvanceToOnDispose_StillCompletesPipeReader()
    {
        var ct = TestContext.Current.CancellationToken;

        var csvPipe = new ThrowingAdvanceOnDisposePipeReader("a,b\n1,2\n"u8.ToArray());
        var csvReader = Csv.CreatePipeSequenceReader(csvPipe);
        Assert.True(await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        csvPipe.ThrowOnAdvanceTo = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await csvReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(1, csvPipe.CompleteCalls);

        var fwPipe = new ThrowingAdvanceOnDisposePipeReader("ROW1\nROW2\n"u8.ToArray());
        var fwEnum = FixedWidth.ReadFromPipeReaderAsync(fwPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        fwPipe.ThrowOnAdvanceTo = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fwEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(1, fwPipe.CompleteCalls);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DisposedFreshEnumerator_DoesNotStartReading()
    {
        var ct = TestContext.Current.CancellationToken;

        var csvPipe = new Pipe();
        await csvPipe.Writer.WriteAsync("a\n"u8.ToArray(), ct);
        await csvPipe.Writer.CompleteAsync();
        var csvEnum = Csv.ReadFromPipeReaderAsync(csvPipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct);
        await csvEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        var fwPipe = new Pipe();
        await fwPipe.Writer.WriteAsync("A\n"u8.ToArray(), ct);
        await fwPipe.Writer.CompleteAsync();
        var fwEnum = FixedWidth.ReadFromPipeReaderAsync(fwPipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct);
        await fwEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(await fwEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }


    private sealed class ThrowingAdvanceOnDisposePipeReader(byte[] payload) : PipeReader
    {
        private bool served;
        private int completeCalls;

        public bool ThrowOnAdvanceTo { get; set; }
        public int CompleteCalls => Volatile.Read(ref completeCalls);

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
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: false));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (ThrowOnAdvanceTo)
            {
                throw new InvalidOperationException("AdvanceTo failed");
            }
        }

        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null) => Interlocked.Increment(ref completeCalls);

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Interlocked.Increment(ref completeCalls);
            return default;
        }
    }

    private sealed class PendingCompleteMutatingPipeReader(
        AsyncLocal<string?> ambient,
        byte[] payload)
        : PipeReader, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> completeCore;
        private bool readServed;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!readServed)
            {
                readServed = true;
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            completeCore.Reset();
            return new ValueTask(this, completeCore.Version);
        }

        public void TriggerComplete() => completeCore.SetResult(true);

        void IValueTaskSource.GetResult(short token)
        {
            Mutate("pending-complete-get-result");
            completeCore.GetResult(token);
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
        {
            Mutate("pending-complete-get-status");
            return completeCore.GetStatus(token);
        }

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => completeCore.OnCompleted(continuation, state, token, flags);

        private void Mutate(string stage)
        {
            ambient.Value = $"mutated-{stage}";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_ThrowingSynchronizationContextPostOnInlineScheduler_DoesNotDoubleComplete()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertSingleCompletionFailureAsync(
            "a,b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertSingleCompletionFailureAsync(
            "ALICE\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertSingleCompletionFailureAsync(
            "{\"id\":1}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        static async Task AssertSingleCompletionFailureAsync<T>(
            byte[] rowBytes,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            CancellationToken token)
        {
            var pipe = new Pipe(new PipeOptions(readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline));
            await using var enumerator = createEnumerator(pipe.Reader, token);

            var priorSync = SynchronizationContext.Current;
            Task<bool> pendingMoveTask;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new ThrowingPostSyncContext());
                pendingMoveTask = AwaitMoveNextAsync(enumerator);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }

            Assert.False(pendingMoveTask.IsCompleted);
            FlushResult flushResult = await pipe.Writer.WriteAsync(rowBytes, token);
            Assert.False(flushResult.IsCanceled);
            Assert.True(await pendingMoveTask.WaitAsync(TimeSpan.FromSeconds(5), token));

            await pipe.Writer.CompleteAsync();
        }

        static async Task<bool> AwaitMoveNextAsync<T>(IAsyncEnumerator<T> enumerator)
            => await enumerator.MoveNextAsync();
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task JsonlPipeReader_CancellationRequestedDuringRead_ThrowsOnSyncAndSuspendedReads()
    {
        var ct = TestContext.Current.CancellationToken;

        // Synchronous read cancels token inside ReadAsync before returning valid line.
        using (var syncCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var syncPipe = new CancelDuringReadJsonlPipeReader(syncCts, suspendFirstRead: false);
            await using var enumerator = Jsonl.ReadLinesAsync(syncPipe, cancellationToken: syncCts.Token).GetAsyncEnumerator(syncCts.Token);
            ValueTask<bool> moveTask = enumerator.MoveNextAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await moveTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // Suspended read cancels token before completing ReadResult.
        using (var asyncCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var asyncPipe = new CancelDuringReadJsonlPipeReader(asyncCts, suspendFirstRead: true);
            await using var enumerator = Jsonl.ReadLinesAsync(asyncPipe, cancellationToken: asyncCts.Token).GetAsyncEnumerator(asyncCts.Token);
            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            Assert.False(pendingMove.IsCompleted);

            asyncCts.Cancel();
            asyncPipe.CompleteFirstRead();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    private sealed class ThrowingPostSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => throw new InvalidOperationException("sync-post-failed");
    }

    private sealed class CancelDuringReadJsonlPipeReader(
        CancellationTokenSource ctsToCancel,
        bool suspendFirstRead)
        : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private readonly byte[] line = "{}\n"u8.ToArray();

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!suspendFirstRead)
            {
                ctsToCancel.Cancel();
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(line), isCanceled: false, isCompleted: true));
            }

            core.Reset();
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public void CompleteFirstRead()
            => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(line), isCanceled: false, isCompleted: true));

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(continuation, state, token, flags);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SecondReadOnCompletedThrows_FaultsMoveNextAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertSecondReadFailureFaultsAsync(
            "a,"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertSecondReadFailureFaultsAsync(
            "AB"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertSecondReadFailureFaultsAsync(
            "{\"k\":"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        static async Task AssertSecondReadFailureFaultsAsync<T>(
            byte[] partialFirstChunk,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            CancellationToken token)
        {
            var pipe = new SecondReadOnCompletedThrowsPipeReader(partialFirstChunk);
            await using var enumerator = createEnumerator(pipe, token);
            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            Assert.False(pendingMove.IsCompleted);

            pipe.DeliverFirstRead();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-failed", ex.Message);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_OnCompletedDispatchesThenThrows_FaultsWithoutDoubleComplete()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertDispatchThenThrowAsync(
            "a,"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertDispatchThenThrowAsync(
            "AB"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertDispatchThenThrowAsync(
            "{\"k\":"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertQueuedThenThrowAsync(
            "a,b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            completesPipeOnDispose: true,
            ct);

        await AssertQueuedThenThrowAsync(
            "AB\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            completesPipeOnDispose: true,
            ct);

        await AssertQueuedThenThrowAsync(
            "{\"k\":1}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            completesPipeOnDispose: false,
            ct);

        static async Task AssertDispatchThenThrowAsync<T>(
            byte[] partialFirstChunk,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            CancellationToken token)
        {
            using var pipe = new DispatchThenThrowOnCompletedPipeReader(partialFirstChunk);
            await using var enumerator = createEnumerator(pipe, token);
            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            Assert.False(pendingMove.IsCompleted);

            pipe.AllowCallbackExit();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-after-dispatch", ex.Message);

            await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        static async Task AssertQueuedThenThrowAsync<T>(
            byte[] completeChunk,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            bool completesPipeOnDispose,
            CancellationToken token)
        {
            using var pipe = new QueuedThenThrowOnCompletedPipeReader(completeChunk);
            var enumerator = createEnumerator(pipe, token);
            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-after-queue", ex.Message);

            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            int getResultBeforeRelease = pipe.GetResultCalls;

            pipe.ReleaseQueuedCallback();
            await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (completesPipeOnDispose)
            {
                Assert.Equal(getResultBeforeRelease, pipe.GetResultCalls);
                Assert.Equal(0, pipe.AdvanceCalls);
            }
            else
            {
                Assert.Equal(getResultBeforeRelease + 1, pipe.GetResultCalls);
                Assert.Equal(1, pipe.AdvanceCalls);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SyncContextPostDispatchesThenThrows_InvokesContinuationOnce()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertInvokedOnceAsync(
            "a,b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertInvokedOnceAsync(
            "ALICE\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertInvokedOnceAsync(
            "{\"id\":1}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        static async Task AssertInvokedOnceAsync<T>(
            byte[] rowBytes,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            CancellationToken token)
        {
            var pipe = new Pipe(new PipeOptions(readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline));
            await using var enumerator = createEnumerator(pipe.Reader, token);

            int continuationsRun = 0;
            var priorSync = SynchronizationContext.Current;
            Task<bool> pendingMoveTask;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatchThenThrowSyncContext());
                pendingMoveTask = AwaitMoveNextAndCountAsync(enumerator, () => Interlocked.Increment(ref continuationsRun));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }

            Assert.False(pendingMoveTask.IsCompleted);
            FlushResult flushResult = await pipe.Writer.WriteAsync(rowBytes, token);
            Assert.False(flushResult.IsCanceled);
            Assert.True(await pendingMoveTask.WaitAsync(TimeSpan.FromSeconds(5), token));

            // Allow a brief turn so any duplicate queued fallback would be observed if present.
            await Task.Delay(50, token);
            Assert.Equal(1, Volatile.Read(ref continuationsRun));

            await pipe.Writer.CompleteAsync();
        }

        static async Task<bool> AwaitMoveNextAndCountAsync<T>(IAsyncEnumerator<T> enumerator, Action onResumed)
        {
            bool result = await enumerator.MoveNextAsync();
            onResumed();
            return result;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvAndFixedWidthPipeReaders_CancelTokenDuringSuccessfulRead_ThrowsCancellation()
    {
        var ct = TestContext.Current.CancellationToken;

        using (var csvCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var csvPipe = new CancelDuringSuccessfulReadPipeReader("a,b\n"u8.ToArray(), csvCts, isCompleted: true);
            await using var csvEnum = Csv.ReadFromPipeReaderAsync(csvPipe, cancellationToken: csvCts.Token).GetAsyncEnumerator(csvCts.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        using var fwCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fwPipe = new CancelDuringSuccessfulReadPipeReader("Na"u8.ToArray(), fwCts, isCompleted: true);
        var builder = FixedWidth.Read<CancelReadRecord>()
            .WithRecordLength(4)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in builder.FromPipeReaderAsync(fwPipe, fwCts.Token).WithCancellation(fwCts.Token))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_CanceledScanAfterSkip_RetryDoesNotReplaySkippedRow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pipe = new TwoReadCancelSecondPipeReader("skip\n"u8.ToArray(), "data\n"u8.ToArray(), cancelCts);
        var options = new FixedWidthReadOptions { SkipRows = 1, TrackSourceLineNumbers = true };

        await using var reader = new FixedWidthPipeSequenceReader(pipe, options);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.MoveNextAsync(cancelCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("data", reader.Current.ToOwnedRow().ToDecodedString());
        Assert.Equal(2, reader.Current.SourceLineNumber);
        Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_OnCompletedThrowsWhileSecondReadPending_DrainsPendingReadSoRetrySucceeds()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertDrainedAndRetriedAsync(
            "a,"u8.ToArray(),
            "b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => Assert.Equal("b", row[1].ToString()),
            ct);

        await AssertDrainedAndRetriedAsync(
            "AL"u8.ToArray(),
            "ICE\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => Assert.Equal("ALICE", row.ToDecodedString()),
            ct);

        await AssertDrainedAndRetriedAsync(
            "{\"k\":"u8.ToArray(),
            "1}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            line => Assert.Equal("{\"k\":1}", line.ToString()),
            ct);

        static async Task AssertDrainedAndRetriedAsync<T>(
            byte[] partialFirstChunk,
            byte[] secondCompleteChunk,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            Action<T> assertRow,
            CancellationToken token)
        {
            using var pipe = new DrainOnAbortSecondReadPipeReader(partialFirstChunk, secondCompleteChunk);
            await using var enumerator = createEnumerator(pipe, token);

            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            Assert.False(pendingMove.IsCompleted);
            pipe.AllowSecondReadReturn();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-after-second-read", ex.Message);
            Assert.Equal(1, pipe.CancelPendingReadCalls);

            await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);

            // Retrying MoveNextAsync must NOT throw "Reading is already in progress".
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            assertRow(enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_OnCompletedAbortsAfterParsingRow_RetryPreservesFirstRow()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertFirstRowPreservedAsync(
            "row1,a\nrow2,b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => row[0].ToString(),
            "row1",
            "row2",
            ct);

        await AssertFirstRowPreservedAsync(
            "ROW1\nROW2\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => row.ToDecodedString(),
            "ROW1",
            "ROW2",
            ct);

        await AssertFirstRowPreservedAsync(
            "{\"id\":1}\n{\"id\":2}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            line => line.ToString(),
            "{\"id\":1}",
            "{\"id\":2}",
            ct);

        static async Task AssertFirstRowPreservedAsync<T>(
            byte[] twoRows,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            Func<T, string> formatRow,
            string expectedFirst,
            string expectedSecond,
            CancellationToken token)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                using var pipe = new AbortDuringParsePipeReader(twoRows, spinIterationsBeforeThrow: attempt * 100);
                await using var enumerator = createEnumerator(pipe, token);

                bool firstResult;
                try
                {
                    firstResult = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                }
                catch (InvalidOperationException ex) when (ex.Message == "oncompleted-after-getresult")
                {
                    await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);
                    firstResult = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                }

                await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);

                Assert.True(firstResult);
                Assert.Equal(expectedFirst, formatRow(enumerator.Current));
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.Equal(expectedSecond, formatRow(enumerator.Current));
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_AbortDrainOnCompletedDispatchesThenThrows_CompletesOnceWithoutUnhandledFault()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertDrainThrowHandledAsync(
            "a,"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertDrainThrowHandledAsync(
            "AB"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertDrainThrowHandledAsync(
            "{\"k\":"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        static async Task AssertDrainThrowHandledAsync<T>(
            byte[] partialFirstChunk,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            CancellationToken token)
        {
            using var pipe = new DrainOnCompletedThrowsPipeReader(partialFirstChunk);
            await using var enumerator = createEnumerator(pipe, token);

            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            Assert.False(pendingMove.IsCompleted);
            pipe.AllowSecondReadReturn();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-after-second-read", ex.Message);

            await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);
            await pipe.DrainCallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvPipeReader_OnCompletedAbortsWhileParsingBatchRow_RetryPreservesRowOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var sb = new StringBuilder();
        var expected = new List<string>(64);
        for (int i = 1; i <= 64; i++)
        {
            string key = $"row{i}";
            expected.Add(key);
            sb.Append(key).Append(',').Append(i).Append('\n');
        }

        byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
        for (int attempt = 0; attempt < 25; attempt++)
        {
            using var pipe = new SpinAbortDuringParsePipeReader(payload, spinIterationsBeforeThrow: attempt * 50);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);

            var actual = new List<string>(64);
            bool firstResult;
            try
            {
                firstResult = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            catch (InvalidOperationException ex) when (ex.Message == "oncompleted-after-getresult")
            {
                await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
                firstResult = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(firstResult);
            actual.Add(enumerator.Current[0].ToString());

            while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct))
            {
                actual.Add(enumerator.Current[0].ToString());
            }

            Assert.Equal(expected, actual);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_QueuedOnCompletedThrowsWithRealPipeWrapper_DrainsAndAllowsRetry()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertRealPipeQueuedThrowDrainsAsync(
            "a,b\nc,d\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["a", "c"],
            row => row[0].ToString(),
            ct);

        await AssertRealPipeQueuedThrowDrainsAsync(
            "ROW1\nROW2\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["ROW1", "ROW2"],
            row => row.ToDecodedString(),
            ct);

        await AssertRealPipeQueuedThrowDrainsAsync(
            "{\"k\":1}\n{\"k\":2}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["{\"k\":1}", "{\"k\":2}"],
            line => line.ToString(),
            ct);

        static async Task AssertRealPipeQueuedThrowDrainsAsync<T>(
            byte[] payload,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            string[] expectedRows,
            Func<T, string> formatRow,
            CancellationToken token)
        {
            // Case 1: Real Pipe read completed in-flight while OnCompleted throws after queueing.
            using (var completedPipe = new QueuedThrowOverRealPipeReader(payload, completeBeforeThrow: true))
            {
                await using var enumerator = createEnumerator(completedPipe, token);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.Equal("oncompleted-over-real-pipe", ex.Message);

                completedPipe.ReleaseQueuedCallback();
                await completedPipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);

                var actual = new List<string>();
                while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token))
                {
                    actual.Add(formatRow(enumerator.Current));
                }

                Assert.Equal(expectedRows, actual);
                await completedPipe.WriteTask.WaitAsync(TimeSpan.FromSeconds(5), token);
            }

            // Case 2: Real Pipe read is still pending when OnCompleted throws; CancelPendingRead + drain leaves pipe usable for retry.
            using var pendingPipe = new QueuedThrowOverRealPipeReader(payload, completeBeforeThrow: false);
            await using var pendingEnumerator = createEnumerator(pendingPipe, token);
            var pendingEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pendingEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-over-real-pipe", pendingEx.Message);

            await pendingPipe.WritePayloadAndCompleteAsync(token);

            var pendingActual = new List<string>();
            while (await pendingEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token))
            {
                pendingActual.Add(formatRow(pendingEnumerator.Current));
            }

            Assert.Equal(expectedRows, pendingActual);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DelayedDeliveryWrappedRealPipeThrowsAfterQueueing_DrainsAndAllowsRetry()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertDelayedDeliveryRealPipeDrainsAsync(
            "a,b\nc,d\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["a", "c"],
            row => row[0].ToString(),
            ct);

        await AssertDelayedDeliveryRealPipeDrainsAsync(
            "ROW1\nROW2\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["ROW1", "ROW2"],
            row => row.ToDecodedString(),
            ct);

        await AssertDelayedDeliveryRealPipeDrainsAsync(
            "{\"k\":1}\n{\"k\":2}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["{\"k\":1}", "{\"k\":2}"],
            line => line.ToString(),
            ct);

        static async Task AssertDelayedDeliveryRealPipeDrainsAsync<T>(
            byte[] payload,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            string[] expectedRows,
            Func<T, string> formatRow,
            CancellationToken token)
        {
            using var pipe = new DelayedDeliveryRealPipeReader(payload);
            await using var enumerator = createEnumerator(pipe, token);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-delayed-delivery", ex.Message);

            // Release delayed completion AFTER MoveNextAsync already faulted and observe the callback drain.
            await pipe.DeliverDelayedReadAsync(token);

            var actual = new List<string>();
            while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token))
            {
                actual.Add(formatRow(enumerator.Current));
            }

            Assert.Equal(expectedRows, actual);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task JsonlPipeReader_MaterializationThrowsOce_RetryPreservesLineOneAndStripsBom()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] seg1Bytes = [0xEF, 0xBB];
        byte[] seg2Bytes = [0xBF, .. "{\"id\":1}\n{\"id\":2}\n"u8];

        using var throwingManager = new ThrowOceOnceOnGetSpanMemoryManager(seg2Bytes, throwOnCall: 4, ct);
        var seg1 = new RetryTestSegment(seg1Bytes, 0);
        var seg2 = seg1.Append(throwingManager.Memory);
        var seq = new ReadOnlySequence<byte>(seg1, 0, seg2, seg2Bytes.Length);
        var pipe = new SingleSequenceReplayPipeReader(seq);

        await using var enumerator = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Retrying after copy interruption must still emit line 1 with BOM stripped as LineNumber 1.
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("{\"id\":1}", enumerator.Current.ToString());
        Assert.Equal(1, enumerator.Current.LineNumber);

        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("{\"id\":2}", enumerator.Current.ToString());
        Assert.Equal(2, enumerator.Current.LineNumber);

        Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_CancelPendingReadThrowsAfterCanceling_StillDrainsForReuse()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pipe = new CancelThrowsAfterSignalingRealPipeReader();

        await using (var faulted = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await faulted.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("oncompleted-failed", ex.Message);
        }

        await pipe.WaitForDrainedAsync(ct);
        await pipe.WriteAndCompleteAsync("{\"ok\":true}\n"u8.ToArray(), ct);

        var lines = new List<string>();
        await foreach (var line in Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).WithCancellation(ct))
        {
            lines.Add(line.ToString());
        }

        Assert.Equal(["{\"ok\":true}"], lines);
    }

    private sealed class ThrowOceOnceOnGetSpanMemoryManager(byte[] data, int throwOnCall, CancellationToken token)
        : MemoryManager<byte>
    {
        private int calls;

        public override Span<byte> GetSpan()
        {
            if (Interlocked.Increment(ref calls) == throwOnCall)
            {
                throw new OperationCanceledException(token);
            }

            return data;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class RetryTestSegment : ReadOnlySequenceSegment<byte>
    {
        public RetryTestSegment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public RetryTestSegment Append(ReadOnlyMemory<byte> nextMemory)
        {
            var next = new RetryTestSegment(nextMemory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    private sealed class SingleSequenceReplayPipeReader(ReadOnlySequence<byte> sequence) : PipeReader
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

    private sealed class CancelThrowsAfterSignalingRealPipeReader
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly Pipe innerPipe = new();
        private readonly TaskCompletionSource firstDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int firstRead = 1;
        private int awaitingFirstAdvance;
        private bool disposed;

        public Task WaitForDrainedAsync(CancellationToken token)
            => firstDrained.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        public async Task WriteAndCompleteAsync(byte[] payload, CancellationToken token)
        {
            await innerPipe.Writer.WriteAsync(payload, token);
            await innerPipe.Writer.CompleteAsync();
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            firstDrained.TrySetCanceled();
            innerPipe.Writer.Complete();
            innerPipe.Reader.Complete();
        }

        public override bool TryRead(out ReadResult result) => innerPipe.Reader.TryRead(out result);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref firstRead, 0) == 1)
            {
                core.Reset();
                ValueTask<ReadResult> innerRead = innerPipe.Reader.ReadAsync(cancellationToken);
                _ = ForwardInnerReadAsync(innerRead);
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return innerPipe.Reader.ReadAsync(cancellationToken);
        }

        private async Task ForwardInnerReadAsync(ValueTask<ReadResult> innerRead)
        {
            try
            {
                ReadResult result = await innerRead.ConfigureAwait(false);
                core.SetResult(result);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                core.SetException(ex);
            }
        }

        public override void AdvanceTo(SequencePosition consumed)
        {
            innerPipe.Reader.AdvanceTo(consumed);
            if (Interlocked.CompareExchange(ref awaitingFirstAdvance, 0, 1) == 1)
            {
                firstDrained.TrySetResult();
            }
        }

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            innerPipe.Reader.AdvanceTo(consumed, examined);
            if (Interlocked.CompareExchange(ref awaitingFirstAdvance, 0, 1) == 1)
            {
                firstDrained.TrySetResult();
            }
        }

        public override void CancelPendingRead()
        {
            innerPipe.Reader.CancelPendingRead();
            throw new InvalidOperationException("cancel-failed");
        }

        public override void Complete(Exception? exception = null) => innerPipe.Reader.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => innerPipe.Reader.CompleteAsync(exception);

        public ReadResult GetResult(short token)
        {
            Volatile.Write(ref awaitingFirstAdvance, 1);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            throw new InvalidOperationException("oncompleted-failed");
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task JsonlPipeReader_DelayedReadAfterEnumeratorDispose_StillDrainsOpenPipeReader()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pipe = new DelayedDeliveryRealPipeReader("{\"k\":1}\n{\"k\":2}\n"u8.ToArray());

        var faultedEnumerator = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await faultedEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("oncompleted-delayed-delivery", ex.Message);

        // JSONL leaves the caller-owned PipeReader open on disposal; the delayed callback must still drain it.
        await faultedEnumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        await pipe.DeliverDelayedReadAsync(ct);

        var actual = new List<string>();
        await foreach (var line in Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).WithCancellation(ct))
        {
            actual.Add(line.ToString());
        }

        Assert.Equal(["{\"k\":1}", "{\"k\":2}"], actual);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task JsonlPipeReader_ConcurrentDisposeAndDelayedDelivery_NeverLosesWakeup()
    {
        var ct = TestContext.Current.CancellationToken;

        for (int iteration = 0; iteration < 64; iteration++)
        {
            using var pipe = new DelayedDeliveryRealPipeReader("{\"k\":1}\n"u8.ToArray());

            var faultedEnumerator = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await faultedEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("oncompleted-delayed-delivery", ex.Message);

            using var startGate = new ManualResetEventSlim(false);
            Task disposeTask = Task.Run(async () =>
            {
                startGate.Wait(TimeSpan.FromSeconds(5), ct);
                await faultedEnumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }, ct);
            Task deliverTask = Task.Run(async () =>
            {
                startGate.Wait(TimeSpan.FromSeconds(5), ct);
                await pipe.DeliverDelayedReadAsync(ct);
            }, ct);

            startGate.Set();
            await Task.WhenAll(disposeTask, deliverTask).WaitAsync(TimeSpan.FromSeconds(5), ct);

            var actual = new List<string>();
            await foreach (var line in Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).WithCancellation(ct))
            {
                actual.Add(line.ToString());
            }

            Assert.Equal(["{\"k\":1}"], actual);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SecondReadAbortDrainOnCompletedThrowsWithDelayedDelivery_DrainsAndAllowsRetry()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertSecondReadDelayedDrainAsync(
            "a,"u8.ToArray(),
            "b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => Assert.Equal("b", row[1].ToString()),
            ct);

        await AssertSecondReadDelayedDrainAsync(
            "AL"u8.ToArray(),
            "ICE\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => Assert.Equal("ALICE", row.ToDecodedString()),
            ct);

        await AssertSecondReadDelayedDrainAsync(
            "{\"k\":"u8.ToArray(),
            "1}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            line => Assert.Equal("{\"k\":1}", line.ToString()),
            ct);

        static async Task AssertSecondReadDelayedDrainAsync<T>(
            byte[] partialFirstChunk,
            byte[] remainingChunk,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            Action<T> assertRow,
            CancellationToken token)
        {
            using var pipe = new DelayedSecondReadDrainRealPipeReader(partialFirstChunk, remainingChunk);
            await using var enumerator = createEnumerator(pipe, token);

            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            Assert.False(pendingMove.IsCompleted);
            pipe.AllowSecondReadReturn();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-after-second-read", ex.Message);

            await pipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), token);
            await pipe.DeliverDelayedSecondReadAsync(token);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            assertRow(enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_OnCompletedThrowsBeforeRegistering_DrainsWhenCompletedForRetryAndJsonlReopen()
    {
        var ct = TestContext.Current.CancellationToken;

        // Case A: One-shot throw before registering on OnCompleted (JSONL disposed before delivery, then reopened).
        using (var jsonlPipe = new ThrowBeforeRegisterRealPipeReader("{\"k\":1}\n{\"k\":2}\n"u8.ToArray(), throwOnlyFirstRegistration: true))
        {
            var faulted = Jsonl.ReadLinesAsync(jsonlPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await faulted.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("oncompleted-before-register", ex.Message);

            await faulted.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await jsonlPipe.DeliverDelayedReadAsync(ct);

            var reopenedActual = new List<string>();
            await foreach (var line in Jsonl.ReadLinesAsync(jsonlPipe, cancellationToken: ct).WithCancellation(ct))
            {
                reopenedActual.Add(line.ToString());
            }

            Assert.Equal(["{\"k\":1}", "{\"k\":2}"], reopenedActual);
        }

        // Case B: Unconditional throw before registering on OnCompleted (retry after result arrives drains via abandoned awaiter).
        await AssertUnconditionalThrowBeforeRegisterRetryAsync(
            "a,b\nc,d\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["a", "c"],
            row => row[0].ToString(),
            ct);

        await AssertUnconditionalThrowBeforeRegisterRetryAsync(
            "ROW1\nROW2\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["ROW1", "ROW2"],
            row => row.ToDecodedString(),
            ct);

        await AssertUnconditionalThrowBeforeRegisterRetryAsync(
            "{\"k\":1}\n{\"k\":2}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ["{\"k\":1}", "{\"k\":2}"],
            line => line.ToString(),
            ct);

        static async Task AssertUnconditionalThrowBeforeRegisterRetryAsync<T>(
            byte[] payload,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            string[] expectedRows,
            Func<T, string> formatRow,
            CancellationToken token)
        {
            using var pipe = new ThrowBeforeRegisterRealPipeReader(payload, throwOnlyFirstRegistration: false);
            await using var enumerator = createEnumerator(pipe, token);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("oncompleted-before-register", ex.Message);

            await pipe.DeliverDelayedReadAsync(token);

            var actual = new List<string>();
            while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token))
            {
                actual.Add(formatRow(enumerator.Current));
            }

            Assert.Equal(expectedRows, actual);
        }
    }

    private sealed class DispatchThenThrowOnCompletedPipeReader(byte[] firstChunk)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private readonly ManualResetEventSlim secondReadEntered = new(false);
        private readonly ManualResetEventSlim allowCallbackExit = new(false);
        private int readCalls;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;

        public void AllowCallbackExit() => allowCallbackExit.Set();

        public void Dispose()
        {
            allowCallbackExit.Set();
            secondReadEntered.Dispose();
            allowCallbackExit.Dispose();
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref readCalls);
            if (call == 1)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            secondReadEntered.Set();
            allowCallbackExit.Wait(TimeSpan.FromSeconds(5), cancellationToken);
            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            CallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false)));
            if (!secondReadEntered.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for dispatched callback to enter second read.");
            }

            throw new InvalidOperationException("oncompleted-after-dispatch");
        }
    }

    private sealed class CancelReadRecord
    {
        public string? Name { get; set; }
    }

    private sealed class SpinAbortDuringParsePipeReader(byte[] payload, int spinIterationsBeforeThrow)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private ReadOnlyMemory<byte> unread = payload;
        private int getResultEntered;
        private bool served;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;

        public void Dispose() { }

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
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(unread), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            int consumedBytes = checked((int)new ReadOnlySequence<byte>(unread).Slice(0, consumed).Length);
            unread = unread[consumedBytes..];
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public ReadResult GetResult(short token)
        {
            Volatile.Write(ref getResultEntered, 1);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            CallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(unread), isCanceled: false, isCompleted: true)));
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref getResultEntered) != 0, 5000))
            {
                throw new TimeoutException("Timed out waiting for callback GetResult.");
            }

            if (spinIterationsBeforeThrow > 0)
            {
                Thread.SpinWait(spinIterationsBeforeThrow);
            }

            throw new InvalidOperationException("oncompleted-after-getresult");
        }
    }

    private sealed class QueuedThrowOverRealPipeReader(byte[] payload, bool completeBeforeThrow)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly Pipe innerPipe = new();
        private readonly ManualResetEventSlim releaseQueuedCallback = new(false);
        private readonly ManualResetEventSlim callbackQueued = new(false);
        private ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter innerAwaiter;
        private int throwingFirstRead = 1;
        private bool disposed;

        public Task WriteTask { get; private set; } = Task.CompletedTask;
        public Task CallbackTask { get; private set; } = Task.CompletedTask;

        public void ReleaseQueuedCallback() => releaseQueuedCallback.Set();

        public async Task WritePayloadAndCompleteAsync(CancellationToken token)
        {
            await innerPipe.Writer.WriteAsync(payload, token);
            await innerPipe.Writer.CompleteAsync();
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            releaseQueuedCallback.Set();
            callbackQueued.Set();
            releaseQueuedCallback.Dispose();
            callbackQueued.Dispose();
            innerPipe.Writer.Complete();
            innerPipe.Reader.Complete();
        }

        public override bool TryRead(out ReadResult result) => innerPipe.Reader.TryRead(out result);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref throwingFirstRead, 0) == 1)
            {
                innerAwaiter = innerPipe.Reader.ReadAsync(cancellationToken).ConfigureAwait(false).GetAwaiter();
                return new ValueTask<ReadResult>(this, token: 0);
            }

            return innerPipe.Reader.ReadAsync(cancellationToken);
        }

        public override void AdvanceTo(SequencePosition consumed) => innerPipe.Reader.AdvanceTo(consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => innerPipe.Reader.AdvanceTo(consumed, examined);
        public override void CancelPendingRead() => innerPipe.Reader.CancelPendingRead();
        public override void Complete(Exception? exception = null) => innerPipe.Reader.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => innerPipe.Reader.CompleteAsync(exception);

        public ReadResult GetResult(short token)
        {
            ReadResult result = innerAwaiter.GetResult();
            innerAwaiter = default;
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token)
            => innerAwaiter.IsCompleted ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (completeBeforeThrow)
            {
                innerAwaiter.OnCompleted(() =>
                {
                    CallbackTask = Task.Run(() =>
                    {
                        callbackQueued.Set();
                        releaseQueuedCallback.Wait(TimeSpan.FromSeconds(5));
                        continuation(state);
                    });
                });
                WriteTask = Task.Run(async () =>
                {
                    await innerPipe.Writer.WriteAsync(payload);
                    await innerPipe.Writer.CompleteAsync();
                });
                WriteTask.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                if (!callbackQueued.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Timed out waiting for queued callback.");
                }
            }
            else
            {
                innerAwaiter.OnCompleted(() => continuation(state));
            }

            throw new InvalidOperationException("oncompleted-over-real-pipe");
        }
    }

    private sealed class DelayedDeliveryRealPipeReader(byte[] payload)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly Pipe innerPipe = new();
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private ValueTask<ReadResult> pendingInnerRead;
        private int interceptFirstRead = 1;
        private bool disposed;

        public async Task DeliverDelayedReadAsync(CancellationToken token)
        {
            await innerPipe.Writer.WriteAsync(payload, token);
            await innerPipe.Writer.CompleteAsync();
            ReadResult innerResult = await pendingInnerRead.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            core.SetResult(innerResult);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            innerPipe.Writer.Complete();
            innerPipe.Reader.Complete();
        }

        public override bool TryRead(out ReadResult result) => innerPipe.Reader.TryRead(out result);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref interceptFirstRead, 0) == 1)
            {
                pendingInnerRead = innerPipe.Reader.ReadAsync(cancellationToken);
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return innerPipe.Reader.ReadAsync(cancellationToken);
        }

        public override void AdvanceTo(SequencePosition consumed) => innerPipe.Reader.AdvanceTo(consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => innerPipe.Reader.AdvanceTo(consumed, examined);
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => innerPipe.Reader.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => innerPipe.Reader.CompleteAsync(exception);
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            throw new InvalidOperationException("oncompleted-delayed-delivery");
        }
    }

    private sealed class DelayedSecondReadDrainRealPipeReader(byte[] firstChunk, byte[] remainingChunk)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly Pipe innerPipe = new();
        private readonly ManualResetEventSlim secondReadEntered = new(false);
        private readonly ManualResetEventSlim allowSecondReadReturn = new(false);
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private ValueTask<ReadResult> pendingInnerSecondRead;
        private int readCalls;
        private bool disposed;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;

        public void AllowSecondReadReturn() => allowSecondReadReturn.Set();

        public async Task DeliverDelayedSecondReadAsync(CancellationToken token)
        {
            byte[] combined = [.. firstChunk, .. remainingChunk];
            await innerPipe.Writer.WriteAsync(combined, token);
            await innerPipe.Writer.CompleteAsync();
            ReadResult innerResult = await pendingInnerSecondRead.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            core.SetResult(innerResult);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            allowSecondReadReturn.Set();
            secondReadEntered.Dispose();
            allowSecondReadReturn.Dispose();
            innerPipe.Writer.Complete();
            innerPipe.Reader.Complete();
        }

        public override bool TryRead(out ReadResult result) => innerPipe.Reader.TryRead(out result);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref readCalls);
            if (call == 1)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            if (call == 2)
            {
                pendingInnerSecondRead = innerPipe.Reader.ReadAsync(cancellationToken);
                core.Reset();
                secondReadEntered.Set();
                allowSecondReadReturn.Wait(TimeSpan.FromSeconds(5), cancellationToken);
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return innerPipe.Reader.ReadAsync(cancellationToken);
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (Volatile.Read(ref readCalls) >= 2)
            {
                innerPipe.Reader.AdvanceTo(consumed, examined);
            }
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => innerPipe.Reader.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => innerPipe.Reader.CompleteAsync(exception);
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            if (Volatile.Read(ref readCalls) == 1)
            {
                CallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false)));
                if (!secondReadEntered.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Timed out waiting for second pending read.");
                }

                throw new InvalidOperationException("oncompleted-after-second-read");
            }

            throw new InvalidOperationException("drain-oncompleted-delayed-failed");
        }
    }

    private sealed class ThrowBeforeRegisterRealPipeReader(byte[] payload, bool throwOnlyFirstRegistration)
        : PipeReader, IDisposable
    {
        private readonly Pipe innerPipe = new();
        private readonly bool throwOnlyFirstRegistration = throwOnlyFirstRegistration;
        private int registrationAttempts;
        private int interceptRead = 1;
        private int pendingDelivered;
        private bool disposed;

        public async Task DeliverDelayedReadAsync(CancellationToken token)
        {
            await innerPipe.Writer.WriteAsync(payload, token);
            await innerPipe.Writer.CompleteAsync();

            if (throwOnlyFirstRegistration)
            {
                SpinWait.SpinUntil(() => Volatile.Read(ref pendingDelivered) != 0, 5000);
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            innerPipe.Writer.Complete();
            innerPipe.Reader.Complete();
        }

        public override bool TryRead(out ReadResult result) => innerPipe.Reader.TryRead(out result);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref interceptRead, 0) == 1)
            {
                ValueTask<ReadResult> innerRead = innerPipe.Reader.ReadAsync(cancellationToken);
                return new ValueTask<ReadResult>(new InterceptingSource(this, innerRead), token: 0);
            }

            return innerPipe.Reader.ReadAsync(cancellationToken);
        }

        public override void AdvanceTo(SequencePosition consumed) => innerPipe.Reader.AdvanceTo(consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => innerPipe.Reader.AdvanceTo(consumed, examined);
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => innerPipe.Reader.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => innerPipe.Reader.CompleteAsync(exception);

        private sealed class InterceptingSource(ThrowBeforeRegisterRealPipeReader owner, ValueTask<ReadResult> innerRead)
            : IValueTaskSource<ReadResult>
        {
            private readonly ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter innerAwaiter =
                innerRead.ConfigureAwait(false).GetAwaiter();

            public ReadResult GetResult(short token)
            {
                ReadResult result = innerAwaiter.GetResult();
                Volatile.Write(ref owner.pendingDelivered, 1);
                return result;
            }

            public ValueTaskSourceStatus GetStatus(short token)
            {
                if (innerAwaiter.IsCompleted)
                {
                    Volatile.Write(ref owner.pendingDelivered, 1);
                    return ValueTaskSourceStatus.Succeeded;
                }

                return ValueTaskSourceStatus.Pending;
            }

            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            {
                int attempt = Interlocked.Increment(ref owner.registrationAttempts);
                if (attempt == 1 || !owner.throwOnlyFirstRegistration)
                {
                    throw new InvalidOperationException("oncompleted-before-register");
                }

                innerAwaiter.OnCompleted(() => continuation(state));
            }
        }
    }

    private sealed class DispatchThenThrowSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            d(state);
            throw new InvalidOperationException("sync-post-failed-after-dispatch");
        }
    }

    private sealed class QueuedThenThrowOnCompletedPipeReader(byte[] chunk)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private readonly ManualResetEventSlim callbackStarted = new(false);
        private readonly ManualResetEventSlim releaseCallback = new(false);
        private int getResultCalls;
        private int advanceCalls;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;
        public int GetResultCalls => Volatile.Read(ref getResultCalls);
        public int AdvanceCalls => Volatile.Read(ref advanceCalls);

        public void ReleaseQueuedCallback() => releaseCallback.Set();

        public void Dispose()
        {
            releaseCallback.Set();
            callbackStarted.Dispose();
            releaseCallback.Dispose();
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            core.Reset();
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public override void AdvanceTo(SequencePosition consumed) => Interlocked.Increment(ref advanceCalls);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => Interlocked.Increment(ref advanceCalls);
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public ReadResult GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            CallbackTask = Task.Run(() =>
            {
                callbackStarted.Set();
                releaseCallback.Wait(TimeSpan.FromSeconds(5));
                core.SetResult(new ReadResult(new ReadOnlySequence<byte>(chunk), isCanceled: false, isCompleted: true));
            });
            if (!callbackStarted.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for background callback scheduling.");
            }

            throw new InvalidOperationException("oncompleted-after-queue");
        }
    }

    private sealed class CancelDuringSuccessfulReadPipeReader(
        byte[] chunk,
        CancellationTokenSource ctsToCancel,
        bool isCompleted)
        : PipeReader
    {
        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ctsToCancel.Cancel();
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(chunk), isCanceled: false, isCompleted: isCompleted));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class SecondReadOnCompletedThrowsPipeReader(byte[] firstChunk)
        : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int readCalls;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref readCalls);
            core.Reset();
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public void DeliverFirstRead()
            => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false));

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (Volatile.Read(ref readCalls) >= 2)
            {
                throw new InvalidOperationException("oncompleted-failed");
            }

            core.OnCompleted(continuation, state, token, flags);
        }
    }

    private sealed class TwoReadCancelSecondPipeReader(
        byte[] firstChunk,
        byte[] secondChunk,
        CancellationTokenSource ctsToCancel) : PipeReader
    {
        private int stage;
        private ReadOnlyMemory<byte> unread;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stage++;
            if (stage == 1)
            {
                unread = firstChunk;
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(unread), isCanceled: false, isCompleted: false));
            }

            if (stage == 2)
            {
                unread = secondChunk;
                ctsToCancel.Cancel();
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(unread), isCanceled: false, isCompleted: false));
            }

            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(unread), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            int consumedBytes = checked((int)new ReadOnlySequence<byte>(unread).Slice(0, consumed).Length);
            unread = unread[consumedBytes..];
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class DrainOnAbortSecondReadPipeReader(byte[] firstChunk, byte[] finalChunk)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private readonly ManualResetEventSlim secondReadEntered = new(false);
        private readonly ManualResetEventSlim allowSecondReadReturn = new(false);
        private byte[] combinedBuffer = [];
        private int readCalls;
        private int readInProgress;
        private int cancelCalls;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;
        public int CancelPendingReadCalls => Volatile.Read(ref cancelCalls);

        public void AllowSecondReadReturn() => allowSecondReadReturn.Set();

        public void Dispose()
        {
            allowSecondReadReturn.Set();
            secondReadEntered.Dispose();
            allowSecondReadReturn.Dispose();
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref readInProgress, 1) != 0)
            {
                throw new InvalidOperationException("Reading is already in progress.");
            }

            int call = Interlocked.Increment(ref readCalls);
            if (call <= 2)
            {
                core.Reset();
                if (call == 2)
                {
                    secondReadEntered.Set();
                    allowSecondReadReturn.Wait(TimeSpan.FromSeconds(5), cancellationToken);
                }

                return new ValueTask<ReadResult>(this, core.Version);
            }

            combinedBuffer = [.. firstChunk, .. finalChunk];
            Volatile.Write(ref readInProgress, 0);
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(combinedBuffer), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }

        public override void CancelPendingRead()
        {
            Interlocked.Increment(ref cancelCalls);
            Volatile.Write(ref readInProgress, 0);
            core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: true, isCompleted: false));
        }

        public override void Complete(Exception? exception = null) { }

        public ReadResult GetResult(short token)
        {
            Volatile.Write(ref readInProgress, 0);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            if (Volatile.Read(ref readCalls) == 1)
            {
                CallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false)));
                if (!secondReadEntered.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Timed out waiting for second pending read.");
                }

                throw new InvalidOperationException("oncompleted-after-second-read");
            }
        }
    }

    private sealed class AbortDuringParsePipeReader(byte[] payload, int spinIterationsBeforeThrow)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private readonly ManualResetEventSlim getResultCalled = new(false);
        private ReadOnlyMemory<byte> unread = payload;
        private bool served;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;

        public void Dispose() => getResultCalled.Dispose();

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
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(unread), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            int consumedBytes = checked((int)new ReadOnlySequence<byte>(unread).Slice(0, consumed).Length);
            unread = unread[consumedBytes..];
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public ReadResult GetResult(short token)
        {
            getResultCalled.Set();
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            CallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(unread), isCanceled: false, isCompleted: true)));
            if (!getResultCalled.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for callback GetResult.");
            }

            if (spinIterationsBeforeThrow > 0)
            {
                Thread.SpinWait(spinIterationsBeforeThrow);
            }

            throw new InvalidOperationException("oncompleted-after-getresult");
        }
    }

    private sealed class DrainOnCompletedThrowsPipeReader(byte[] firstChunk)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private readonly ManualResetEventSlim secondReadEntered = new(false);
        private readonly ManualResetEventSlim allowSecondReadReturn = new(false);
        private int readCalls;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;
        public Task DrainCallbackTask { get; private set; } = Task.CompletedTask;

        public void AllowSecondReadReturn() => allowSecondReadReturn.Set();

        public void Dispose()
        {
            allowSecondReadReturn.Set();
            secondReadEntered.Dispose();
            allowSecondReadReturn.Dispose();
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref readCalls);
            core.Reset();
            if (call == 2)
            {
                secondReadEntered.Set();
                allowSecondReadReturn.Wait(TimeSpan.FromSeconds(5), cancellationToken);
            }

            return new ValueTask<ReadResult>(this, core.Version);
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            if (Volatile.Read(ref readCalls) == 1)
            {
                CallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false)));
                if (!secondReadEntered.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Timed out waiting for second pending read.");
                }

                throw new InvalidOperationException("oncompleted-after-second-read");
            }

            DrainCallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: true, isCompleted: false)));
            throw new InvalidOperationException("drain-oncompleted-failed");
        }
    }

    private sealed class TrackingStream(byte[] payload) : MemoryStream(payload, writable: false)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingCompletePipeReader(PipeReader inner, bool delayFirstFlush) : PipeReader
    {
        private bool delayedOnce;
        public int CompleteCount { get; private set; }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (delayFirstFlush && !delayedOnce)
            {
                delayedOnce = true;
                return ReadDelayedAsync(cancellationToken);
            }

            return inner.ReadAsync(cancellationToken);
        }

        private async ValueTask<ReadResult> ReadDelayedAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            return await inner.ReadAsync(cancellationToken);
        }

        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => inner.AdvanceTo(consumed, examined);
        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            CompleteCount++;
            inner.Complete(exception);
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            CompleteCount++;
            return inner.CompleteAsync(exception);
        }
    }

    private sealed class MutatingCompletePipeReader(Action onComplete) : PipeReader
    {
        public int CompleteCount { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromCanceled<ReadResult>(cancellationToken);

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null)
        {
            CompleteCount++;
            onComplete();
        }
    }

    private sealed class ThrowingOnDisposeStream(byte[] payload, bool throwOnDispose) : MemoryStream(payload, writable: false)
    {
        private bool threwOnce;
        public bool DisposeAttempted { get; private set; }

        protected override void Dispose(bool disposing)
        {
            DisposeAttempted = true;
            base.Dispose(disposing);
            if (disposing && throwOnDispose && !threwOnce)
            {
                threwOnce = true;
                throw new IOException("dispose-io-failure");
            }
        }
    }

    private sealed class FaultingReadStream(bool suspendBeforeFault) : Stream
    {
        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidDataException("corrupt-stream");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (suspendBeforeFault)
            {
                await Task.Yield();
            }

            throw new InvalidDataException("corrupt-stream");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
