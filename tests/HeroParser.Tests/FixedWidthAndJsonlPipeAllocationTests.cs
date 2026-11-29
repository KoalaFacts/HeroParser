using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Threading.Tasks.Sources;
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
        var throwReader = new MultiSegmentPipeReader("{\"key\":\"value\"}\n{\"next\":2}\n"u8.ToArray(), segmentSize: 4, segmentsPerRead: 2);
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
            ct);

        await AssertFailedCopyUpdatesBufferAsync(
            "a,"u8.ToArray(),
            "b\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            ct);

        static async Task AssertFailedCopyUpdatesBufferAsync<T>(
            byte[] row1Seg1,
            byte[] row1Seg2,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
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
            var writerEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await pipe.Writer.WriteAsync(rowBytes, token));
            Assert.Equal("sync-post-failed", writerEx.Message);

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
}
