using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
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

/// <summary>
/// <summary>
/// Lifecycle, disposal, completion, cancellation, and backpressure tests for <see cref="PipeReader"/> pipelines.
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
            if (firstChunk is not null)
            {
                var readerScheduler = new DeferredPipeScheduler();
                var pipe = new Pipe(new PipeOptions(
                    pauseWriterThreshold: 16,
                    resumeWriterThreshold: 8,
                    readerScheduler: readerScheduler,
                    useSynchronizationContext: false));
                await pipe.Writer.WriteAsync(firstChunk, token);
                await using var enumerator = createEnumerator(pipe.Reader);
                ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
                Assert.False(pendingMove.IsCompleted);
                ValueTask<FlushResult> pausedFlush = pipe.Writer.WriteAsync(new byte[32], token);
                Assert.False(pendingMove.IsCompleted);
                Assert.False(pausedFlush.IsCompleted);

                try
                {
                    readerScheduler.ReleaseAndDrain();

                    await Assert.ThrowsAsync<TException>(async () =>
                        await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                    // Writer must already be unblocked BEFORE DisposeAsync() runs.
                    FlushResult flush = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.False(flush.IsCanceled);
                }
                finally
                {
                    readerScheduler.ReleaseAndDrain();
                    await pipe.Writer.CompleteAsync();
                }

                return;
            }

            var syncPipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
            await using var syncEnumerator = createEnumerator(syncPipe.Reader);
            ValueTask<FlushResult> syncPausedFlush = syncPipe.Writer.WriteAsync(new byte[32], token);
            Assert.False(syncPausedFlush.IsCompleted);
            ValueTask<bool> syncPendingMove = syncEnumerator.MoveNextAsync();

            try
            {
                await Assert.ThrowsAsync<TException>(async () =>
                    await syncPendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                // Writer must already be unblocked BEFORE DisposeAsync() runs.
                FlushResult flush = await syncPausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.False(flush.IsCanceled);
            }
            finally
            {
                await syncPipe.Writer.CompleteAsync();
            }
        }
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
            var asyncState = enumerator.GetType().GetField("asyncState", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(enumerator);
            var cts = asyncState?.GetType().GetField("LinkedCancellationSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(asyncState) as CancellationTokenSource
                ?? enumerator.GetType().GetField("linkedCancellationSource", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(enumerator) as CancellationTokenSource;
            Assert.NotNull(cts);
            return cts;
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
    public async Task JsonlPipeReader_DisposeWhileMoveNextPending_RejectsOverlapAndPreservesPipeForNextConsumer()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        try
        {
            var enumerator = Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct);
            Task<bool> pendingMoveNext = enumerator.MoveNextAsync().AsTask();
            Assert.False(pendingMoveNext.IsCompleted);

            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await pipe.Writer.WriteAsync("{\"a\":1}\n{\"a\":2}\n"u8.ToArray(), ct);
            await pipe.Writer.CompleteAsync();

            Assert.True(await pendingMoveNext.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"a\":1}", enumerator.Current.ToString());

            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var remaining = new List<string>();
            await foreach (var line in Jsonl.ReadLinesAsync(pipe.Reader, cancellationToken: ct))
            {
                remaining.Add(line.ToString());
            }

            Assert.Equal(["{\"a\":2}"], remaining);
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
            await pipe.Writer.CompleteAsync();
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthAndCsvPipeReaders_DisposeWhileMoveNextPending_RejectOverlapAndAllowCompletion()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. FixedWidth.ReadFromPipeReaderAsync enumerator
        {
            var pipe = new Pipe();
            try
            {
                var enumerator = FixedWidth.ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct);
                Task<bool> pendingMoveNext = enumerator.MoveNextAsync().AsTask();
                Assert.False(pendingMoveNext.IsCompleted);

                await Assert.ThrowsAsync<NotSupportedException>(async () =>
                    await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct);
                await pipe.Writer.CompleteAsync();

                Assert.True(await pendingMoveNext.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally
            {
                await pipe.Reader.CompleteAsync();
                await pipe.Writer.CompleteAsync();
            }
        }

        // 2. Csv.ReadFromPipeReaderAsync enumerator
        {
            var pipe = new Pipe();
            try
            {
                var enumerator = Csv.ReadFromPipeReaderAsync(pipe.Reader, cancellationToken: ct).GetAsyncEnumerator(ct);
                Task<bool> pendingMoveNext = enumerator.MoveNextAsync().AsTask();
                Assert.False(pendingMoveNext.IsCompleted);

                await Assert.ThrowsAsync<NotSupportedException>(async () =>
                    await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await pipe.Writer.WriteAsync("a,b\n"u8.ToArray(), ct);
                await pipe.Writer.CompleteAsync();

                Assert.True(await pendingMoveNext.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("a", enumerator.Current[0].ToString());
                Assert.Equal("b", enumerator.Current[1].ToString());

                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally
            {
                await pipe.Reader.CompleteAsync();
                await pipe.Writer.CompleteAsync();
            }
        }

        // 3. Direct FixedWidthPipeSequenceReader & CsvPipeSequenceReader
        {
            var fwPipe = new Pipe();
            try
            {
                var fwReader = new FixedWidthPipeSequenceReader(fwPipe.Reader, FixedWidthReadOptions.Default);
                Task<bool> pending = fwReader.MoveNextAsync(ct).AsTask();
                Assert.False(pending.IsCompleted);

                await Assert.ThrowsAsync<NotSupportedException>(async () =>
                    await fwReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await fwPipe.Writer.WriteAsync("SEQ1\n"u8.ToArray(), ct);
                await fwPipe.Writer.CompleteAsync();

                Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("SEQ1", fwReader.Current.ToOwnedRow().ToDecodedString());

                await fwReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally
            {
                await fwPipe.Reader.CompleteAsync();
                await fwPipe.Writer.CompleteAsync();
            }

            var csvPipe = new Pipe();
            try
            {
                var csvReader = Csv.CreatePipeSequenceReader(csvPipe.Reader);
                Task<bool> pending = csvReader.MoveNextAsync(ct).AsTask();
                Assert.False(pending.IsCompleted);

                await Assert.ThrowsAsync<NotSupportedException>(async () =>
                    await csvReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await csvPipe.Writer.WriteAsync("x,y\n"u8.ToArray(), ct);
                await csvPipe.Writer.CompleteAsync();

                Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("x", csvReader.Current[0].ToString());
                Assert.Equal("y", csvReader.Current[1].ToString());

                await csvReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally
            {
                await csvPipe.Reader.CompleteAsync();
                await csvPipe.Writer.CompleteAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_DisposeDuringPendingTerminalCompletion_RejectsOverlapAndCompletesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeReader = new GatedCompleteOnEofPipeReader("ROW1\n"u8.ToArray(), gate.Task);

        var enumerator = FixedWidth.ReadFromPipeReaderAsync(pipeReader, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("ROW1", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

        Task<bool> eofMoveNext = enumerator.MoveNextAsync().AsTask();
        Assert.False(eofMoveNext.IsCompleted);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        gate.SetResult();
        Assert.False(await eofMoveNext.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private sealed class GatedCompleteOnEofPipeReader(byte[] payload, Task completeGate) : PipeReader
    {
        private bool readOnce;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!readOnce)
            {
                readOnce = true;
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override async ValueTask CompleteAsync(Exception? exception = null)
            => await completeGate.ConfigureAwait(false);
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

    private sealed class CancelReadRecord
    {
        public string? Name { get; set; }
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

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DisposeDuringPausedSyncRead_RejectsOverlapWithoutReleasingBuffers()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertPausedSyncReadGuardAsync(
            "a,b\n"u8.ToArray(),
            r => Csv.ReadFromPipeReaderAsync(r, cancellationToken: ct).GetAsyncEnumerator(ct),
            async (e, token) => await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token),
            e => Assert.Equal("a", e.Current[0].ToString()),
            async e => await e.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct),
            ct);

        await AssertPausedSyncReadGuardAsync(
            "a,b\n"u8.ToArray(),
            r => Csv.CreatePipeSequenceReader(r),
            async (r, token) => await r.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token),
            r => Assert.Equal("a", r.Current[0].ToString()),
            async r => await r.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct),
            ct);

        await AssertPausedSyncReadGuardAsync(
            "ROW1\n"u8.ToArray(),
            r => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: ct).GetAsyncEnumerator(ct),
            async (e, token) => await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token),
            e => Assert.Equal("ROW1", e.Current.ToDecodedString()),
            async e => await e.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct),
            ct);

        await AssertPausedSyncReadGuardAsync(
            "ROW1\n"u8.ToArray(),
            r => new FixedWidthPipeSequenceReader(r, FixedWidthReadOptions.Default),
            async (r, token) => await r.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token),
            r => Assert.Equal("ROW1", r.Current.ToOwnedRow().ToDecodedString()),
            async r => await r.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct),
            ct);

        await AssertPausedSyncReadGuardAsync(
            "{\"a\":1}\n"u8.ToArray(),
            r => Jsonl.ReadLinesAsync(r, cancellationToken: ct).GetAsyncEnumerator(ct),
            async (e, token) => await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token),
            e => Assert.Equal("{\"a\":1}", e.Current.ToString()),
            async e => await e.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct),
            ct);

        static async Task AssertPausedSyncReadGuardAsync<TSubject>(
            byte[] payload,
            Func<PipeReader, TSubject> createSubject,
            Func<TSubject, CancellationToken, Task<bool>> moveNextAsync,
            Action<TSubject> assertRow,
            Func<TSubject, Task> disposeAsync,
            CancellationToken token)
        {
            using var pipe = new PausedSyncReadPipeReader(payload);
            TSubject subject = createSubject(pipe);
            Task<bool> moveTask = Task.Run(() => moveNextAsync(subject, token), token);
            try
            {
                await pipe.EnteredReadTask.WaitAsync(TimeSpan.FromSeconds(5), token);

                await Assert.ThrowsAsync<NotSupportedException>(() => disposeAsync(subject));
            }
            finally
            {
                pipe.ReleaseRead();
            }

            Assert.True(await moveTask.WaitAsync(TimeSpan.FromSeconds(5), token));
            assertRow(subject);
            await disposeAsync(subject);
        }
    }

    private sealed class PausedSyncReadPipeReader(byte[] payload) : PipeReader, IDisposable
    {
        private readonly TaskCompletionSource enteredRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim releaseRead = new(false);
        private int readCount;

        public Task EnteredReadTask => enteredRead.Task;

        public void ReleaseRead() => releaseRead.Set();

        public void Dispose()
        {
            releaseRead.Set();
            releaseRead.Dispose();
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref readCount) == 1)
            {
                enteredRead.TrySetResult();
                releaseRead.Wait(TimeSpan.FromSeconds(5), cancellationToken);
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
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

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DisposeDuringBufferedFastPath_NeverReturnsRowFromReleasedBuffer()
    {
        var ct = TestContext.Current.CancellationToken;

        // Part A: deterministic mid-fast-path barrier while STATE_ACTIVE is held inside StartsWithComment.
        var pausingEncoding = new PausingCommentEncoding();
        var deterministicPayload = Encoding.ASCII.GetBytes("row1\nrow2\n");
        var deterministicTracker = new TrackingAdvancePipeReader(deterministicPayload, poisonByte: (byte)'!');
        var fwReader = new FixedWidthPipeSequenceReader(
            deterministicTracker,
            new FixedWidthReadOptions { CommentCharacter = '\u00A7' },
            pausingEncoding);

        Assert.True(await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        byte[] firstRow = new byte[fwReader.Current.Length];
        fwReader.Current.CopyTo(firstRow);
        Assert.Equal("row1", Encoding.ASCII.GetString(firstRow));
        Assert.Equal(0, deterministicTracker.AdvanceCount);

        pausingEncoding.Arm(ct);
        Task<bool> parkedMoveTask = Task.Run(() => fwReader.MoveNextAsync(ct).AsTask(), ct);
        try
        {
            await pausingEncoding.WaitForEnteredFastPathAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

            await Assert.ThrowsAsync<NotSupportedException>(() => fwReader.DisposeAsync().AsTask());
            Assert.Equal(0, deterministicTracker.AdvanceCount);
        }
        finally
        {
            pausingEncoding.ReleaseFastPath();
        }

        Assert.True(await parkedMoveTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        byte[] secondRow = new byte[fwReader.Current.Length];
        fwReader.Current.CopyTo(secondRow);
        Assert.Equal("row2", Encoding.ASCII.GetString(secondRow));
        Assert.Equal(0, deterministicTracker.AdvanceCount);

        await fwReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, deterministicTracker.AdvanceCount);

        // Part B: concurrent Barrier(2) race with immediate buffer poisoning inside AdvanceTo.
        string bigJsonlRow2 = "{\"id\":\"" + new string('x', 32 * 1024) + "\"}";
        byte[] expectedJsonlRow2Bytes = Encoding.UTF8.GetBytes(bigJsonlRow2);
        byte[] jsonlPayload = Encoding.UTF8.GetBytes("{\"id\":\"first\"}\n" + bigJsonlRow2 + "\n" + new string('z', 16 * 1024));

        string expectedYText = new('y', 32 * 1024);
        byte[] expectedYBytes = Encoding.UTF8.GetBytes(expectedYText);
        string bigCsvRow2 = "2," + expectedYText + "\n";
        byte[] csvPayload = Encoding.UTF8.GetBytes("1,ok\n" + bigCsvRow2);

        string bigFwRow2 = new('w', 32 * 1024);
        byte[] expectedFwRow2Bytes = Encoding.ASCII.GetBytes(bigFwRow2);
        byte[] fwPayload = Encoding.ASCII.GetBytes("row1\n" + bigFwRow2 + "\n");

        for (int round = 0; round < 30; round++)
        {
            await AssertConcurrentDisposeNeverOverlapsFastPathAsync(
                async () =>
                {
                    var tracking = new TrackingAdvancePipeReader(jsonlPayload, poisonByte: (byte)'!');
                    var e = Jsonl.ReadLinesAsync(tracking, new JsonlReadOptions { MaxLineSizeBytes = 40 * 1024 }, cancellationToken: ct).GetAsyncEnumerator(ct);
                    Assert.True(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    return (
                        () => e.MoveNextAsync().AsTask(),
                        () => e.DisposeAsync().AsTask(),
                        tracking,
                        () => Assert.True(e.Current.Utf8.Span.SequenceEqual(expectedJsonlRow2Bytes)),
                        () => Assert.True(e.Current.Utf8.Length == 0 || e.Current.Utf8.Length == expectedJsonlRow2Bytes.Length));
                },
                ct);

            await AssertConcurrentDisposeNeverOverlapsFastPathAsync(
                async () =>
                {
                    var tracking = new TrackingAdvancePipeReader(csvPayload, poisonByte: (byte)',');
                    var e = Csv.ReadFromPipeReaderAsync(
                        tracking,
                        new CsvReadOptions { CommentCharacter = '#', MaxColumnCount = 3, MaxRowSize = 128 * 1024 },
                        cancellationToken: ct).GetAsyncEnumerator(ct);
                    Assert.True(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    return (
                        () => e.MoveNextAsync().AsTask(),
                        () => e.DisposeAsync().AsTask(),
                        tracking,
                        () =>
                        {
                            Assert.Equal(2, e.Current.ColumnCount);
                            Assert.True(e.Current[1].Span.SequenceEqual(expectedYBytes));
                        },
                        () => Assert.True(e.Current.ColumnCount == 0 || e.Current.ColumnCount == 2));
                },
                ct);

            await AssertConcurrentDisposeNeverOverlapsFastPathAsync(
                async () =>
                {
                    var tracking = new TrackingAdvancePipeReader(csvPayload, poisonByte: (byte)',');
                    var r = Csv.CreatePipeSequenceReader(
                        tracking,
                        new CsvReadOptions { CommentCharacter = '#', MaxColumnCount = 3, MaxRowSize = 128 * 1024 });
                    Assert.True(await r.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    return (
                        () => r.MoveNextAsync(ct).AsTask(),
                        () => r.DisposeAsync().AsTask(),
                        tracking,
                        () =>
                        {
                            Assert.Equal(2, r.Current.ColumnCount);
                            Assert.True(r.Current[1].Span.SequenceEqual(expectedYBytes));
                        },
                        null);
                },
                ct);

            await AssertConcurrentDisposeNeverOverlapsFastPathAsync(
                async () =>
                {
                    var tracking = new TrackingAdvancePipeReader(csvPayload, poisonByte: (byte)',');
                    var r = Csv.CreatePipeSequenceReader(
                        tracking,
                        new CsvReadOptions { MaxColumnCount = 3, MaxRowSize = 128 * 1024 });
                    Assert.True(await r.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    return (
                        () => r.MoveNextAsync(ct).AsTask(),
                        () => r.DisposeAsync().AsTask(),
                        tracking,
                        () =>
                        {
                            Assert.Equal(2, r.Current.ColumnCount);
                            Assert.True(r.Current[1].Span.SequenceEqual(expectedYBytes));
                        },
                        null);
                },
                ct);

            await AssertConcurrentDisposeNeverOverlapsFastPathAsync(
                async () =>
                {
                    var tracking = new TrackingAdvancePipeReader(fwPayload, poisonByte: (byte)'#');
                    var e = FixedWidth.ReadFromPipeReaderAsync(
                        tracking,
                        new FixedWidthReadOptions { CommentCharacter = '#' },
                        cancellationToken: ct).GetAsyncEnumerator(ct);
                    Assert.True(await e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    return (
                        () => e.MoveNextAsync().AsTask(),
                        () => e.DisposeAsync().AsTask(),
                        tracking,
                        () => Assert.True(e.Current.RawRecord.SequenceEqual(expectedFwRow2Bytes)),
                        () => Assert.True(e.Current.Length == 0 || e.Current.Length == expectedFwRow2Bytes.Length));
                },
                ct);
        }

        static async Task AssertConcurrentDisposeNeverOverlapsFastPathAsync(
            Func<Task<(
                Func<Task<bool>> MoveNext,
                Func<Task> Dispose,
                TrackingAdvancePipeReader Tracking,
                Action VerifyCurrentBeforeCleanupDispose,
                Action? VerifySafeMetadataAfterDispose)>> setup,
            CancellationToken token)
        {
            (Func<Task<bool>> moveNext,
             Func<Task> dispose,
             TrackingAdvancePipeReader tracking,
             Action verifyCurrentBeforeCleanupDispose,
             Action? verifySafeMetadataAfterDispose) = await setup();
            using var startGate = new Barrier(2);
            bool moveReturnedTrue = false;

            Task moveTask = Task.Run(async () =>
            {
                startGate.SignalAndWait(token);
                try
                {
                    moveReturnedTrue = await moveNext().WaitAsync(TimeSpan.FromSeconds(5), token);
                }
                catch (ObjectDisposedException)
                {
                    moveReturnedTrue = false;
                }
            }, token);

            bool disposeBusy = false;
            Task disposeTask = Task.Run(async () =>
            {
                startGate.SignalAndWait(token);
                try
                {
                    await dispose().WaitAsync(TimeSpan.FromSeconds(5), token);
                }
                catch (NotSupportedException)
                {
                    disposeBusy = true;
                }
            }, token);

            await Task.WhenAll(moveTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5), token);

            if (disposeBusy)
            {
                Assert.Equal(0, tracking.AdvanceCount);
                Assert.True(moveReturnedTrue);
                verifyCurrentBeforeCleanupDispose();
                await dispose().WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Equal(1, tracking.AdvanceCount);
            }
            else
            {
                Assert.Equal(1, tracking.AdvanceCount);
                if (moveReturnedTrue)
                {
                    verifySafeMetadataAfterDispose?.Invoke();
                }
            }
        }
    }

    private sealed class PausingCommentEncoding : Encoding
    {
        private readonly Encoding inner = ASCII;
        private int armed;
        private CancellationToken pauseToken;
        private TaskCompletionSource? enteredFastPath;
        private TaskCompletionSource? releaseFastPath;

        public void Arm(CancellationToken ct)
        {
            pauseToken = ct;
            enteredFastPath = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseFastPath = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref armed, 1);
        }

        public Task WaitForEnteredFastPathAsync(CancellationToken ct)
            => enteredFastPath!.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        public void ReleaseFastPath() => releaseFastPath?.TrySetResult();

        private void PauseIfArmed()
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                enteredFastPath!.TrySetResult();
                releaseFastPath!.Task.WaitAsync(TimeSpan.FromSeconds(5), pauseToken).GetAwaiter().GetResult();
            }
        }

        public override int GetByteCount(char[] chars, int index, int count)
            => inner.GetByteCount(chars, index, count);

        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
            => inner.GetBytes(chars, charIndex, charCount, bytes, byteIndex);

        public override int GetCharCount(byte[] bytes, int index, int count)
            => inner.GetCharCount(bytes, index, count);

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            PauseIfArmed();
            return inner.GetChars(bytes, byteIndex, byteCount, chars, charIndex);
        }

        public override int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars)
        {
            PauseIfArmed();
            return inner.GetChars(bytes, chars);
        }

        public override int GetMaxByteCount(int charCount)
            => throw new NotSupportedException("Forces StartsWithComment decode fallback.");

        public override int GetMaxCharCount(int byteCount)
            => inner.GetMaxCharCount(byteCount);
    }

    private sealed class TrackingAdvancePipeReader(byte[] payload, byte poisonByte) : PipeReader
    {
        private readonly byte[] buffer = [.. payload];
        private bool readServed;
        private int advanceCount;

        public int AdvanceCount => Volatile.Read(ref advanceCount);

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
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(buffer), isCanceled: false, isCompleted: false));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed)
        {
            buffer.AsSpan().Fill(poisonByte);
            Interlocked.Increment(ref advanceCount);
        }

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            buffer.AsSpan().Fill(poisonByte);
            Interlocked.Increment(ref advanceCount);
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class DeferredPipeScheduler : PipeScheduler
    {
#if NET9_0_OR_GREATER
        private readonly Lock sync = new();
#else
        private readonly object sync = new();
#endif
        private readonly Queue<(Action<object?> Action, object? State)> pending = new();
        private bool released;

        public override void Schedule(Action<object?> action, object? state)
        {
            bool runImmediately;
            lock (sync)
            {
                if (released)
                {
                    runImmediately = true;
                }
                else
                {
                    pending.Enqueue((action, state));
                    runImmediately = false;
                }
            }

            if (runImmediately)
            {
                action(state);
            }
        }

        public void ReleaseAndDrain()
        {
            while (true)
            {
                (Action<object?> Action, object? State) next;
                lock (sync)
                {
                    released = true;
                    if (!pending.TryDequeue(out next))
                    {
                        return;
                    }
                }

                next.Action(next.State);
            }
        }
    }
}
