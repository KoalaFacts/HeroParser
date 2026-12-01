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
/// ExecutionContext, SynchronizationContext, inline scheduling, and MemoryManager isolation tests for <see cref="PipeReader"/> pipelines.
/// </summary>
public class PipeReaderContextAndSchedulingTests
{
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
        var asyncState = jsonlEnum.GetType().GetField("asyncState", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(jsonlEnum);
        var bufField = jsonlEnum.GetType().GetField("rentedLineBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(bufField);
        var linkedCts = asyncState?.GetType().GetField("LinkedCancellationSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(asyncState) as CancellationTokenSource
            ?? jsonlEnum.GetType().GetField("linkedCancellationSource", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(jsonlEnum) as CancellationTokenSource;
        Assert.NotNull(linkedCts);

        Assert.True(await jsonlEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.NotNull(bufField.GetValue(jsonlEnum));
        throwingAdvanceReader.ThrowOnAdvance = true;

        var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () => await jsonlEnum.DisposeAsync());
        Assert.Equal("advance-failure", disposeEx.Message);
        Assert.Null(bufField.GetValue(jsonlEnum));
        Assert.Throws<ObjectDisposedException>(() => _ = linkedCts.Token);
        throwingAdvanceReader.ThrowOnAdvance = false;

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
    public async Task PipeReaders_CustomMemoryManager_IsolatesBufferedRowContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertIsolatedAsync(
            ambient,
            "a,1\nb,2\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => row[0].ToString() + ":" + row[0].Span.Length,
            ["a:1", "b:1"],
            ct);

        await AssertIsolatedAsync(
            ambient,
            "a,1\nb,2\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, new CsvReadOptions { CommentCharacter = '#' }, token).GetAsyncEnumerator(token),
            row => row[0].ToString() + ":" + row[0].Span.Length,
            ["a:1", "b:1"],
            ct);

        await AssertIsolatedAsync(
            ambient,
            "ALICE\nBOB\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row => row.GetField(0, 3).ToString() + ":" + row.RawRecord.Length,
            ["ALI:5", "BOB:3"],
            ct);

        await AssertIsolatedAsync(
            ambient,
            "{\"id\":1}\n{\"id\":2}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            line => line.ToString() + ":" + line.Utf8.Span.Length,
            ["{\"id\":1}:8", "{\"id\":2}:8"],
            ct);

        foreach (char? commentChar in new char?[] { null, '#' })
        {
            using var manager = new AmbientMutatingMemoryManager(ambient, "a,1\nb,2\n"u8.ToArray());
            var reader = new MemoryManagerPipeReader(manager.Memory);
            var options = new CsvReadOptions { CommentCharacter = commentChar };
            await using var seqReader = Csv.CreatePipeSequenceReader(reader, options);

            var rows = new List<string>();
            ambient.Value = "caller-mem";
            while (await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct))
            {
                Assert.Equal("caller-mem", ambient.Value);
                rows.Add(seqReader.Current[0].ToString());
                Assert.Equal("caller-mem", ambient.Value);
            }

            Assert.Equal(["a", "b"], rows);
            Assert.Equal("caller-mem", ambient.Value);
        }

        static async Task AssertIsolatedAsync<T>(
            AsyncLocal<string?> ambientLocal,
            byte[] payload,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            Func<T, string> readRow,
            string[] expectedRows,
            CancellationToken token)
        {
            using var manager = new AmbientMutatingMemoryManager(ambientLocal, payload);
            var reader = new MemoryManagerPipeReader(manager.Memory);
            await using var enumerator = createEnumerator(reader, token);

            ambientLocal.Value = "caller-mem";
            var actual = new List<string>();
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("caller-mem", ambientLocal.Value);
            actual.Add(readRow(enumerator.Current));
            Assert.Equal("caller-mem", ambientLocal.Value);

            ValueTask<bool> secondMove = enumerator.MoveNextAsync();
            Assert.Equal("caller-mem", ambientLocal.Value);
            Assert.True(await secondMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("caller-mem", ambientLocal.Value);
            actual.Add(readRow(enumerator.Current));
            Assert.Equal("caller-mem", ambientLocal.Value);

            ValueTask<bool> thirdMove = enumerator.MoveNextAsync();
            Assert.Equal("caller-mem", ambientLocal.Value);
            Assert.False(await thirdMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("caller-mem", ambientLocal.Value);
            Assert.Equal(expectedRows, actual);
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

            int stackLines = new System.Diagnostics.StackTrace(fNeedFileInfo: false).FrameCount;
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
    public async Task PipeSynchronizationContextContinuation_PostQueuesThenThrowsAcrossSlotRearm_DoesNotPrematurelyResumeNextRead()
    {
        var ct = TestContext.Current.CancellationToken;
        using var callbackAFired = new ManualResetEventSlim(false);
        using var allowPostThrow = new ManualResetEventSlim(false);
        using var postThrowExited = new ManualResetEventSlim(false);
        var secondResumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var syncCtx = new RearmingPostThrowSyncContext(callbackAFired, allowPostThrow, postThrowExited);
        ManualResetValueTaskSourceCore<bool> core1 = default;
        ManualResetValueTaskSourceCore<bool> core2 = default;
        PipeSynchronizationContextContinuation? slot = null;

        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(syncCtx);
            PipeSynchronizationContextContinuation.OnCompleted(
                ref core1,
                ref slot,
                _ => { },
                null,
                core1.Version,
                ValueTaskSourceOnCompletedFlags.UseSchedulingContext);

            Task dispatchTask = Task.Run(() => core1.SetResult(true), ct);
            Assert.True(callbackAFired.Wait(TimeSpan.FromSeconds(5), ct));

            // Callback A ran and freed the slot. Rearm the same slot on pending read 2 before Post #1 throws.
            PipeSynchronizationContextContinuation.OnCompleted(
                ref core2,
                ref slot,
                _ => secondResumed.TrySetResult(true),
                null,
                core2.Version,
                ValueTaskSourceOnCompletedFlags.UseSchedulingContext);

            allowPostThrow.Set();
            Assert.True(postThrowExited.Wait(TimeSpan.FromSeconds(5), ct));
            await dispatchTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Give any errant ThreadPool fallback a moment to run, then verify read 2 did not resume early.
            await Task.Delay(50, ct);
            Assert.False(secondResumed.Task.IsCompleted);

            core2.SetResult(true);
            Assert.True(await secondResumed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            allowPostThrow.Set();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_StreamReadMutatingAmbientContext_PreservesCallerAsyncLocalAndSyncContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var originalCtx = new SynchronizationContext();
        SynchronizationContext? priorCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(originalCtx);
        try
        {
            // 1. CSV async stream reader: sync-completing ReadAsync mutates AsyncLocal & SynchronizationContext.Current on chunk 1 & 2.
            using var csvStream = new ContextMutatingReadStream(
                ambient,
                ["a,b\n1,2\n"u8.ToArray(), "3,4\n"u8.ToArray()]);
            await using var csvReader = Csv.CreateAsyncStreamReader(csvStream, leaveOpen: true, bufferSize: 128);
            while (await csvReader.MoveNextAsync(ct))
            {
                Assert.Equal("caller", ambient.Value);
                Assert.Same(originalCtx, SynchronizationContext.Current);
            }

            Assert.Equal("caller", ambient.Value);
            Assert.Same(originalCtx, SynchronizationContext.Current);

            // 2. Fixed-width async stream reader: initial and steady-state refills mutate ambient context.
            using var fwStream = new ContextMutatingReadStream(
                ambient,
                ["ALICE\n"u8.ToArray(), "BOB  \n"u8.ToArray(), "CAROL\n"u8.ToArray()]);
            await using var fwReader = FixedWidth.CreateAsyncStreamReader(fwStream, leaveOpen: true, bufferSize: 128);
            while (await fwReader.MoveNextAsync(ct))
            {
                Assert.Equal("caller", ambient.Value);
                Assert.Same(originalCtx, SynchronizationContext.Current);
            }

            Assert.Equal("caller", ambient.Value);
            Assert.Same(originalCtx, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(priorCtx);
        }
    }

    private sealed class RearmingPostThrowSyncContext(
        ManualResetEventSlim callbackAFired,
        ManualResetEventSlim allowPostThrow,
        ManualResetEventSlim postThrowExited) : SynchronizationContext
    {
        private int postCalls;

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (Interlocked.Increment(ref postCalls) == 1)
            {
                _ = Task.Run(() =>
                {
                    d(state);
                    callbackAFired.Set();
                });

                try
                {
                    allowPostThrow.Wait(TimeSpan.FromSeconds(5));
                    throw new InvalidOperationException("post-failed-after-callback");
                }
                finally
                {
                    postThrowExited.Set();
                }
            }

            ThreadPool.QueueUserWorkItem(static tuple =>
            {
                var (cb, s) = ((SendOrPostCallback, object?))tuple;
                cb(s);
            }, (d, state), preferLocal: false);
        }
    }

    private sealed class ContextMutatingReadStream(AsyncLocal<string?> ambient, byte[][] chunks) : Stream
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

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int idx = chunkIndex++;
            ambient.Value = $"mutated-stream-{idx}";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            if (idx >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            chunks[idx].CopyTo(buffer);
            return ValueTask.FromResult(chunks[idx].Length);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_TwoChainedSuspendedReadsRacingCallbackUnwind_NeverDoubleComplete()
    {
        var ct = TestContext.Current.CancellationToken;
        for (int round = 0; round < 30; round++)
        {
            await using var csvStream = new TwoChainedRacingReadStream("x\n"u8.ToArray(), "he"u8.ToArray(), "llo\n"u8.ToArray());
            await using var csvReader = Csv.CreateAsyncStreamReader(csvStream, leaveOpen: true);
            Assert.True(await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("hello", csvReader.Current[0].ToString());
            Assert.False(await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await using var fwStream = new TwoChainedRacingReadStream("x\n"u8.ToArray(), "he"u8.ToArray(), "llo\n"u8.ToArray());
            await using var fwReader = FixedWidth.CreateAsyncStreamReader(fwStream, leaveOpen: true);
            Assert.True(await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("x", fwReader.Current.RawRecord.ToString());
            Assert.True(await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("hello", fwReader.Current.RawRecord.ToString());
            Assert.False(await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthAsyncStreamReader_CanceledReadBeforeDecode_IsolatesCustomDecoderFallbackOnRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var originalCtx = new SynchronizationContext();
        SynchronizationContext? priorCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(originalCtx);
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var stream = new CancelingAfterBytesStream("x\n"u8.ToArray(), [0xFF, (byte)'\n'], readCts);
            var fallbackEncoding = Encoding.GetEncoding(
                Encoding.UTF8.CodePage,
                EncoderFallback.ExceptionFallback,
                new MutatingFallback(ambient));

            await using var reader = FixedWidth.CreateAsyncStreamReader(stream, encoding: fallbackEncoding, leaveOpen: true);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("x", reader.Current.RawRecord.ToString());

            // Second read returns [0xFF, '\n'] and cancels token before decoding; retry must isolate decoder fallback mutations.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => reader.MoveNextAsync(readCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("caller", ambient.Value);
            Assert.Same(originalCtx, SynchronizationContext.Current);

            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("fallback", reader.Current.RawRecord.ToString());
            Assert.Equal("caller", ambient.Value);
            Assert.Same(originalCtx, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(priorCtx);
        }
    }

    private sealed class TwoChainedRacingReadStream(byte[] initialChunk, byte[] part1, byte[] part2) : Stream
    {
        private int calls;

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
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                initialChunk.CopyTo(buffer);
                return ValueTask.FromResult(initialChunk.Length);
            }

            if (call == 2)
            {
                var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(() =>
                {
                    part1.CopyTo(buffer);
                    tcs.SetResult(part1.Length);
                }, cancellationToken);
                return new ValueTask<int>(tcs.Task);
            }

            if (call == 3)
            {
                var source = new RacingCompleteOnRegisterSource(buffer, part2);
                return new ValueTask<int>(source, source.Version);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private sealed class RacingCompleteOnRegisterSource(Memory<byte> destination, byte[] payload)
            : IValueTaskSource<int>
        {
            private ManualResetValueTaskSourceCore<int> core;

            public short Version => core.Version;
            public int GetResult(short token) => core.GetResult(token);
            public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            {
                core.OnCompleted(continuation, state, token, flags);
                payload.CopyTo(destination);
                _ = Task.Run(() => core.SetResult(payload.Length));
            }
        }
    }

    private sealed class CancelingAfterBytesStream(byte[] firstChunk, byte[] secondChunk, CancellationTokenSource cancelTarget) : Stream
    {
        private int calls;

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
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if (call == 2)
            {
                secondChunk.CopyTo(buffer);
                cancelTarget.Cancel();
                return ValueTask.FromResult(secondChunk.Length);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class MutatingFallback(AsyncLocal<string?> ambient) : DecoderFallback
    {
        public override int MaxCharCount => 8;

        public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer(ambient);

        private sealed class Buffer(AsyncLocal<string?> ambient) : DecoderFallbackBuffer
        {
            private const string REPLACEMENT = "fallback";
            private int index;

            public override int Remaining => REPLACEMENT.Length - index;

            public override bool Fallback(byte[] bytesUnknown, int index)
            {
                ambient.Value = "mutated-decoder-fallback";
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                this.index = 0;
                return true;
            }

            public override char GetNextChar() => index < REPLACEMENT.Length ? REPLACEMENT[index++] : '\0';
            public override bool MovePrevious() { if (index == 0) return false; index--; return true; }
            public override void Reset() => index = 0;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_ReentrantAsyncLocalNotificationDuringCallbackUnwind_PreservesOuterOutcome()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertReentrantUnwindAsync(isFixedWidth: false, ct);
        await AssertReentrantUnwindAsync(isFixedWidth: true, ct);

        static async Task AssertReentrantUnwindAsync(bool isFixedWidth, CancellationToken token)
        {
            using var stream1 = new ManualCallbackStream(
                isFixedWidth ? "ROW1\n"u8.ToArray() : "a,b\n"u8.ToArray(),
                isFixedWidth ? "ROW2\n"u8.ToArray() : "1,2\n"u8.ToArray());
            using var stream2 = new ManualCallbackStream(
                isFixedWidth ? "FIRST\n"u8.ToArray() : "x,y\n"u8.ToArray(),
                isFixedWidth ? "SECOND\n"u8.ToArray() : "3,4\n"u8.ToArray());

            HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader? csv1 = null;
            HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader? csv2 = null;
            HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader? fw1 = null;
            HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader? fw2 = null;

            if (isFixedWidth)
            {
                fw1 = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(stream1, new FixedWidthReadOptions(), Encoding.UTF8, leaveOpen: true, initialBufferSize: 128);
                fw2 = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(stream2, new FixedWidthReadOptions(), Encoding.UTF8, leaveOpen: true, initialBufferSize: 128);
                Assert.True(await fw1.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.True(await fw2.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            }
            else
            {
                csv1 = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(stream1, new CsvReadOptions(), leaveOpen: true, initialBufferSize: 4096);
                csv2 = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(stream2, new CsvReadOptions(), leaveOpen: true, initialBufferSize: 4096);
                Assert.True(await csv1.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.True(await csv2.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            }

            try
            {
                int reentered = 0;
                var local = new AsyncLocal<int>(args =>
                {
                    if (args.ThreadContextChanged && args.CurrentValue == 222 && Interlocked.Exchange(ref reentered, 1) == 0)
                    {
                        // Synchronously completes reader2 on the same thread while reader1's CallbackScope finishes ExecutionContext.Run.
                        stream2.CompleteSuspendedRead();
                    }
                })
                {
                    Value = 111
                };
                ValueTask<bool> pending1 = isFixedWidth ? fw1!.MoveNextAsync(token) : csv1!.MoveNextAsync(token);
                ValueTask<bool> pending2 = isFixedWidth ? fw2!.MoveNextAsync(token) : csv2!.MoveNextAsync(token);
                Assert.False(pending1.IsCompleted);
                Assert.False(pending2.IsCompleted);

                await Task.Run(() =>
                {
                    local.Value = 222;
                    stream1.CompleteSuspendedRead();
                }, token).WaitAsync(TimeSpan.FromSeconds(5), token);

                Assert.Equal(1, Volatile.Read(ref reentered));
                Assert.True(await pending1.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.True(await pending2.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            }
            finally
            {
                if (csv1 is not null) await csv1.DisposeAsync();
                if (csv2 is not null) await csv2.DisposeAsync();
                if (fw1 is not null) await fw1.DisposeAsync();
                if (fw2 is not null) await fw2.DisposeAsync();
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_ConsumerSyncContextPostMutatingAmbientContext_DoesNotPolluteProducer()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();

        await AssertIsolatedPostAsync(isFixedWidth: false, ambient, ct);
        await AssertIsolatedPostAsync(isFixedWidth: true, ambient, ct);

        static async Task AssertIsolatedPostAsync(bool isFixedWidth, AsyncLocal<string?> ambient, CancellationToken token)
        {
            using var stream = new ManualCallbackStream(
                isFixedWidth ? "ROW1\n"u8.ToArray() : "a,b\n"u8.ToArray(),
                isFixedWidth ? "ROW2\n"u8.ToArray() : "1,2\n"u8.ToArray());

            HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader? csv = null;
            HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader? fw = null;
            if (isFixedWidth)
            {
                fw = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(stream, new FixedWidthReadOptions(), Encoding.UTF8, leaveOpen: true, initialBufferSize: 128);
                Assert.True(await fw.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            }
            else
            {
                csv = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(stream, new CsvReadOptions(), leaveOpen: true, initialBufferSize: 4096);
                Assert.True(await csv.MoveNextAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            }

            try
            {
                var mutatingConsumerSync = new MutatingPostSynchronizationContext(ambient);
                var continuationDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                SynchronizationContext? priorSync = SynchronizationContext.Current;
                ValueTask<bool> pending;
                SynchronizationContext.SetSynchronizationContext(mutatingConsumerSync);
                try
                {
                    ambient.Value = "consumer";
                    pending = isFixedWidth ? fw!.MoveNextAsync(token) : csv!.MoveNextAsync(token);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(priorSync);
                }

                Assert.False(pending.IsCompleted);
                var awaiter = pending.GetAwaiter(); // Keeps UseSchedulingContext so Post runs synchronously during SetResult.
                awaiter.UnsafeOnCompleted(() => continuationDone.TrySetResult());

                string? observedAmbientAfterComplete = null;
                SynchronizationContext? observedSyncAfterComplete = null;
                var producerSync = new SynchronizationContext();
                await Task.Run(() =>
                {
                    SynchronizationContext? saved = SynchronizationContext.Current;
                    SynchronizationContext.SetSynchronizationContext(producerSync);
                    try
                    {
                        ambient.Value = "producer";
                        stream.CompleteSuspendedRead();
                        observedAmbientAfterComplete = ambient.Value;
                        observedSyncAfterComplete = SynchronizationContext.Current;
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(saved);
                    }
                }, token).WaitAsync(TimeSpan.FromSeconds(5), token);

                Assert.Equal("producer", observedAmbientAfterComplete);
                Assert.Same(producerSync, observedSyncAfterComplete);
                await continuationDone.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.True(awaiter.GetResult());
            }
            finally
            {
                if (csv is not null) await csv.DisposeAsync();
                if (fw is not null) await fw.DisposeAsync();
            }
        }
    }

    private sealed class MutatingPostSynchronizationContext(AsyncLocal<string?> ambient) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            ambient.Value = "mutated-by-post";
            SetSynchronizationContext(new SynchronizationContext());
            d(state);
        }
    }

    private sealed class ManualCallbackStream(byte[] firstChunk, byte[] secondChunk) : Stream, IValueTaskSource<int>
    {
        private int calls;
        private ManualResetValueTaskSourceCore<int> core;
        private Memory<byte> destination;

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
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if (call == 2)
            {
                destination = buffer;
                core.Reset();
                return new ValueTask<int>(this, core.Version);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public void CompleteSuspendedRead()
        {
            secondChunk.CopyTo(destination);
            core.SetResult(secondChunk.Length);
        }

        public int GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(continuation, state, token, flags);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_SynchronousAbandonedReadDrain_IsolatesCallerExecutionAndSyncContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();
        var callerSync = new SynchronizationContext();
        SynchronizationContext? previousSync = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(callerSync);
        try
        {
            ambient.Value = "caller";

            // CSV synchronous drain during DisposeAsync and during retry MoveNextAsync.
            foreach (bool drainViaRetryMoveNext in new[] { false, true })
            {
                await using var stream = new SyncMutatingDrainStream("a,b\n"u8.ToArray(), ambient);
                await using var csv = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(
                    stream,
                    new CsvReadOptions(),
                    leaveOpen: true,
                    initialBufferSize: 4096);
                Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                stream.CompleteForSynchronousDrain();
                if (drainViaRetryMoveNext)
                {
                    Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                }

                await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(stream.GetResultInvokedDuringDrain);
                Assert.Equal("caller", ambient.Value);
                Assert.Same(callerSync, SynchronizationContext.Current);
            }

            // Fixed-width synchronous drain during Dispose, DisposeAsync, and retry MoveNextAsync.
            foreach (int mode in new[] { 0, 1, 2 })
            {
                await using var stream = new SyncMutatingDrainStream("ROW1\n"u8.ToArray(), ambient);
                await using var fw = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
                    stream,
                    new FixedWidthReadOptions { HasHeaderRow = false },
                    Encoding.UTF8,
                    leaveOpen: true,
                    initialBufferSize: 4096);
                Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                stream.CompleteForSynchronousDrain();
                if (mode == 2)
                {
                    Assert.False(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                }

                if (mode == 0)
                {
                    fw.Dispose();
                }
                else
                {
                    await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                }

                Assert.True(stream.GetResultInvokedDuringDrain);
                Assert.Equal("caller", ambient.Value);
                Assert.Same(callerSync, SynchronizationContext.Current);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSync);
        }
    }

    private sealed class SyncMutatingDrainStream(byte[] firstChunk, AsyncLocal<string?> ambient) : Stream, IValueTaskSource<int>
    {
        private int calls;
        private ManualResetValueTaskSourceCore<int> core;
        private bool mutateInGetResult;

        public bool GetResultInvokedDuringDrain { get; private set; }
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
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if (call == 2)
            {
                core.Reset();
                return new ValueTask<int>(this, core.Version);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public void CompleteForSynchronousDrain()
        {
            Volatile.Write(ref mutateInGetResult, true);
            core.SetResult(0);
        }

        public int GetResult(short token)
        {
            if (Volatile.Read(ref mutateInGetResult))
            {
                GetResultInvokedDuringDrain = true;
                ambient.Value = "mutated-in-drain";
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            }

            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("register-fault");
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task StreamReaders_CompletedIValueTaskSourceDispose_ConsumesResultAndIsolatesContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();
        var priorSync = SynchronizationContext.Current;
        var origSync = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(origSync);
        try
        {
            ambient.Value = "caller-csv-dispose";
            await using (var csvStream = new CompletedIValueTaskSourceDisposeStream("a,b\n"u8.ToArray(), ambient))
            {
                var csv = Csv.CreateAsyncStreamReader(csvStream, new CsvReadOptions(), leaveOpen: false);
                Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(csvStream.DisposeCalled);
                Assert.Equal(1, csvStream.GetResultCalls);
                Assert.Equal("caller-csv-dispose", ambient.Value);
                Assert.Same(origSync, SynchronizationContext.Current);
            }

            SynchronizationContext.SetSynchronizationContext(origSync);
            ambient.Value = "caller-fw-dispose";
            await using var fwStream = new CompletedIValueTaskSourceDisposeStream("ROW1\n"u8.ToArray(), ambient);
            var fw = FixedWidth.CreateAsyncStreamReader(fwStream, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8, leaveOpen: false);
            Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(fwStream.DisposeCalled);
            Assert.Equal(1, fwStream.GetResultCalls);
            Assert.Equal("caller-fw-dispose", ambient.Value);
            Assert.Same(origSync, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(priorSync);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_BufferedCommentDecoder_IsolatesCallerAndSetterContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<string?>();
        var priorSync = SynchronizationContext.Current;
        var origSync = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(origSync);
        try
        {
            byte[] payload = [(byte)'A', (byte)'B', (byte)'\n', 0x80, (byte)'c', (byte)'m', (byte)'\n', (byte)'C', (byte)'D', (byte)'\n'];
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            ambient.Value = "caller-comment";
            var observedInSetter = new List<string?>();
            var values = new List<string>();
            await using var enumerator = FixedWidth.Read<ContextCheckingRecord>()
                .WithEncoding(new AmbientMutatingCommentFallbackEncoding(ambient))
                .WithCommentCharacter('§')
                .Map(x => x.Name, f => f.Start(0).Length(2))
                .FromPipeReaderAsync(pipe.Reader, ct)
                .GetAsyncEnumerator(ct);

            ContextCheckingRecord.ObservedAmbient = value => observedInSetter.Add(ambient.Value);
            try
            {
                while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct))
                {
                    Assert.Equal("caller-comment", ambient.Value);
                    Assert.Same(origSync, SynchronizationContext.Current);
                    values.Add(enumerator.Current.Name);
                }
            }
            finally
            {
                ContextCheckingRecord.ObservedAmbient = null;
            }

            Assert.Equal(["AB", "CD"], values);
            Assert.Equal(["caller-comment", "caller-comment"], observedInSetter);
            Assert.Equal("caller-comment", ambient.Value);
            Assert.Same(origSync, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(priorSync);
        }
    }

    private sealed class ContextCheckingRecord
    {
        internal static Action<string>? ObservedAmbient;

        public string Name
        {
            get;
            set
            {
                ObservedAmbient?.Invoke(value);
                field = value;
            }
        } = string.Empty;
    }

    private sealed class AmbientMutatingCommentFallbackEncoding(AsyncLocal<string?> ambient)
        : Encoding(codePage: 0, EncoderFallback.ExceptionFallback, new CustomCommentFallback())
    {
        public override int GetByteCount(char[] chars, int index, int count) => throw new EncoderFallbackException();
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => throw new EncoderFallbackException();
        public override int GetCharCount(byte[] bytes, int index, int count) => count;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) => DecodeBytes(bytes, byteIndex, byteCount, chars, charIndex);
        public override int GetMaxByteCount(int charCount) => charCount;
        public override int GetMaxCharCount(int byteCount) => byteCount;
        public override Decoder GetDecoder() => new MutatingDecoder(ambient);

        private static int DecodeBytes(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            for (int i = 0; i < byteCount; i++)
            {
                byte b = bytes[byteIndex + i];
                chars[charIndex + i] = b == 0x80 ? '§' : (char)b;
            }

            return byteCount;
        }

        private sealed class MutatingDecoder(AsyncLocal<string?> ambient) : Decoder
        {
            public override int GetCharCount(byte[] bytes, int index, int count) => count;

            public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            {
                ambient.Value = "mutated-by-comment-decoder";
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                return DecodeBytes(bytes, byteIndex, byteCount, chars, charIndex);
            }
        }

        private sealed class CustomCommentFallback : DecoderFallback
        {
            public override int MaxCharCount => 1;
            public override DecoderFallbackBuffer CreateFallbackBuffer() => throw new NotSupportedException();
        }
    }

    private sealed class CompletedIValueTaskSourceDisposeStream(byte[] payload, AsyncLocal<string?> ambient)
        : Stream, IValueTaskSource
    {
        private int offset;
        private int getResultCalls;
        private ManualResetValueTaskSourceCore<bool> core;

        public bool DisposeCalled { get; private set; }
        public int GetResultCalls => Volatile.Read(ref getResultCalls);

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
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int remaining = payload.Length - offset;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            int toCopy = Math.Min(remaining, buffer.Length);
            payload.AsSpan(offset, toCopy).CopyTo(buffer.Span);
            offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask DisposeAsync()
        {
            DisposeCalled = true;
            ambient.Value = "mutated-in-dispose-async";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            core.Reset();
            core.SetResult(true);
            return new ValueTask(this, core.Version);
        }

        public void GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            ambient.Value = "mutated-in-dispose-get-result";
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            _ = core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("Should not register continuation on already-completed DisposeAsync.");
    }
}
