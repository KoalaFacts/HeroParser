using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;
using HeroParser.JsonLines;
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
        await using (var fwEnum = FixedWidth.ReadFromPipeReaderAsync(
            new SyncThrowCompletePipeReader(Encoding.UTF8.GetBytes("ALICE\n")),
            cancellationToken: methodCts.Token).GetAsyncEnumerator(enumCts.Token))
        {
            var fwLinkedCts = GetLinkedCancellationSource(fwEnum);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await fwEnum.MoveNextAsync());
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
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await canceledMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                    ValueTask pendingDispose = enumerator.DisposeAsync();
                    Assert.False(pendingDispose.IsCompleted);
                    Assert.Equal("caller-pending-dispose", ambientLocal.Value);
                    Assert.Same(origSync, SynchronizationContext.Current);
                    pipeReader.TriggerComplete();
                    await pendingDispose.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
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
    public async Task FixedWidthPipeReader_TypedBuilder_ValidatesHeaderNamesLikeSyncAndStream()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixedBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithRecordLength(4)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var syncEx = Assert.Throws<InvalidOperationException>(() => fixedBuilder.FromText("OopsJOHN"));
        var badPipe = new Pipe();
        await badPipe.Writer.WriteAsync("OopsJOHN"u8.ToArray(), ct);
        await badPipe.Writer.CompleteAsync();
        var pipeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in fixedBuilder.FromPipeReaderAsync(badPipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
        Assert.Equal(syncEx.Message, pipeEx.Message);

        var goodPipe = new Pipe();
        await goodPipe.Writer.WriteAsync("NameJOHN"u8.ToArray(), ct);
        await goodPipe.Writer.CompleteAsync();
        var goodRecords = new List<PipeHeaderRecord>();
        await foreach (var item in fixedBuilder.FromPipeReaderAsync(goodPipe.Reader, ct).WithCancellation(ct))
        {
            goodRecords.Add(item);
        }

        var singleFixed = Assert.Single(goodRecords);
        Assert.Equal("JOHN", singleFixed.Name);

        var blankLineBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .SkipEmptyLines()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var blankPipe = new Pipe();
        await blankPipe.Writer.WriteAsync("\nName\nJOHN\n"u8.ToArray(), ct);
        await blankPipe.Writer.CompleteAsync();
        var blankRecords = new List<PipeHeaderRecord>();
        await foreach (var item in blankLineBuilder.FromPipeReaderAsync(blankPipe.Reader, ct).WithCancellation(ct))
        {
            blankRecords.Add(item);
        }

        var singleBlank = Assert.Single(blankRecords);
        Assert.Equal("JOHN", singleBlank.Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_FixedLengthMaxRecordCountWithTrailingPartial_ThrowsTooManyRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("ABC"u8.ToArray(), ct);
        await pipe.Writer.CompleteAsync();

        var options = new FixedWidthReadOptions { RecordLength = 2, MaxRecordCount = 1 };
        await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(pipe.Reader, options, ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("AB", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

        var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
            await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_Utf8HeaderValidationUsesByteOffsets()
    {
        var ct = TestContext.Current.CancellationToken;
        var utf8Builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .Map(x => x.Name, f => f.Start(2).Length(4).WithHeaderName("Name"));

        var validPipe = new Pipe();
        await validPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éName\néJOHN\n"), ct);
        await validPipe.Writer.CompleteAsync();
        var records = new List<PipeHeaderRecord>();
        await foreach (var item in utf8Builder.FromPipeReaderAsync(validPipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("JOHN", single.Name);

        var badPipe = new Pipe();
        await badPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éOops\néJOHN\n"), ct);
        await badPipe.Writer.CompleteAsync();
        var badEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in utf8Builder.FromPipeReaderAsync(badPipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
        Assert.Contains("expected 'Name' but found 'Oops'", badEx.Message, StringComparison.Ordinal);

        var latin1Builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Latin1)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(1).Length(4).WithHeaderName("Name"));

        var latin1Pipe = new Pipe();
        await latin1Pipe.Writer.WriteAsync(Encoding.Latin1.GetBytes("éName\néJOHN\n"), ct);
        await latin1Pipe.Writer.CompleteAsync();
        var latin1Records = new List<PipeHeaderRecord>();
        await foreach (var item in latin1Builder.FromPipeReaderAsync(latin1Pipe.Reader, ct).WithCancellation(ct))
        {
            latin1Records.Add(item);
        }

        var singleLatin1 = Assert.Single(latin1Records);
        Assert.Equal("JOHN", singleLatin1.Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_HeaderValidationHonorsCenterNoneAndMaxLength()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<MultiFieldHeaderRecord>()
            .WithHeader()
            .AllowShortRows()
            .Map(x => x.CenterField, f => f.Start(0).Length(6).Alignment(FieldAlignment.Center).WithHeaderName("Name"))
            .Map(x => x.NoneField, f => f.Start(6).Length(6).Alignment(FieldAlignment.None).WithHeaderName("Code  "))
            .Map(x => x.TailField, f => f.Start(12).Length(int.MaxValue - 12).WithHeaderName("Tail"));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(" Name Code  Tail\n JOHN A1    X\n"u8.ToArray(), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<MultiFieldHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("JOHN", single.CenterField);
        Assert.Equal("A1    ", single.NoneField);
        Assert.Equal("X", single.TailField);

        var rangeOverflowBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .AllowShortRows()
            .Map(x => x.Name, f => f.Start(1).Length(int.MaxValue).WithHeaderName("Name"));

        var rangePipe = new Pipe();
        await rangePipe.Writer.WriteAsync(" Name\n JOHN\n"u8.ToArray(), ct);
        await rangePipe.Writer.CompleteAsync();
        await Assert.ThrowsAsync<FixedWidthException>(async () =>
        {
            await foreach (var _ in rangeOverflowBuilder.FromPipeReaderAsync(rangePipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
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
            ct);

        await AssertQueuedThenThrowAsync(
            "AB\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        await AssertQueuedThenThrowAsync(
            "{\"k\":1}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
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
            Assert.Equal(getResultBeforeRelease, pipe.GetResultCalls);
            Assert.Equal(0, pipe.AdvanceCalls);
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
        var builder = FixedWidth.Read<PipeHeaderRecord>()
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
    public async Task FixedWidthPipeReader_NamedHeaderOnEmptyOrSkippedEofPipe_DoesNotReadAfterEof()
    {
        var ct = TestContext.Current.CancellationToken;
        var emptyBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var emptyPipe = new SingleEofPipeReader([]);
        var emptyRecords = new List<PipeHeaderRecord>();
        await foreach (var item in emptyBuilder.FromPipeReaderAsync(emptyPipe, ct).WithCancellation(ct))
        {
            emptyRecords.Add(item);
        }

        Assert.Empty(emptyRecords);
        Assert.Equal(1, emptyPipe.ReadCalls);

        var skipBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .SkipRows(1)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var skippedPipe = new SingleEofPipeReader("SKIP\n"u8.ToArray());
        var skippedRecords = new List<PipeHeaderRecord>();
        await foreach (var item in skipBuilder.FromPipeReaderAsync(skippedPipe, ct).WithCancellation(ct))
        {
            skippedRecords.Add(item);
        }

        Assert.Empty(skippedRecords);
        Assert.Equal(1, skippedPipe.ReadCalls);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_Utf16LeAndUtf16Be_PreserveLineEndingsAndHeaders()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithEncoding(encoding)
                .WithHeader()
                .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(encoding.GetBytes("Name\r\nJohn\r\n"), ct);
            await pipe.Writer.CompleteAsync();

            var records = new List<PipeHeaderRecord>();
            await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
                records.Add(item);
            }

            var single = Assert.Single(records);
            Assert.Equal("John", single.Name);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_Utf8MultibytePadChar_TrimsHeaderAndDataConsistently()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(3).PadChar('é').WithHeaderName("A"));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("Aé\nBé\n"), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("B", single.Name);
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
    public async Task FixedWidthPipeReader_Utf16Fallback_CompletesPipeAsyncEvenWithCachedLeaveOpenStreamAndBackpressure()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
        ValueTask<FlushResult> pausedFlush = pipe.Writer.WriteAsync(new byte[32], ct);
        Assert.False(pausedFlush.IsCompleted);

        // Cache the internal leaveOpen adapter first to ensure fallback does not rely on adapter disposal to complete the pipe.
        using Stream cachedStream = pipe.Reader.AsStream(leaveOpen: true);

        using var preCanceledCts = new CancellationTokenSource();
        await preCanceledCts.CancelAsync();

        try
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithEncoding(Encoding.Unicode)
                .WithHeader()
                .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, preCanceledCts.Token))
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

        var trackingPipe = new TrackingAsyncCompletePipeReader(Encoding.Unicode.GetBytes("JOHN\r\n"));
        var trackingBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Unicode)
            .Map(x => x.Name, f => f.Start(0).Length(4));
        var records = new List<PipeHeaderRecord>();
        await foreach (var item in trackingBuilder.FromPipeReaderAsync(trackingPipe, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("JOHN", single.Name);
        Assert.Equal(1, trackingPipe.CompleteAsyncCalls);
        Assert.Equal(0, trackingPipe.CompleteSyncCalls);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_Latin1NonAsciiCommentCharacter_SkipsCommentsLikeStream()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Latin1)
            .WithCommentCharacter('é')
            .Map(x => x.Name, f => f.Start(0).Length(4));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.Latin1.GetBytes("ébad\nGOOD\n"), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("GOOD", single.Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8Encoding_ThrowsDecoderFallbackExceptionOnInvalidDataByte()
    {
        var ct = TestContext.Current.CancellationToken;
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(strictUtf8)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var pipe = new Pipe();
        byte[] payload = [(byte)'N', (byte)'a', (byte)'m', (byte)'e', (byte)'\n', 0xFF, (byte)'A', (byte)'B', (byte)'C', (byte)'\n'];
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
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

    private sealed class PipeHeaderRecord
    {
        public string? Name { get; set; }
    }

    private sealed class MultiFieldHeaderRecord
    {
        public string? CenterField { get; set; }
        public string? NoneField { get; set; }
        public string? TailField { get; set; }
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

    private sealed class SingleEofPipeReader(byte[] payload) : PipeReader
    {
        public int ReadCalls { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++ReadCalls > 1)
            {
                throw new InvalidOperationException("PipeReader read after EOF.");
            }

            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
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

    private sealed class TrackingAsyncCompletePipeReader(byte[] payload) : PipeReader
    {
        private bool served;
        private int completeSyncCalls;
        private int completeAsyncCalls;

        public int CompleteSyncCalls => Volatile.Read(ref completeSyncCalls);
        public int CompleteAsyncCalls => Volatile.Read(ref completeAsyncCalls);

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
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => Interlocked.Increment(ref completeSyncCalls);

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Interlocked.Increment(ref completeAsyncCalls);
            return default;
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
}
