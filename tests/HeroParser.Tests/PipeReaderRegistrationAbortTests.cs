using System.Buffers;
using System.Diagnostics.Tracing;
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
/// <summary>
/// Awaiter registration fault, abort-drain, and retry preservation tests for <see cref="PipeReader"/> pipelines.
/// </summary>
public class PipeReaderRegistrationAbortTests
{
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

        using var seqPipe = new QueuedThenThrowOnCompletedPipeReader("a,b\n"u8.ToArray());
        var seqReader = Csv.CreatePipeSequenceReader(seqPipe);
        ValueTask<bool> pendingSeqMove = seqReader.MoveNextAsync(ct);

        var seqEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await pendingSeqMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("oncompleted-after-queue", seqEx.Message);

        await seqReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, seqPipe.GetResultCalls);

        seqPipe.ReleaseQueuedCallback();
        await seqPipe.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await WaitForCallsAsync(() => seqPipe.GetResultCalls, 1, ct);
        Assert.Equal(1, seqPipe.GetResultCalls);
        Assert.Equal(0, seqPipe.AdvanceCalls);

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
            await WaitForCallsAsync(() => pipe.GetResultCalls, getResultBeforeRelease + 1, token);
            Assert.Equal(getResultBeforeRelease + 1, pipe.GetResultCalls);
            if (completesPipeOnDispose)
            {
                Assert.Equal(0, pipe.AdvanceCalls);
            }
            else
            {
                await WaitForCallsAsync(() => pipe.AdvanceCalls, 1, token);
                Assert.Equal(1, pipe.AdvanceCalls);
            }
        }

        // The library's background poll can drain the read instead of the callback, and can still be
        // doing so when the callback has returned.
        static async Task WaitForCallsAsync(Func<int> calls, int expected, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (calls() < expected && DateTime.UtcNow < deadline)
            {
                await Task.Delay(1, token);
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

    private sealed class ThrowingPostSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => throw new InvalidOperationException("sync-post-failed");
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
        private readonly TaskCompletionSource interceptedReadDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int registrationAttempts;
        private int interceptRead = 1;
        private int interceptedReadActive;
        private bool disposed;

        public async Task DeliverDelayedReadAsync(CancellationToken token)
        {
            await innerPipe.Writer.WriteAsync(payload, token);
            await innerPipe.Writer.CompleteAsync();

            if (throwOnlyFirstRegistration)
            {
                await interceptedReadDrained.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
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
                Volatile.Write(ref interceptedReadActive, 1);
                ValueTask<ReadResult> innerRead = innerPipe.Reader.ReadAsync(cancellationToken);
                return new ValueTask<ReadResult>(new InterceptingSource(this, innerRead), token: 0);
            }

            return innerPipe.Reader.ReadAsync(cancellationToken);
        }

        public override void AdvanceTo(SequencePosition consumed)
        {
            innerPipe.Reader.AdvanceTo(consumed);
            if (Interlocked.Exchange(ref interceptedReadActive, 0) == 1)
            {
                interceptedReadDrained.TrySetResult();
            }
        }

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            innerPipe.Reader.AdvanceTo(consumed, examined);
            if (Interlocked.Exchange(ref interceptedReadActive, 0) == 1)
            {
                interceptedReadDrained.TrySetResult();
            }
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => innerPipe.Reader.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => innerPipe.Reader.CompleteAsync(exception);

        private sealed class InterceptingSource(ThrowBeforeRegisterRealPipeReader owner, ValueTask<ReadResult> innerRead)
            : IValueTaskSource<ReadResult>
        {
            private readonly ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter innerAwaiter =
                innerRead.ConfigureAwait(false).GetAwaiter();

            public ReadResult GetResult(short token)
                => innerAwaiter.GetResult();

            public ValueTaskSourceStatus GetStatus(short token)
                => innerAwaiter.IsCompleted ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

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
        private int scheduledCompletionForCall;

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
            int call = Volatile.Read(ref readCalls);
            if (Interlocked.Exchange(ref scheduledCompletionForCall, call) != call)
            {
                core.OnCompleted(continuation, state, token, flags);
                if (call == 1)
                {
                    CallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false)));
                }
                else
                {
                    DrainCallbackTask = Task.Run(() => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: true, isCompleted: false)));
                }
            }

            if (call == 1)
            {
                if (!secondReadEntered.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Timed out waiting for second pending read.");
                }

                throw new InvalidOperationException("oncompleted-after-second-read");
            }

            throw new InvalidOperationException("drain-oncompleted-failed");
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_OnCompletedQueuesCallbackThenThrows_RetainsBufferLeaseUntilDrained()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. FixedWidthAsyncStreamReader steady-state refill path.
        using (var stream = new QueuedThenThrowReadStream("ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray(), throwOnReadNumber: 2))
        {
            await using var reader = FixedWidth.CreateAsyncStreamReader(stream, leaveOpen: true);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", reader.Current.RawRecord.ToString());

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-oncompleted-after-queue", ex.Message);

            // While pending read #2 has not completed, retry is rejected and destination buffer stays leased across DisposeAsync.
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            FieldInfo? byteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
                .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(byteBufferField);

            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(byteBufferField.GetValue(reader));

            stream.ReleaseQueuedCallback();
            await stream.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

            await SpinWaitUntilAsync(() => byteBufferField.GetValue(reader) is null, ct);
            Assert.True(stream.SecondWriteWasNonZeroBeforeClear);
        }

        // 2. FixedWidthAsyncStreamReader initial/BOM refill path.
        using (var stream = new QueuedThenThrowReadStream("ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray(), throwOnReadNumber: 1))
        {
            await using var reader = FixedWidth.CreateAsyncStreamReader(stream, leaveOpen: true);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-oncompleted-after-queue", ex.Message);

            FieldInfo? byteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
                .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(byteBufferField);

            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(byteBufferField.GetValue(reader));

            stream.ReleaseQueuedCallback();
            await stream.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

            await SpinWaitUntilAsync(() => byteBufferField.GetValue(reader) is null, ct);
            Assert.True(stream.SecondWriteWasNonZeroBeforeClear);
        }

        // 3. CsvAsyncStreamReader refill path.
        using (var stream = new QueuedThenThrowReadStream("a,b\n"u8.ToArray(), "1,2\n"u8.ToArray(), throwOnReadNumber: 2))
        {
            await using var reader = Csv.CreateAsyncStreamReader(stream, leaveOpen: true);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-oncompleted-after-queue", ex.Message);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            FieldInfo? bufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
                .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(bufferField);

            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(bufferField.GetValue(reader));

            stream.ReleaseQueuedCallback();
            await stream.CallbackTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

            await SpinWaitUntilAsync(() => bufferField.GetValue(reader) is null, ct);
            Assert.True(stream.SecondWriteWasNonZeroBeforeClear);
        }

        static async Task SpinWaitUntilAsync(Func<bool> condition, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for deferred buffer lease release.");
                await Task.Delay(5, token);
            }
        }
    }

    private sealed class QueuedThenThrowReadStream(byte[] firstChunk, byte[] secondChunk, int throwOnReadNumber)
        : Stream, IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> core;
        private readonly ManualResetEventSlim releaseCallback = new(false);
        private int readCalls;
        private Memory<byte> activeDestination;

        public Task CallbackTask { get; private set; } = Task.CompletedTask;
        public bool SecondWriteWasNonZeroBeforeClear { get; private set; }

        public void ReleaseQueuedCallback() => releaseCallback.Set();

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
            int call = Interlocked.Increment(ref readCalls);
            if (call != throwOnReadNumber)
            {
                if (call == 1)
                {
                    firstChunk.CopyTo(buffer);
                    return ValueTask.FromResult(firstChunk.Length);
                }

                return ValueTask.FromResult(0);
            }

            activeDestination = buffer;
            core.Reset();
            return new ValueTask<int>(this, core.Version);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public int GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            CallbackTask = Task.Run(() =>
            {
                releaseCallback.Wait(TimeSpan.FromSeconds(5));
                secondChunk.CopyTo(activeDestination);
                SecondWriteWasNonZeroBeforeClear = activeDestination.Span[0] != 0;
                core.SetResult(secondChunk.Length);
            });

            throw new InvalidOperationException("stream-oncompleted-after-queue");
        }

        protected override void Dispose(bool disposing)
        {
            releaseCallback.Set();
            releaseCallback.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_OnCompletedFaultsAfterCallbackActiveOrStaleDelayedCallback_PreservesBytesAndIsolatesNextRead()
    {
        var ct = TestContext.Current.CancellationToken;

        // Part A: Registration throws after callback has already entered GetResult (HANDOFF_ABORT_REQUESTED); bytes read must be preserved.
        using (var csvAbortStream = new RacingAbortReadStream([], "he"u8.ToArray(), "llo\n"u8.ToArray(), abortReadNumber: 1))
        {
            await using var reader = Csv.CreateAsyncStreamReader(csvAbortStream, leaveOpen: true);
            Task<bool> firstAttempt = reader.MoveNextAsync(ct).AsTask();
            Assert.True(csvAbortStream.CallbackEnteredGetResult.Wait(TimeSpan.FromSeconds(5), ct));
            csvAbortStream.AllowGetResultReturn();

            var ex = await Assert.ThrowsAsync<IOException>(() => firstAttempt.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("registration failed after entering callback", ex.Message);

            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("hello", reader.Current[0].ToString());
            Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        using (var fwInitStream = new RacingAbortReadStream([], "he"u8.ToArray(), "llo\n"u8.ToArray(), abortReadNumber: 1))
        {
            await using var reader = FixedWidth.CreateAsyncStreamReader(fwInitStream, leaveOpen: true);
            Task<bool> firstAttempt = reader.MoveNextAsync(ct).AsTask();
            Assert.True(fwInitStream.CallbackEnteredGetResult.Wait(TimeSpan.FromSeconds(5), ct));
            fwInitStream.AllowGetResultReturn();

            var ex = await Assert.ThrowsAsync<IOException>(() => firstAttempt.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("registration failed after entering callback", ex.Message);

            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("hello", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        using (var fwSteadyStream = new RacingAbortReadStream("x\n"u8.ToArray(), "he"u8.ToArray(), "llo\n"u8.ToArray(), abortReadNumber: 2))
        {
            await using var reader = FixedWidth.CreateAsyncStreamReader(fwSteadyStream, leaveOpen: true);
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("x", reader.Current.RawRecord.ToString());

            Task<bool> secondAttempt = reader.MoveNextAsync(ct).AsTask();
            Assert.True(fwSteadyStream.CallbackEnteredGetResult.Wait(TimeSpan.FromSeconds(5), ct));
            fwSteadyStream.AllowGetResultReturn();

            var ex = await Assert.ThrowsAsync<IOException>(() => secondAttempt.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("registration failed after entering callback", ex.Message);

            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("hello", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // Part B: Stale delayed callback from abandoned read 1 must never touch read 2's awaiter across retry.
        await AssertStaleDelayedCallbackDoesNotConsumeRetryReadAsync(
            warmupPrefix: [],
            targetReadNumber: 1,
            stream => Csv.CreateAsyncStreamReader(stream, leaveOpen: true),
            async r =>
            {
                Assert.True(await r.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                return r.Current[0].ToString();
            },
            r => r.MoveNextAsync(ct).AsTask(),
            r => r.DisposeAsync().AsTask(),
            ct);

        await AssertStaleDelayedCallbackDoesNotConsumeRetryReadAsync(
            warmupPrefix: [],
            targetReadNumber: 1,
            stream => FixedWidth.CreateAsyncStreamReader(stream, leaveOpen: true),
            async r =>
            {
                Assert.True(await r.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                return r.Current.RawRecord.ToString();
            },
            r => r.MoveNextAsync(ct).AsTask(),
            r => r.DisposeAsync().AsTask(),
            ct);

        await AssertStaleDelayedCallbackDoesNotConsumeRetryReadAsync(
            warmupPrefix: "x\n"u8.ToArray(),
            targetReadNumber: 2,
            stream => FixedWidth.CreateAsyncStreamReader(stream, leaveOpen: true),
            async r =>
            {
                Assert.True(await r.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("x", r.Current.RawRecord.ToString());
                return null!;
            },
            r => r.MoveNextAsync(ct).AsTask(),
            r => r.DisposeAsync().AsTask(),
            ct,
            extractCurrentAfterRetry: r => r.Current.RawRecord.ToString());

        static async Task AssertStaleDelayedCallbackDoesNotConsumeRetryReadAsync<TReader>(
            byte[] warmupPrefix,
            int targetReadNumber,
            Func<Stream, TReader> createReader,
            Func<TReader, Task<string>> warmupOrReadRow,
            Func<TReader, Task<bool>> moveNext,
            Func<TReader, Task> disposeAsync,
            CancellationToken token,
            Func<TReader, string>? extractCurrentAfterRetry = null)
        {
            using var stream = new TwoManualReadStream(warmupPrefix, "he"u8.ToArray(), "llo\n"u8.ToArray(), targetReadNumber);
            TReader reader = createReader(stream);
            try
            {
                if (warmupPrefix.Length > 0)
                {
                    _ = await warmupOrReadRow(reader);
                }

                var firstEx = await Assert.ThrowsAsync<IOException>(() => moveNext(reader).WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.Equal("first read registered a callback and threw", firstEx.Message);

                // First read finishes without invoking its saved stale callback yet.
                stream.FirstSource.Complete(invoke: false);

                // Retry drains read 1 ("he") and suspends waiting on pending read 2 ("llo\n").
                Task<bool> retryTask = moveNext(reader);
                Assert.True(stream.SecondReadStarted.Wait(TimeSpan.FromSeconds(5), token));
                Assert.False(retryTask.IsCompleted);

                // Delayed stale callback from read 1 fires now while read 2 is still pending; must be ignored cleanly.
                stream.FirstSource.InvokeStaleCallback();
                Assert.False(retryTask.IsCompleted);

                // Now complete read 2; retry must return true with combined "hello".
                stream.SecondSource.Complete(invoke: true);
                Assert.True(await retryTask.WaitAsync(TimeSpan.FromSeconds(5), token));
                if (extractCurrentAfterRetry is not null)
                {
                    Assert.Equal("hello", extractCurrentAfterRetry(reader));
                }
                else
                {
                    string row = reader switch
                    {
                        HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader csv => csv.Current[0].ToString(),
                        HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader fw => fw.Current.RawRecord.ToString(),
                        _ => throw new InvalidOperationException()
                    };
                    Assert.Equal("hello", row);
                }

                Assert.False(await moveNext(reader).WaitAsync(TimeSpan.FromSeconds(5), token));
            }
            finally
            {
                await disposeAsync(reader).WaitAsync(TimeSpan.FromSeconds(5), token);
            }
        }
    }

    private sealed class RacingAbortReadStream(byte[] prefix, byte[] part1, byte[] part2, int abortReadNumber)
        : Stream, IValueTaskSource<int>
    {
        private readonly ManualResetEventSlim allowGetResultReturn = new(false);
        private int calls;
        private Action<object?>? pendingContinuation;
        private object? pendingState;
        private int resultLength;

        public ManualResetEventSlim CallbackEnteredGetResult { get; } = new(false);

        public void AllowGetResultReturn() => allowGetResultReturn.Set();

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
            if (call < abortReadNumber)
            {
                prefix.CopyTo(buffer);
                return ValueTask.FromResult(prefix.Length);
            }

            if (call == abortReadNumber)
            {
                part1.CopyTo(buffer);
                resultLength = part1.Length;
                return new ValueTask<int>(this, 0);
            }

            if (call == abortReadNumber + 1)
            {
                part2.CopyTo(buffer);
                return ValueTask.FromResult(part2.Length);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public int GetResult(short token)
        {
            CallbackEnteredGetResult.Set();
            if (!allowGetResultReturn.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release GetResult.");
            }

            return resultLength;
        }

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            pendingContinuation = continuation;
            pendingState = state;
            _ = Task.Run(() => pendingContinuation(pendingState));
            if (!CallbackEnteredGetResult.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for callback to enter GetResult.");
            }

            throw new IOException("registration failed after entering callback");
        }

        protected override void Dispose(bool disposing)
        {
            CallbackEnteredGetResult.Set();
            allowGetResultReturn.Set();
            CallbackEnteredGetResult.Dispose();
            allowGetResultReturn.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class TwoManualReadStream(byte[] prefix, byte[] part1, byte[] part2, int targetReadNumber) : Stream
    {
        private int calls;

        public ManualReadSource FirstSource { get; } = new(part1, throwOnRegister: true);
        public ManualReadSource SecondSource { get; } = new(part2, throwOnRegister: false);
        public ManualResetEventSlim SecondReadStarted { get; } = new(false);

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
            if (call < targetReadNumber)
            {
                prefix.CopyTo(buffer);
                return ValueTask.FromResult(prefix.Length);
            }

            if (call == targetReadNumber)
            {
                return FirstSource.Start(buffer);
            }

            if (call == targetReadNumber + 1)
            {
                ValueTask<int> second = SecondSource.Start(buffer);
                SecondReadStarted.Set();
                return second;
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            SecondReadStarted.Dispose();
            base.Dispose(disposing);
        }

        public sealed class ManualReadSource(byte[] payload, bool throwOnRegister) : IValueTaskSource<int>
        {
            private Action<object?>? callback;
            private object? state;
            private Memory<byte> destination;
            private volatile bool completed;

            public ValueTask<int> Start(Memory<byte> dst)
            {
                destination = dst;
                return new ValueTask<int>(this, 0);
            }

            public void Complete(bool invoke)
            {
                payload.CopyTo(destination);
                completed = true;
                if (invoke)
                {
                    callback!(state);
                }
            }

            public void InvokeStaleCallback() => callback!(state);

            public int GetResult(short token)
                => completed ? payload.Length : throw new InvalidOperationException("GetResult invoked on still-pending second read");

            public ValueTaskSourceStatus GetStatus(short token)
                => completed ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            {
                if (callback is not null)
                {
                    throw new InvalidOperationException("already registered");
                }

                callback = continuation;
                this.state = state;
                if (throwOnRegister)
                {
                    throw new IOException("first read registered a callback and threw");
                }
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthAsyncStreamReader_CapFallbackAfterInlineCallbackOnCompletedThrows_CompletesOnceAndStaysUsable()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] capLine = new byte[128];
        Array.Fill(capLine, (byte)'a');

        using var stream = new InlineCapFallbackThrowStream("x\n"u8.ToArray(), capLine, "\nnext\n"u8.ToArray());
        await using var reader = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
            stream,
            new FixedWidthReadOptions(),
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 128);

        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("x", reader.Current.RawRecord.ToString());

        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(new('a', 128), reader.Current.RawRecord.ToString());

        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("next", reader.Current.RawRecord.ToString());

        Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvAsyncStreamReader_BufferedFastPathRaceWithDisposeAsync_NeverThrowsNullReference()
    {
        var ct = TestContext.Current.CancellationToken;
        var sb = new StringBuilder();
        for (int i = 0; i < 64; i++)
        {
            sb.Append(i).Append(",value\n");
        }

        byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
        for (int round = 0; round < 200; round++)
        {
            using var stream = new MemoryStream(payload, writable: false);
            var reader = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(
                stream,
                new CsvReadOptions(),
                leaveOpen: true,
                initialBufferSize: 4096);

            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            using var gate = new Barrier(2);
            Task moveTask = Task.Run(async () =>
            {
                gate.SignalAndWait(ct);
                try
                {
                    await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }, ct);

            Task disposeTask = Task.Run(async () =>
            {
                gate.SignalAndWait(ct);
                await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }, ct);

            await Task.WhenAll(moveTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeAndStreamReaders_InlineContinuationNextMoveBeforeGetResult_RejectedUntilConsumed()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertPipeGateHeldUntilGetResultAsync(
            "{\"k\":1}\n"u8.ToArray(),
            "{\"k\":2}\n"u8.ToArray(),
            (r, token) => Jsonl.ReadLinesAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            line =>
            {
                Assert.Equal("{\"k\":2}", line.ToString());
                Assert.Equal(2, line.LineNumber);
            },
            ct);

        await AssertPipeGateHeldUntilGetResultAsync(
            "a,b\n"u8.ToArray(),
            "c,d\n"u8.ToArray(),
            (r, token) => Csv.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row =>
            {
                Assert.Equal("c", row[0].ToString());
                Assert.Equal(2, row.RowNumber);
            },
            ct);

        await AssertPipeGateHeldUntilGetResultAsync(
            "ROW1\n"u8.ToArray(),
            "ROW2\n"u8.ToArray(),
            (r, token) => FixedWidth.ReadFromPipeReaderAsync(r, cancellationToken: token).GetAsyncEnumerator(token),
            row =>
            {
                Assert.Equal("ROW2", row.ToDecodedString());
                Assert.Equal(2, row.RecordNumber);
            },
            ct);

        {
            var seqPipe = new ManualPipeReader(firstSyncChunk: null, "c,d\n"u8.ToArray());
            await using var seqReader = Csv.CreatePipeSequenceReader(seqPipe);
            Exception? prematureEx = await RunPrematureNextBeforeGetResultAsync(
                () => seqReader.MoveNextAsync(ct),
                () => seqReader.MoveNextAsync(ct),
                () => seqPipe.DeliverSuspended(isCompleted: true),
                ct);
            Assert.IsType<NotSupportedException>(prematureEx);
            Assert.Equal("c", seqReader.Current[0].ToString());
            Assert.Equal(1, seqReader.Current.RowNumber);
            Assert.False(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        {
            using var csvStream = new ManualAsyncStream("a,b\n"u8.ToArray(), "c,d\n"u8.ToArray());
            await using var csvReader = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(
                csvStream,
                new CsvReadOptions(),
                leaveOpen: true,
                initialBufferSize: 4096);
            Assert.True(await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Exception? prematureEx = await RunPrematureNextBeforeGetResultAsync(
                () => csvReader.MoveNextAsync(ct),
                () => csvReader.MoveNextAsync(ct),
                csvStream.CompletePendingRead,
                ct);
            Assert.IsType<InvalidOperationException>(prematureEx);
            Assert.Equal("c", csvReader.Current[0].ToString());
            Assert.False(await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        {
            using var fwStream = new ManualAsyncStream("ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray());
            await using var fwReader = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
                fwStream,
                new FixedWidthReadOptions(),
                Encoding.UTF8,
                leaveOpen: true,
                initialBufferSize: 128);
            Assert.True(await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Exception? prematureEx = await RunPrematureNextBeforeGetResultAsync(
                () => fwReader.MoveNextAsync(ct),
                () => fwReader.MoveNextAsync(ct),
                fwStream.CompletePendingRead,
                ct);
            Assert.IsType<InvalidOperationException>(prematureEx);
            Assert.Equal("ROW2", fwReader.Current.RawRecord.ToString());
            Assert.False(await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        static async Task AssertPipeGateHeldUntilGetResultAsync<T>(
            byte[] firstChunk,
            byte[] secondChunk,
            Func<PipeReader, CancellationToken, IAsyncEnumerator<T>> createEnumerator,
            Action<T> assertCurrentAfterPremature,
            CancellationToken token)
        {
            var pipe = new ManualPipeReader(firstChunk, secondChunk);
            await using var enumerator = createEnumerator(pipe, token);
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            Exception? prematureEx = await RunPrematureNextBeforeGetResultAsync(
                () => enumerator.MoveNextAsync(),
                () => enumerator.MoveNextAsync(),
                () => pipe.DeliverSuspended(isCompleted: true),
                token);
            Assert.IsType<NotSupportedException>(prematureEx);
            assertCurrentAfterPremature(enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
        }

        static async Task<Exception?> RunPrematureNextBeforeGetResultAsync(
            Func<ValueTask<bool>> startFirst,
            Func<ValueTask<bool>> startPrematureSecond,
            Action completeProducer,
            CancellationToken token)
        {
            ValueTask<bool> pending = startFirst();
            Assert.False(pending.IsCompleted);

            var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var awaiter = pending.ConfigureAwait(false).GetAwaiter();
            awaiter.UnsafeOnCompleted(() =>
            {
                Exception? captured = null;
                try
                {
                    ValueTask<bool> second = startPrematureSecond();
                    _ = second.GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    captured = ex;
                }

                bool hasRow = awaiter.GetResult();
                done.TrySetResult(hasRow ? captured : new InvalidOperationException("Expected true from first MoveNextAsync."));
            });

            completeProducer();
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
    }

    private sealed class InlineCapFallbackThrowStream(byte[] firstChunk, byte[] capChunk, byte[] tailChunk)
        : Stream, IValueTaskSource<int>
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

            if (call == 3)
            {
                int toCopy = Math.Min(buffer.Length, tailChunk.Length);
                tailChunk.AsMemory(0, toCopy).CopyTo(buffer);
                return ValueTask.FromResult(toCopy);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public int GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            int toCopy = Math.Min(destination.Length, capChunk.Length);
            capChunk.AsMemory(0, toCopy).CopyTo(destination);
            core.SetResult(toCopy);
            throw new InvalidOperationException("inline-cap-after-callback");
        }
    }

    private sealed class ManualPipeReader(byte[]? firstSyncChunk, byte[] suspendedChunk) : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int reads;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref reads);
            if (call == 1 && firstSyncChunk is not null)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(firstSyncChunk), isCanceled: false, isCompleted: false));
            }

            int suspendedCall = firstSyncChunk is not null ? 2 : 1;
            if (call == suspendedCall)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public void DeliverSuspended(bool isCompleted)
            => core.SetResult(new ReadResult(new ReadOnlySequence<byte>(suspendedChunk), isCanceled: false, isCompleted: isCompleted));

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class ManualAsyncStream(byte[] firstChunk, byte[] secondChunk) : Stream, IValueTaskSource<int>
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

        public void CompletePendingRead()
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
    public async Task CsvAsyncStreamReader_DisposeRacesAbortedDeferredRow_ReturnsPooledBuffer()
    {
        var ct = TestContext.Current.CancellationToken;
        FieldInfo? bufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(bufferField);

        await using var stream = new AbortedDeferredRowStream(ct);
        var csv = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(
            stream,
            new CsvReadOptions(),
            leaveOpen: true,
            initialBufferSize: 4096);

        Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("a", csv.Current[0].ToString());

        ValueTask<bool> pending = csv.MoveNextAsync(ct);
        stream.AllowGetResultReturn();

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waitCts.CancelAfter(TimeSpan.FromSeconds(5));
        while (!pending.IsCompleted)
        {
            waitCts.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        Assert.Null(bufferField.GetValue(csv));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task ValueTaskSources_PollingGetResultDuringSignalCompletion_ReallocatesWithoutHanging()
    {
        var ct = TestContext.Current.CancellationToken;
        const int iterations = 16;

        for (int i = 0; i < iterations; i++)
        {
            // CsvAsyncStreamReader
            {
                await using var stream = new ManualAsyncStream("a,b\n"u8.ToArray(), "c,d\n"u8.ToArray());
                await using var csv = HeroParser.Csv.CreateAsyncStreamReader(stream, new CsvReadOptions(), leaveOpen: true);
                Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                ValueTask<bool> pending = csv.MoveNextAsync(ct);
                Task completeTask = Task.Run(stream.CompletePendingRead, ct);
                SpinUntilCompleted(pending, ct);
                Assert.True(await pending);
                Assert.Equal("c", csv.Current[0].ToString());
                Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await completeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // FixedWidthAsyncStreamReader
            {
                await using var stream = new ManualAsyncStream("ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray());
                await using var fw = FixedWidth.CreateAsyncStreamReader(stream, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8, leaveOpen: true);
                Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                ValueTask<bool> pending = fw.MoveNextAsync(ct);
                Task completeTask = Task.Run(stream.CompletePendingRead, ct);
                SpinUntilCompleted(pending, ct);
                Assert.True(await pending);
                Assert.Equal("ROW2", fw.Current.RawRecord.ToString());
                Assert.False(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await completeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // CsvPipeSequenceReader
            {
                var pipe = new ManualPipeReader("a,b\n"u8.ToArray(), "c,d\n"u8.ToArray());
                await using var seq = Csv.CreatePipeSequenceReader(pipe, new CsvReadOptions());
                Assert.True(await seq.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                ValueTask<bool> pending = seq.MoveNextAsync(ct);
                Task completeTask = Task.Run(() => pipe.DeliverSuspended(isCompleted: true), ct);
                SpinUntilCompleted(pending, ct);
                Assert.True(await pending);
                Assert.Equal("c", seq.Current[0].ToString());
                Assert.False(await seq.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await completeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // Csv.ReadFromPipeReaderAsync
            {
                var pipe = new ManualPipeReader("a,b\n"u8.ToArray(), "c,d\n"u8.ToArray());
                await using var enumerator = Csv.ReadFromPipeReaderAsync(pipe, new CsvReadOptions(), ct).GetAsyncEnumerator(ct);
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                ValueTask<bool> pending = enumerator.MoveNextAsync();
                Task completeTask = Task.Run(() => pipe.DeliverSuspended(isCompleted: true), ct);
                SpinUntilCompleted(pending, ct);
                Assert.True(await pending);
                Assert.Equal("c", enumerator.Current[0].ToString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await completeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // FixedWidth.ReadFromPipeReaderAsync
            {
                var pipe = new ManualPipeReader("ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray());
                await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(pipe, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                ValueTask<bool> pending = enumerator.MoveNextAsync();
                Task completeTask = Task.Run(() => pipe.DeliverSuspended(isCompleted: true), ct);
                SpinUntilCompleted(pending, ct);
                Assert.True(await pending);
                Assert.Equal("ROW2", enumerator.Current.ToDecodedString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await completeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // Jsonl.ReadLinesAsync
            {
                var pipe = new ManualPipeReader("{\"k\":1}\n"u8.ToArray(), "{\"k\":2}\n"u8.ToArray());
                await using var enumerator = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                ValueTask<bool> pending = enumerator.MoveNextAsync();
                Task completeTask = Task.Run(() => pipe.DeliverSuspended(isCompleted: true), ct);
                SpinUntilCompleted(pending, ct);
                Assert.True(await pending);
                Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
                Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await completeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
        }

        static void SpinUntilCompleted(ValueTask<bool> valueTask, CancellationToken token)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!valueTask.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                if (sw.Elapsed > TimeSpan.FromSeconds(5))
                {
                    throw new TimeoutException("Timed out waiting for polled ValueTask completion.");
                }

                Thread.SpinWait(1);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_RetryWhileAbandonedCallbackPausedBeforeAdvance_WaitsWithoutClosingPipe()
    {
        var ct = TestContext.Current.CancellationToken;

        // Subcase A: Callback is paused inside DrainAndMarkAborted (AdvanceTo) while caller retries MoveNextAsync.
        await AssertPausedDrainRetryAsync(
            "a,b\n"u8.ToArray(),
            "c,d\n"u8.ToArray(),
            p =>
            {
                var reader = Csv.CreatePipeSequenceReader(p, new CsvReadOptions());
                void AssertRow2()
                {
                    Assert.Equal("c", reader.Current[0].ToString());
                    Assert.Equal(2, reader.Current.RowNumber);
                }

                (IAsyncDisposable, Func<CancellationToken, ValueTask<bool>>, Action) result = (reader, reader.MoveNextAsync, AssertRow2);
                return result;
            },
            ct);

        await AssertPausedDrainRetryAsync(
            "ROW1\n"u8.ToArray(),
            "ROW2\n"u8.ToArray(),
            p =>
            {
                var enumerator = FixedWidth.ReadFromPipeReaderAsync(p, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
                ValueTask<bool> MoveNext(CancellationToken _) => enumerator.MoveNextAsync();
                void AssertRow2()
                {
                    Assert.Equal("ROW2", enumerator.Current.ToDecodedString());
                    Assert.Equal(2, enumerator.Current.RecordNumber);
                }

                (IAsyncDisposable, Func<CancellationToken, ValueTask<bool>>, Action) result = (enumerator, MoveNext, AssertRow2);
                return result;
            },
            ct);

        await AssertPausedDrainRetryAsync(
            "{\"k\":1}\n"u8.ToArray(),
            "{\"k\":2}\n"u8.ToArray(),
            p =>
            {
                var enumerator = Jsonl.ReadLinesAsync(p, cancellationToken: ct).GetAsyncEnumerator(ct);
                ValueTask<bool> MoveNext(CancellationToken _) => enumerator.MoveNextAsync();
                void AssertRow2()
                {
                    Assert.Equal("{\"k\":2}", enumerator.Current.ToString());
                    Assert.Equal(2, enumerator.Current.LineNumber);
                }

                (IAsyncDisposable, Func<CancellationToken, ValueTask<bool>>, Action) result = (enumerator, MoveNext, AssertRow2);
                return result;
            },
            ct);

        // Subcase B: FixedWidth premature retry while HANDOFF_ABORT_DELAYED_DRAIN is still pending does not lose abort state.
        {
            using var pipe = new PausedDrainPipeReader("ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray(), ct);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(pipe, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(0, pipe.CompleteCalls);

            await pipe.CompleteAbandonedReadAndWaitAsync(pauseInAdvance: false);
            Assert.Equal(0, pipe.CompleteCalls);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", enumerator.Current.ToDecodedString());
            Assert.Equal(2, enumerator.Current.RecordNumber);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        static async Task AssertPausedDrainRetryAsync(
            byte[] firstChunk,
            byte[] thirdChunk,
            Func<PipeReader, (IAsyncDisposable Reader, Func<CancellationToken, ValueTask<bool>> MoveNext, Action AssertRow2)> create,
            CancellationToken token)
        {
            using var pipe = new PausedDrainPipeReader(firstChunk, thirdChunk, token);
            var (reader, moveNext, assertRow2) = create(pipe);
            await using var disposable = reader;

            Assert.True(await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            // Second read registration faults on first OnCompleted, registers drain callback on retry, and enters HANDOFF_ABORT_DELAYED_DRAIN.
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            Task drainTask = pipe.CompleteAbandonedReadAndWaitAsync(pauseInAdvance: true);
            pipe.WaitUntilDrainEnteredAdvance();

            ValueTask<bool> retryTask = moveNext(token);
            Assert.False(retryTask.IsCompleted);
            Assert.Equal(0, pipe.CompleteCalls);

            pipe.ReleaseDrainAdvance();
            await drainTask.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.True(await retryTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            assertRow2();
            Assert.Equal(0, pipe.CompleteCalls);
            Assert.False(await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_SecondReadAbortDrainGetResultOrAdvanceThrows_ConsumesAwaiterOnce()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool throwInAdvance in new[] { false, true })
        {
            await AssertSingleGetResultConsumeAsync(
                "a,b\n"u8.ToArray(),
                p =>
                {
                    var reader = Csv.CreatePipeSequenceReader(p, new CsvReadOptions());
                    return (reader, token => reader.MoveNextAsync(token));
                },
                throwInAdvance,
                ct);

            await AssertSingleGetResultConsumeAsync(
                "ROW1\n"u8.ToArray(),
                p =>
                {
                    var enumerator = FixedWidth.ReadFromPipeReaderAsync(p, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
                    return (enumerator, _ => enumerator.MoveNextAsync());
                },
                throwInAdvance,
                ct);

            await AssertSingleGetResultConsumeAsync(
                "{\"k\":1}\n"u8.ToArray(),
                p =>
                {
                    var enumerator = Jsonl.ReadLinesAsync(p, cancellationToken: ct).GetAsyncEnumerator(ct);
                    return (enumerator, _ => enumerator.MoveNextAsync());
                },
                throwInAdvance,
                ct);
        }

        static async Task AssertSingleGetResultConsumeAsync(
            byte[] firstChunk,
            Func<PipeReader, (IAsyncDisposable Reader, Func<CancellationToken, ValueTask<bool>> MoveNext)> create,
            bool throwInAdvance,
            CancellationToken token)
        {
            var pipe = new CountingDrainPipeReader(firstChunk, throwInAdvance);
            var (reader, moveNext) = create(pipe);
            await using (reader)
            {
                Assert.True(await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

                if (throwInAdvance)
                {
                    pipe.CompleteSecondReadWithResult();
                    await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                    Assert.False(await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
                }
                else
                {
                    pipe.CompleteSecondReadWithException(new IOException("drain-getresult-boom"));
                }
            }

            Assert.Equal(1, pipe.GetResultCalls);
        }
    }

    private sealed class AbortedDeferredRowStream(CancellationToken testToken) : Stream, IValueTaskSource<int>, IDisposable
    {
        private readonly ManualResetEventSlim callbackEnteredGetResult = new(false);
        private readonly ManualResetEventSlim allowGetResultReturn = new(false);
        private int calls;
        private int onCompletedCalls;
        private int gateSecondRead;
        private Memory<byte> destination;
        private ManualResetValueTaskSourceCore<int> core;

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
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                "a,b\n"u8.CopyTo(buffer.Span);
                return ValueTask.FromResult(4);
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

        public void AllowGetResultReturn() => allowGetResultReturn.Set();

        public int GetResult(short token)
        {
            if (Interlocked.Exchange(ref gateSecondRead, 0) == 1)
            {
                callbackEnteredGetResult.Set();
                allowGetResultReturn.Wait(TimeSpan.FromSeconds(5), testToken);
            }

            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (Interlocked.Increment(ref onCompletedCalls) == 1)
            {
                "c,d\n"u8.CopyTo(destination.Span);
                Volatile.Write(ref gateSecondRead, 1);
                core.SetResult(4);
                _ = Task.Run(() => continuation(state), testToken);
                Assert.True(callbackEnteredGetResult.Wait(TimeSpan.FromSeconds(5), testToken));
                throw new InvalidOperationException("reg-boom");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                callbackEnteredGetResult.Dispose();
                allowGetResultReturn.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class PausedDrainPipeReader(byte[] firstChunk, byte[] thirdChunk, CancellationToken testToken)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly ManualResetEventSlim enteredDrainAdvance = new(false);
        private readonly ManualResetEventSlim releaseDrainAdvance = new(false);
        private int reads;
        private int onCompletedCalls;
        private int completeCalls;
        private bool pauseNextAdvance;
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private Action<object?>? storedContinuation;
        private object? storedState;

        public int CompleteCalls => Volatile.Read(ref completeCalls);

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (pauseNextAdvance)
            {
                pauseNextAdvance = false;
                enteredDrainAdvance.Set();
                Assert.True(releaseDrainAdvance.Wait(TimeSpan.FromSeconds(5), testToken));
            }
        }

        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null) => Interlocked.Increment(ref completeCalls);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int read = Interlocked.Increment(ref reads);
            if (read == 1)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false));
            }

            if (read == 2)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            if (read == 3)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(thirdChunk), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public Task CompleteAbandonedReadAndWaitAsync(bool pauseInAdvance)
        {
            pauseNextAdvance = pauseInAdvance;
            core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: false));
            Action<object?>? cb = Interlocked.Exchange(ref storedContinuation, null);
            object? st = storedState;
            storedState = null;
            return cb is null ? Task.CompletedTask : Task.Run(() => cb(st), testToken);
        }

        public void WaitUntilDrainEnteredAdvance()
            => Assert.True(enteredDrainAdvance.Wait(TimeSpan.FromSeconds(5), testToken));

        public void ReleaseDrainAdvance() => releaseDrainAdvance.Set();

        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (Interlocked.Increment(ref onCompletedCalls) == 1)
            {
                throw new InvalidOperationException("reg-fault");
            }

            storedContinuation = continuation;
            storedState = state;
        }

        public void Dispose()
        {
            enteredDrainAdvance.Dispose();
            releaseDrainAdvance.Dispose();
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_ConcurrentWaiterDuringDrainAdvanceFaultTransition_DoesNotHang()
    {
        var ct = TestContext.Current.CancellationToken;

        // Exercise a waiter hitting HANDOFF_ABORT_DRAINING -> HANDOFF_ABORT_UNADVANCED_DRAIN
        // concurrently while drain AdvanceTo throws, verifying both DisposeAsync and subsequent
        // MoveNextAsync wake and release the unadvanced read without hanging.
        for (int iteration = 0; iteration < 10; iteration++)
        {
            using var pipe = new PausedThrowingDrainAdvancePipeReader("a,b\n"u8.ToArray(), "c,d\n"u8.ToArray(), ct);
            var csv = Csv.CreatePipeSequenceReader(pipe, new CsvReadOptions());
            try
            {
                Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                Task callbackTask = pipe.TriggerAbandonedCallbackAsync();
                await pipe.EnteredDrainAdvance.WaitAsync(TimeSpan.FromSeconds(5), ct);

                Task<bool> retryTask = csv.MoveNextAsync(ct).AsTask();
                pipe.ReleaseDrainAdvanceToThrow();

                await callbackTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(await retryTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("c", csv.Current[0].ToString());
                Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            finally
            {
                await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private sealed class PausedThrowingDrainAdvancePipeReader(
        byte[] firstChunk,
        byte[] thirdChunk,
        CancellationToken testToken) : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly TaskCompletionSource enteredDrainAdvance = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim releaseDrainAdvance = new(initialState: false);
        private int reads;
        private int onCompletedCalls;
        private int armedThrowCount;
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private Action<object?>? storedContinuation;
        private object? storedState;

        public Task EnteredDrainAdvance => enteredDrainAdvance.Task;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (Interlocked.Exchange(ref armedThrowCount, 0) == 1)
            {
                enteredDrainAdvance.TrySetResult();
                Assert.True(releaseDrainAdvance.Wait(TimeSpan.FromSeconds(5), testToken));
                throw new InvalidOperationException("drain-advance-boom");
            }
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref reads);
            if (call == 1)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false));
            }

            if (call == 2)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            if (call == 3)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(thirdChunk), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public Task TriggerAbandonedCallbackAsync()
        {
            Volatile.Write(ref armedThrowCount, 1);
            core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: false));
            Action<object?>? cb = Interlocked.Exchange(ref storedContinuation, null);
            object? st = storedState;
            storedState = null;
            return cb is null ? Task.CompletedTask : Task.Run(() => cb(st), testToken);
        }

        public void ReleaseDrainAdvanceToThrow() => releaseDrainAdvance.Set();

        public ReadResult GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (Interlocked.Increment(ref onCompletedCalls) == 1)
            {
                throw new InvalidOperationException("reg-fault");
            }

            storedContinuation = continuation;
            storedState = state;
        }

        public void Dispose()
        {
            releaseDrainAdvance.Set();
            releaseDrainAdvance.Dispose();
        }
    }

    private sealed class CountingDrainPipeReader(byte[] firstChunk, bool throwOnAdvance) : PipeReader, IValueTaskSource<ReadResult>
    {
        private int reads;
        private int onCompletedCalls;
        private int getResultCalls;
        private bool readingActive;
        private bool throwAdvanceArmed;
        private ManualResetValueTaskSourceCore<ReadResult> core;

        public int GetResultCalls => Volatile.Read(ref getResultCalls);

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (throwAdvanceArmed)
            {
                throwAdvanceArmed = false;
                throw new InvalidOperationException("advance-boom");
            }

            Volatile.Write(ref readingActive, false);
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref readingActive))
            {
                throw new InvalidOperationException("Reading is already in progress.");
            }

            Volatile.Write(ref readingActive, true);
            int read = Interlocked.Increment(ref reads);
            if (read == 1)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false));
            }

            if (read == 2)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override bool TryRead(out ReadResult result)
        {
            if (Volatile.Read(ref readingActive))
            {
                throw new InvalidOperationException("Reading is already in progress.");
            }

            result = default;
            return false;
        }

        public void CompleteSecondReadWithResult()
        {
            throwAdvanceArmed = throwOnAdvance;
            core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: false));
        }

        public void CompleteSecondReadWithException(Exception exception)
            => core.SetException(exception);

        public ReadResult GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (Interlocked.Increment(ref onCompletedCalls) == 1)
            {
                throw new InvalidOperationException("reg-fault");
            }

            // Record registration attempt without throwing or wiring core so DrainOrDeferPendingAwaiter
            // stays deterministically in HANDOFF_ABORT_DELAYED_DRAIN without spawning the fallback poller.
            _ = continuation;
            _ = state;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthAsyncStreamReader_CapFallbackCompletesBeforeRegisteringThreadUnwinds_PreservesSubsequentRows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var stream = new CapFallbackRaceStream(ct);
        await using var fw = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
            stream,
            new FixedWidthReadOptions { HasHeaderRow = false },
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 8,
            maxBufferSize: 8);

        Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("ROW1", fw.Current.RawRecord.ToString());

        // Call 2 returns 4 bytes ("AAAA"), then call 3 returns 4 bytes ("BBB\r") hitting maxBufferSize=8 and triggering HANDOFF_CAP_FALLBACK,
        // completing "AAAABBB" while thread 3's registering OnCompleted is still blocked before unwinding.
        ValueTask<bool> capMoveTask = fw.MoveNextAsync(ct);
        Assert.False(capMoveTask.IsCompleted);
        stream.AllowCall2Completion();
        Assert.True(await capMoveTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("AAAABBB", fw.Current.RawRecord.ToString());
        Assert.True(stream.OldRegistrationPaused.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.False(stream.OldRegistrationUnwound.IsSet);

        // Consumer immediately issues MoveNextAsync #3 + #4 while the old registering thread is still paused inside OnCompleted.
        // Without retired=true before HANDOFF_CAP_FALLBACK and skipping field clears, MoveNextAsync #4 would read default awaiter (0 => premature EOF).
        ValueTask<bool> row2Task = fw.MoveNextAsync(ct);
        Assert.True(await row2Task.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("ROW2", fw.Current.RawRecord.ToString());

        Task<bool> row3Task = fw.MoveNextAsync(ct).AsTask();
        Assert.True(stream.Row3Registered.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.False(stream.OldRegistrationUnwound.IsSet);

        stream.AllowOldRegistrationUnwind();
        Assert.True(stream.OldRegistrationUnwound.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.Null(stream.UnwindFailure);

        stream.CompleteRow3();
        Assert.True(await row3Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("ROW3", fw.Current.RawRecord.ToString());

        Assert.False(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_DuplicateCallbacksDuringAbortDrain_ConsumesAwaiterOnce()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. CsvAsyncStreamReader duplicate callback delivery across HANDOFF_ABORT_DRAINING -> HANDOFF_ABORT_DRAINING_NOTIFIED.
        {
            await using var stream = new DuplicateCallbackAbortStream("a,b\n"u8.ToArray(), "c,d\n"u8.ToArray(), ct);
            await using var csv = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(
                stream,
                new CsvReadOptions(),
                leaveOpen: true,
                initialBufferSize: 4096);
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await stream.DeliverBothCallbacksAndVerifySingleConsumeAsync(ct);
            Assert.Equal(1, stream.GetResultCalls);
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("c", csv.Current[0].ToString());
            Assert.False(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidthAsyncStreamReader (RawByteReadSource during BOM detection + SteadyStateRefillSource after row 1).
        foreach (bool exerciseRawByteSource in new[] { true, false })
        {
            byte[] first = exerciseRawByteSource ? [] : "ROW1\n"u8.ToArray();
            byte[] second = "ROW2\n"u8.ToArray();
            await using var stream = new DuplicateCallbackAbortStream(first, second, ct);
            await using var fw = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
                stream,
                new FixedWidthReadOptions { HasHeaderRow = false },
                Encoding.UTF8,
                leaveOpen: true,
                initialBufferSize: 4096);

            if (!exerciseRawByteSource)
            {
                Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await stream.DeliverBothCallbacksAndVerifySingleConsumeAsync(ct);
            Assert.Equal(1, stream.GetResultCalls);
            Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW2", fw.Current.RawRecord.ToString());
            Assert.False(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeReaders_DisposeWhileAbandonedDrainInAdvanceTo_WaitsBeforeCompletingPipe()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertDisposeWaitsForAdvanceAsync(
            "a,b\n"u8.ToArray(),
            expectPipeComplete: true,
            p =>
            {
                var reader = Csv.CreatePipeSequenceReader(p, new CsvReadOptions());
                return (reader, token => reader.MoveNextAsync(token));
            },
            ct);

        await AssertDisposeWaitsForAdvanceAsync(
            "ROW1\n"u8.ToArray(),
            expectPipeComplete: true,
            p =>
            {
                var enumerator = FixedWidth.ReadFromPipeReaderAsync(p, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
                ValueTask<bool> MoveNext(CancellationToken _) => enumerator.MoveNextAsync();
                return (enumerator, MoveNext);
            },
            ct);

        await AssertDisposeWaitsForAdvanceAsync(
            "{\"k\":1}\n"u8.ToArray(),
            expectPipeComplete: false,
            p =>
            {
                var enumerator = Jsonl.ReadLinesAsync(p, cancellationToken: ct).GetAsyncEnumerator(ct);
                ValueTask<bool> MoveNext(CancellationToken _) => enumerator.MoveNextAsync();
                return (enumerator, MoveNext);
            },
            ct);

        static async Task AssertDisposeWaitsForAdvanceAsync(
            byte[] firstChunk,
            bool expectPipeComplete,
            Func<PipeReader, (IAsyncDisposable Reader, Func<CancellationToken, ValueTask<bool>> MoveNext)> create,
            CancellationToken token)
        {
            using var pipe = new PausedDrainPipeReader(firstChunk, "unused\n"u8.ToArray(), token);
            var (reader, moveNext) = create(pipe);

            Assert.True(await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            Task drainTask = pipe.CompleteAbandonedReadAndWaitAsync(pauseInAdvance: true);
            pipe.WaitUntilDrainEnteredAdvance();

            ValueTask disposeTask = reader.DisposeAsync();
            Assert.False(disposeTask.IsCompleted);
            Assert.Equal(0, pipe.CompleteCalls);

            pipe.ReleaseDrainAdvance();
            await drainTask.WaitAsync(TimeSpan.FromSeconds(5), token);
            await disposeTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.Equal(expectPipeComplete ? 1 : 0, pipe.CompleteCalls);
        }
    }

    private sealed class CapFallbackRaceStream(CancellationToken testToken) : Stream, IValueTaskSource<int>, IDisposable
    {
        private readonly ManualResetEventSlim allowCall2Completion = new(false);
        private readonly ManualResetEventSlim allowOldRegistrationUnwind = new(false);
        private int calls;
        private Memory<byte> call2Destination;
        private Memory<byte> call3Destination;
        private Memory<byte> row3Destination;
        private ManualResetValueTaskSourceCore<int> call2Core;
        private ManualResetValueTaskSourceCore<int> call3Core;
        private ManualResetValueTaskSourceCore<int> row3Core;
        private Action<object?>? row3Continuation;
        private object? row3State;

        public ManualResetEventSlim OldRegistrationPaused { get; } = new(false);
        public ManualResetEventSlim OldRegistrationUnwound { get; } = new(false);
        public ManualResetEventSlim Row3Registered { get; } = new(false);
        public Exception? UnwindFailure { get; private set; }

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
            int call = Interlocked.Increment(ref calls);
            return call switch
            {
                1 => ReturnSync("ROW1\n"u8, buffer),
                2 => StartPending(buffer, ref call2Destination, ref call2Core),
                3 => StartPending(buffer, ref call3Destination, ref call3Core),
                4 => ReturnSync("\nROW2\n"u8, buffer),
                5 => StartPending(buffer, ref row3Destination, ref row3Core),
                _ => ValueTask.FromResult(0)
            };
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public void AllowCall2Completion() => allowCall2Completion.Set();

        public void AllowOldRegistrationUnwind() => allowOldRegistrationUnwind.Set();

        public void CompleteRow3()
        {
            "ROW3\n"u8.CopyTo(row3Destination.Span);
            row3Core.SetResult(5);
            row3Continuation!(row3State);
        }

        private ValueTask<int> StartPending(
            Memory<byte> buffer,
            ref Memory<byte> targetDestination,
            ref ManualResetValueTaskSourceCore<int> core)
        {
            targetDestination = buffer;
            core.Reset();
            return new ValueTask<int>(this, core.Version);
        }

        private static ValueTask<int> ReturnSync(ReadOnlySpan<byte> data, Memory<byte> buffer)
        {
            data.CopyTo(buffer.Span);
            return ValueTask.FromResult(data.Length);
        }

        public int GetResult(short token)
            => Volatile.Read(ref calls) switch
            {
                2 => call2Core.GetResult(token),
                3 or 4 => call3Core.GetResult(token),
                _ => row3Core.GetResult(token)
            };

        public ValueTaskSourceStatus GetStatus(short token)
            => Volatile.Read(ref calls) switch
            {
                2 => call2Core.GetStatus(token),
                3 or 4 => call3Core.GetStatus(token),
                _ => row3Core.GetStatus(token)
            };

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            int call = Volatile.Read(ref calls);
            if (call == 2)
            {
                new Thread(() =>
                {
                    if (!allowCall2Completion.Wait(TimeSpan.FromSeconds(5), testToken))
                    {
                        return;
                    }

                    "AAAA"u8.CopyTo(call2Destination.Span);
                    call2Core.SetResult(4);
                    continuation(state);
                })
                {
                    IsBackground = true
                }.Start();
                return;
            }

            if (call == 3)
            {
                "BBB\r"u8.CopyTo(call3Destination.Span);
                call3Core.SetResult(4);
                new Thread(() => continuation(state))
                {
                    IsBackground = true
                }.Start();
                OldRegistrationPaused.Set();
                try
                {
                    if (!allowOldRegistrationUnwind.Wait(TimeSpan.FromSeconds(5), testToken))
                    {
                        UnwindFailure = new TimeoutException("Timed out waiting to unwind registration thread.");
                    }
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    UnwindFailure = ex;
                }
                finally
                {
                    OldRegistrationUnwound.Set();
                }

                return;
            }

            row3Continuation = continuation;
            row3State = state;
            Row3Registered.Set();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                allowCall2Completion.Set();
                allowCall2Completion.Dispose();
                allowOldRegistrationUnwind.Set();
                allowOldRegistrationUnwind.Dispose();
                OldRegistrationPaused.Dispose();
                OldRegistrationUnwound.Dispose();
                Row3Registered.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class DuplicateCallbackAbortStream(byte[] firstChunk, byte[] secondChunk, CancellationToken testToken)
        : Stream, IValueTaskSource<int>
    {
        private readonly TaskCompletionSource firstDrainPaused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim releaseFirstDrain = new(false);
        private int reads;
        private int onCompletedCalls;
        private int getResultCalls;
        private Action<object?>? callback1;
        private object? state1;
        private Action<object?>? callback2;
        private object? state2;
        private Memory<byte> destination;
        private ManualResetValueTaskSourceCore<int> core;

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
            int call = Interlocked.Increment(ref reads);
            if (call == 1 && firstChunk.Length > 0)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if ((firstChunk.Length == 0 && call == 1) || (firstChunk.Length > 0 && call == 2))
            {
                destination = buffer;
                core.Reset();
                return new ValueTask<int>(this, core.Version);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public async Task DeliverBothCallbacksAndVerifySingleConsumeAsync(CancellationToken token)
        {
            secondChunk.CopyTo(destination.Span);
            core.SetResult(secondChunk.Length);

            Task t1 = Task.Run(() => callback1!(state1), token);
            await firstDrainPaused.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            // Second callback runs while drain holds HANDOFF_ABORT_DRAINING, flipping it to HANDOFF_ABORT_DRAINING_NOTIFIED;
            // a subsequent duplicate delivery while still HANDOFF_ABORT_DRAINING_NOTIFIED must also return without touching GetResult.
            callback2!(state2);
            callback2!(state2);

            releaseFirstDrain.Set();
            await t1.WaitAsync(TimeSpan.FromSeconds(5), token);

            // Invoke second callback again after HANDOFF_ABORTED to cover both NOTIFIED and ABORTED entries.
            callback2!(state2);
        }

        public int GetResult(short token)
        {
            int count = Interlocked.Increment(ref getResultCalls);
            if (count == 1)
            {
                firstDrainPaused.TrySetResult();
                Assert.True(releaseFirstDrain.Wait(TimeSpan.FromSeconds(5), testToken));
            }

            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            int call = Interlocked.Increment(ref onCompletedCalls);
            if (call == 1)
            {
                callback1 = continuation;
                state1 = state;
                throw new InvalidOperationException("reg-fault");
            }

            callback2 = continuation;
            state2 = state;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                releaseFirstDrain.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_StreamDisposalCompletesAbandonedRead_DrainsAndReturnsBuffersOnFirstDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        FieldInfo? csvBufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwCharBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwByteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(csvBufferField);
        Assert.NotNull(fwCharBufferField);
        Assert.NotNull(fwByteBufferField);

        // 1. CsvAsyncStreamReader (leaveOpen: false)
        {
            var stream = new CompletesPendingReadOnStreamDisposeStream("a,b\n"u8.ToArray());
            var csv = new HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader(
                stream,
                new CsvReadOptions(),
                leaveOpen: false,
                initialBufferSize: 4096);
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, stream.GetResultCalls);
            Assert.Null(csvBufferField.GetValue(csv));
        }

        // 2. FixedWidthAsyncStreamReader across RawByteReadSource (empty initial chunk) and SteadyStateRefillSource,
        // tested with both sync Dispose() and async DisposeAsync().
        foreach (bool useRawBytePath in new[] { true, false })
        {
            foreach (bool useAsyncDispose in new[] { false, true })
            {
                byte[] firstChunk = useRawBytePath ? [] : "ROW1\n"u8.ToArray();
                var stream = new CompletesPendingReadOnStreamDisposeStream(firstChunk);
                var fw = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
                    stream,
                    new FixedWidthReadOptions { HasHeaderRow = false },
                    Encoding.UTF8,
                    leaveOpen: false,
                    initialBufferSize: 4096);

                if (!useRawBytePath)
                {
                    Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                }

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                if (useAsyncDispose)
                {
                    await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                else
                {
                    fw.Dispose();
                }

                Assert.Equal(1, stream.GetResultCalls);
                Assert.Null(fwCharBufferField.GetValue(fw));
                Assert.Null(fwByteBufferField.GetValue(fw));
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeAndStreamReaders_DiscardedCompletedMoveNext_AllowsDisposeAndReleasesPipeAndBuffers()
    {
        var ct = TestContext.Current.CancellationToken;
        FieldInfo? csvBufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwCharBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwByteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(csvBufferField);
        Assert.NotNull(fwCharBufferField);
        Assert.NotNull(fwByteBufferField);

        // Pipe readers: discard a completed suspended MoveNextAsync while a PipeWriter is backpressured, then DisposeAsync.
        await AssertPipeDiscardCompletedThenDisposeAsync(
            Encoding.UTF8.GetBytes("a,b," + new string('x', 24) + "\n"),
            completesPipeOnDispose: true,
            p =>
            {
                var reader = Csv.CreatePipeSequenceReader(p, new CsvReadOptions());
                return (reader, token => reader.MoveNextAsync(token));
            },
            ct);

        await AssertPipeDiscardCompletedThenDisposeAsync(
            Encoding.UTF8.GetBytes("a,b," + new string('x', 24) + "\n"),
            completesPipeOnDispose: true,
            p =>
            {
                var enumerator = Csv.ReadFromPipeReaderAsync(p, new CsvReadOptions(), ct).GetAsyncEnumerator(ct);
                ValueTask<bool> MoveNext(CancellationToken _) => enumerator.MoveNextAsync();
                return (enumerator, MoveNext);
            },
            ct);

        await AssertPipeDiscardCompletedThenDisposeAsync(
            Encoding.UTF8.GetBytes(new string('x', 30) + "\n"),
            completesPipeOnDispose: true,
            p =>
            {
                var enumerator = FixedWidth.ReadFromPipeReaderAsync(p, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
                ValueTask<bool> MoveNext(CancellationToken _) => enumerator.MoveNextAsync();
                return (enumerator, MoveNext);
            },
            ct);

        await AssertPipeDiscardCompletedThenDisposeAsync(
            Encoding.UTF8.GetBytes("{\"k\":\"" + new string('x', 20) + "\"}\n"),
            completesPipeOnDispose: false,
            p =>
            {
                var enumerator = Jsonl.ReadLinesAsync(p, cancellationToken: ct).GetAsyncEnumerator(ct);
                ValueTask<bool> MoveNext(CancellationToken _) => enumerator.MoveNextAsync();
                return (enumerator, MoveNext);
            },
            ct);

        // Stream readers: discard completed suspended MoveNextAsync, then DisposeAsync must return pooled buffers immediately.
        {
            await using var stream = new ManualAsyncStream("a,b\n"u8.ToArray(), "c,d\n"u8.ToArray());
            var csv = HeroParser.Csv.CreateAsyncStreamReader(stream, new CsvReadOptions(), leaveOpen: true);
            Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            ValueTask<bool> pending = csv.MoveNextAsync(ct);
            Assert.False(pending.IsCompleted);
            stream.CompletePendingRead();

            await WaitUntilValueTaskCompletedAsync(pending, ct);
            await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Null(csvBufferField.GetValue(csv));
        }

        {
            await using var stream = new ManualAsyncStream("ROW1\n"u8.ToArray(), "ROW2\n"u8.ToArray());
            var fw = FixedWidth.CreateAsyncStreamReader(stream, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8, leaveOpen: true);
            Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            ValueTask<bool> pending = fw.MoveNextAsync(ct);
            Assert.False(pending.IsCompleted);
            stream.CompletePendingRead();

            await WaitUntilValueTaskCompletedAsync(pending, ct);
            await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Null(fwCharBufferField.GetValue(fw));
            Assert.Null(fwByteBufferField.GetValue(fw));
        }

        static async Task AssertPipeDiscardCompletedThenDisposeAsync(
            byte[] rowPayload,
            bool completesPipeOnDispose,
            Func<PipeReader, (IAsyncDisposable Reader, Func<CancellationToken, ValueTask<bool>> MoveNext)> create,
            CancellationToken token)
        {
            var pipe = new Pipe(new PipeOptions(
                pauseWriterThreshold: 16,
                resumeWriterThreshold: 8,
                readerScheduler: PipeScheduler.Inline,
                writerScheduler: PipeScheduler.Inline,
                useSynchronizationContext: false));
            var (reader, moveNext) = create(pipe.Reader);

            ValueTask<bool> pending = moveNext(token);
            Assert.False(pending.IsCompleted);

            ValueTask<FlushResult> write1 = pipe.Writer.WriteAsync(rowPayload, token);
            await WaitUntilValueTaskCompletedAsync(pending, token);

            // Second write ensures backpressure; if DisposeAsync fails to complete the pipe, this stays blocked.
            ValueTask<FlushResult> blockedWrite = write1.IsCompleted
                ? pipe.Writer.WriteAsync(new byte[32], token)
                : write1;

            // Premature MoveNextAsync before GetResult must still be rejected.
            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await moveNext(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            // Disposing without calling GetResult on 'pending' must succeed and unblock completed-on-dispose writers.
            await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            if (completesPipeOnDispose)
            {
                await blockedWrite.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            else
            {
                await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                await blockedWrite.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            }

            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        static async Task WaitUntilValueTaskCompletedAsync(ValueTask<bool> valueTask, CancellationToken token)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            waitCts.CancelAfter(TimeSpan.FromSeconds(5));
            while (!valueTask.IsCompleted)
            {
                waitCts.Token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }
    }

    private sealed class CompletesPendingReadOnStreamDisposeStream(byte[] firstChunk) : Stream, IValueTaskSource<int>
    {
        private int reads;
        private int disposed;
        private int getResultCalls;
        private ManualResetValueTaskSourceCore<int> core;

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
            int call = Interlocked.Increment(ref reads);
            if (call == 1 && firstChunk.Length > 0)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if ((firstChunk.Length == 0 && call == 1) || (firstChunk.Length > 0 && call == 2))
            {
                core.Reset();
                return new ValueTask<int>(this, core.Version);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public int GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                core.SetResult(0);
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(true);
            return ValueTask.CompletedTask;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task StreamAndPipeReaders_CloseFailureAfterRegistrationThrow_StillDrainsCompletedAbandonedRead()
    {
        var ct = TestContext.Current.CancellationToken;
        FieldInfo? csvBufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwCharBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwByteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(csvBufferField);
        Assert.NotNull(fwCharBufferField);
        Assert.NotNull(fwByteBufferField);

        foreach (bool syncThrow in new[] { true, false })
        {
            await using (var csvStream = new ThrowOnDisposeCompletesPendingStream("a,b\n"u8.ToArray(), syncThrow))
            {
                var csv = HeroParser.Csv.CreateAsyncStreamReader(csvStream, new CsvReadOptions(), leaveOpen: false);
                Assert.True(await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                var closeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("dispose-fault", closeEx.Message);
                Assert.Equal(1, csvStream.GetResultCalls);
                Assert.Null(csvBufferField.GetValue(csv));
            }

            await using (var fwStream = new ThrowOnDisposeCompletesPendingStream("ROW1\n"u8.ToArray(), syncThrow))
            {
                var fw = FixedWidth.CreateAsyncStreamReader(fwStream, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8, leaveOpen: false);
                Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                var closeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("dispose-fault", closeEx.Message);
                Assert.Equal(1, fwStream.GetResultCalls);
                Assert.Null(fwCharBufferField.GetValue(fw));
                Assert.Null(fwByteBufferField.GetValue(fw));
            }

            {
                var csvPipe = new ThrowOnCompletePendingPipeReader("a,b\n"u8.ToArray(), syncThrow);
                var csvReader = Csv.CreatePipeSequenceReader(csvPipe, new CsvReadOptions());
                Assert.True(await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                var closeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csvReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("complete-fault", closeEx.Message);
                Assert.Equal(1, csvPipe.GetResultCalls);
            }

            {
                var fwPipe = new ThrowOnCompletePendingPipeReader("ROW1\n"u8.ToArray(), syncThrow);
                var fwEnumerator = FixedWidth.ReadFromPipeReaderAsync(fwPipe, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
                Assert.True(await fwEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fwEnumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                var closeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fwEnumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("complete-fault", closeEx.Message);
                Assert.Equal(1, fwPipe.GetResultCalls);
            }
        }
    }

    private sealed class ThrowOnDisposeCompletesPendingStream(byte[] firstChunk, bool syncThrow) : Stream, IValueTaskSource<int>
    {
        private int reads;
        private int disposed;
        private int disposeThrew;
        private int getResultCalls;
        private ManualResetValueTaskSourceCore<int> core;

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
            int call = Interlocked.Increment(ref reads);
            if (call == 1)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            core.Reset();
            return new ValueTask<int>(this, core.Version);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public int GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                core.SetResult(0);
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(true);
            if (Interlocked.Exchange(ref disposeThrew, 1) == 0)
            {
                if (syncThrow)
                {
                    throw new InvalidOperationException("dispose-fault");
                }

                return ValueTask.FromException(new InvalidOperationException("dispose-fault"));
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowOnCompletePendingPipeReader(byte[] firstChunk, bool syncThrow) : PipeReader, IValueTaskSource<ReadResult>
    {
        private int reads;
        private int completed;
        private int getResultCalls;
        private ManualResetValueTaskSourceCore<ReadResult> core;

        public int GetResultCalls => Volatile.Read(ref getResultCalls);

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref reads);
            if (call == 1)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false));
            }

            core.Reset();
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null)
        {
            if (Interlocked.Exchange(ref completed, 1) == 0)
            {
                core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
            }
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Complete(exception);
            if (syncThrow)
            {
                throw new InvalidOperationException("complete-fault");
            }

            return ValueTask.FromException(new InvalidOperationException("complete-fault"));
        }

        public ReadResult GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task JsonlAndStreamReaders_DoubleRegistrationThrowCompletedAfterDispose_DrainsPipeAndReturnsBuffers()
    {
        var ct = TestContext.Current.CancellationToken;
        FieldInfo? csvBufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwCharBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwByteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(csvBufferField);
        Assert.NotNull(fwCharBufferField);
        Assert.NotNull(fwByteBufferField);

        // 1. JSONL open PipeReader: single DisposeAsync() before late completion still drains via fallback poller.
        {
            var pipe = new DeferredDoubleThrowPipeReader([]);
            var enumerator = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
            var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("reg-fault", regEx.Message);

            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Finish();

            await WaitForConditionAsync(() => pipe.GetResultCalls == 1 && !pipe.HasOutstandingRead, ct);
            ReadResult next = await pipe.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(next.IsCompleted);
        }

        // 2. JSONL open PipeReader: repeat DisposeAsync() after late completion drains synchronously.
        {
            var pipe = new DeferredDoubleThrowPipeReader([]);
            var enumerator = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Finish();
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.Equal(1, pipe.GetResultCalls);
            Assert.False(pipe.HasOutstandingRead);
        }

        // 3. CSV stream reader with leaveOpen: true returns pooled buffer when pending read completes after DisposeAsync().
        {
            await using var csvStream = new DeferredDoubleThrowStream([]);
            var csv = HeroParser.Csv.CreateAsyncStreamReader(csvStream, new CsvReadOptions(), leaveOpen: true);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(csvBufferField.GetValue(csv));

            csvStream.Finish();
            await WaitForConditionAsync(() => csvStream.GetResultCalls == 1 && csvBufferField.GetValue(csv) is null, ct);
        }

        // 4. FixedWidth stream reader (both RawByteReadSource and SteadyStateRefillSource) with leaveOpen: true returns pooled buffers.
        byte[][] fwChunks = [[], "ROW1\n"u8.ToArray()];
        foreach (byte[] firstChunk in fwChunks)
        {
            await using var fwStream = new DeferredDoubleThrowStream(firstChunk);
            var fw = FixedWidth.CreateAsyncStreamReader(fwStream, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8, leaveOpen: true);
            if (firstChunk.Length > 0)
            {
                Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(fwByteBufferField.GetValue(fw));

            fwStream.Finish();
            await WaitForConditionAsync(
                () => fwStream.GetResultCalls == 1 &&
                      fwCharBufferField.GetValue(fw) is null &&
                      fwByteBufferField.GetValue(fw) is null,
                ct);
        }

        static async Task WaitForConditionAsync(Func<bool> condition, CancellationToken token)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                await Task.Delay(5, timeoutCts.Token);
            }
        }
    }

    private sealed class DeferredDoubleThrowPipeReader(byte[] firstChunk) : PipeReader, IValueTaskSource<ReadResult>
    {
        private int reads;
        private int outstanding;
        private int getResultCalls;
        private ManualResetValueTaskSourceCore<ReadResult> core;

        public int GetResultCalls => Volatile.Read(ref getResultCalls);
        public bool HasOutstandingRead => Volatile.Read(ref outstanding) != 0;

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref outstanding, 1) != 0)
            {
                throw new InvalidOperationException("Prior read has not been advanced.");
            }

            int call = Interlocked.Increment(ref reads);
            if (call == 1 && firstChunk.Length > 0)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false));
            }

            if ((firstChunk.Length == 0 && call == 1) || (firstChunk.Length > 0 && call == 2))
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public void Finish() => core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: true, isCompleted: false));

        public int CompleteCalls => Volatile.Read(ref completeCalls);
        private int completeCalls;

        public override void AdvanceTo(SequencePosition consumed) => Volatile.Write(ref outstanding, 0);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => Volatile.Write(ref outstanding, 0);
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => Interlocked.Increment(ref completeCalls);

        public ReadResult GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");
    }

    private sealed class DeferredDoubleThrowStream(byte[] firstChunk) : Stream, IValueTaskSource<int>
    {
        private int reads;
        private int finished;
        private int getResultCalls;
        private ManualResetValueTaskSourceCore<int> core;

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
            int call = Interlocked.Increment(ref reads);
            if (call == 1 && firstChunk.Length > 0)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if ((firstChunk.Length == 0 && call == 1) || (firstChunk.Length > 0 && call == 2))
            {
                core.Reset();
                return new ValueTask<int>(this, core.Version);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public void Finish()
        {
            if (Interlocked.Exchange(ref finished, 1) == 0)
            {
                core.SetResult(0);
            }
        }

        public int GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeAndStreamReaders_DoubleRegistrationThrow_DisposeCompletesPipeAndPollerIsolatesSyncContext()
    {
        var ct = TestContext.Current.CancellationToken;

        // Part A1: CsvPipeSequenceReader & FixedWidth.ReadFromPipeReaderAsync DisposeAsync completes pipe without deadlocking
        // on Pending reads even while the fallback poller is probing.
        {
            var csvPipe = new DeferredDoubleThrowPipeReader([]);
            var csv = Csv.CreatePipeSequenceReader(csvPipe);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await Task.Delay(30, ct);
            await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, csvPipe.CompleteCalls);

            csvPipe.Finish();
            await WaitForConditionAsync(() => csvPipe.GetResultCalls == 1, ct);

            var fwPipe = new DeferredDoubleThrowPipeReader([]);
            var fw = FixedWidth.ReadFromPipeReaderAsync(fwPipe, new FixedWidthReadOptions { HasHeaderRow = false }, ct).GetAsyncEnumerator(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await fw.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await Task.Delay(30, ct);
            await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, fwPipe.CompleteCalls);

            fwPipe.Finish();
            await WaitForConditionAsync(() => fwPipe.GetResultCalls == 1, ct);
        }

        // Part A2: DisposeAsync racing directly with HANDOFF_ABORT_PROBING backout wakes and completes pipe promptly.
        {
            using var pipe = new ProbeBackoutDoubleThrowPipeReader();
            var csv = Csv.CreatePipeSequenceReader(pipe);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            pipe.ArmProbePause();
            Assert.True(pipe.EnteredProbeRecheck.Wait(TimeSpan.FromSeconds(5), ct));

            Task disposeTask = csv.DisposeAsync().AsTask();
            await Task.Delay(30, ct);
            Assert.False(disposeTask.IsCompleted);

            pipe.ReleaseProbeRecheck();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, pipe.CompleteCalls);

            pipe.Finish();
            await WaitForConditionAsync(() => pipe.GetResultCalls == 1, ct);
        }

        // Part B: Unpumped and throwing SynchronizationContexts must never block or fault the fallback poller.
        FieldInfo? csvBufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwCharBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwByteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(csvBufferField);
        Assert.NotNull(fwCharBufferField);
        Assert.NotNull(fwByteBufferField);

        foreach (bool throwOnPost in new[] { false, true })
        {
            var syncContext = new RecordingOrThrowingSyncContext(throwOnPost);
            SynchronizationContext? previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                // 1. JSONL open PipeReader under unpumped / throwing SyncContext
                var jsonlPipe = new DeferredDoubleThrowPipeReader([]);
                var jsonlEnum = Jsonl.ReadLinesAsync(jsonlPipe, cancellationToken: ct).GetAsyncEnumerator(ct);
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await jsonlEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                SynchronizationContext.SetSynchronizationContext(previousContext);
                await jsonlEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                jsonlPipe.Finish();
                await WaitForConditionAsync(() => jsonlPipe.GetResultCalls == 1 && !jsonlPipe.HasOutstandingRead, ct);
                Assert.Equal(0, syncContext.PostCount);

                // 2. CSV AsyncStreamReader under unpumped / throwing SyncContext
                SynchronizationContext.SetSynchronizationContext(syncContext);
                using var csvStream = new DeferredDoubleThrowStream([]);
                var csvReader = HeroParser.Csv.CreateAsyncStreamReader(csvStream, new CsvReadOptions(), leaveOpen: true);
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                SynchronizationContext.SetSynchronizationContext(previousContext);
                await csvReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                csvStream.Finish();
                await WaitForConditionAsync(() => csvStream.GetResultCalls == 1 && csvBufferField.GetValue(csvReader) is null, ct);
                Assert.Equal(0, syncContext.PostCount);

                // 3. FixedWidth AsyncStreamReader (both RawByteReadSource and SteadyStateRefillSource) under unpumped / throwing SyncContext
                byte[][] fwChunks = [[], "ROW1\n"u8.ToArray()];
                foreach (byte[] firstChunk in fwChunks)
                {
                    SynchronizationContext.SetSynchronizationContext(syncContext);
                    using var fwStream = new DeferredDoubleThrowStream(firstChunk);
                    var fwReader = FixedWidth.CreateAsyncStreamReader(fwStream, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8, leaveOpen: true);
                    if (firstChunk.Length > 0)
                    {
                        Assert.True(await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                    }

                    await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                    SynchronizationContext.SetSynchronizationContext(previousContext);
                    await fwReader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    fwStream.Finish();
                    await WaitForConditionAsync(
                        () => fwStream.GetResultCalls == 1 &&
                              fwCharBufferField.GetValue(fwReader) is null &&
                              fwByteBufferField.GetValue(fwReader) is null,
                        ct);
                    Assert.Equal(0, syncContext.PostCount);
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        }

        static async Task WaitForConditionAsync(Func<bool> condition, CancellationToken token)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                await Task.Delay(5, timeoutCts.Token);
            }
        }
    }

    private sealed class ProbeBackoutDoubleThrowPipeReader : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly ManualResetEventSlim allowProbeRecheck = new(false);
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int reads;
        private int outstanding;
        private int completeCalls;
        private int getResultCalls;
        private int probeState;

        public ManualResetEventSlim EnteredProbeRecheck { get; } = new(false);
        public int CompleteCalls => Volatile.Read(ref completeCalls);
        public int GetResultCalls => Volatile.Read(ref getResultCalls);
        public bool HasOutstandingRead => Volatile.Read(ref outstanding) != 0;

        public void ArmProbePause() => Volatile.Write(ref probeState, 1);
        public void ReleaseProbeRecheck() => allowProbeRecheck.Set();

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref outstanding, 1) != 0)
            {
                throw new InvalidOperationException("Prior read has not been advanced.");
            }

            if (Interlocked.Increment(ref reads) == 1)
            {
                core.Reset();
                return new ValueTask<ReadResult>(this, core.Version);
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public void Finish() => core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: true, isCompleted: false));

        public override void AdvanceTo(SequencePosition consumed) => Volatile.Write(ref outstanding, 0);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => Volatile.Write(ref outstanding, 0);
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => Interlocked.Increment(ref completeCalls);

        public ReadResult GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            int state = Volatile.Read(ref probeState);
            if (state == 1 && Interlocked.CompareExchange(ref probeState, 2, 1) == 1)
            {
                EnteredProbeRecheck.Set();
                _ = allowProbeRecheck.Wait(TimeSpan.FromSeconds(5));
                return ValueTaskSourceStatus.Pending;
            }

            return core.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");

        public void Dispose()
        {
            allowProbeRecheck.Set();
            EnteredProbeRecheck.Dispose();
            allowProbeRecheck.Dispose();
        }
    }

    private sealed class RecordingOrThrowingSyncContext(bool throwOnPost) : SynchronizationContext
    {
        private int postCount;

        public int PostCount => Volatile.Read(ref postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref postCount);
            if (throwOnPost)
            {
                throw new InvalidOperationException("SyncContext.Post is unavailable.");
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvTypedPipeReader_DisposeWhenCompleteThrows_StillDisposesLinkedCancellationSource()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var pipe = new CompleteThrowsPipeReader();
        var enumerator = Csv.DeserializeRecordsAsync<CoveragePerson>(pipe, cancellationToken: cts1.Token)
            .GetAsyncEnumerator(cts2.Token);

        FieldInfo? linkedCtsField = enumerator.GetType()
            .GetField("linkedCancellationSource", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(linkedCtsField);
        var linked = Assert.IsAssignableFrom<CancellationTokenSource>(linkedCtsField.GetValue(enumerator));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("complete-failed", ex.Message);
        Assert.Throws<ObjectDisposedException>(() => { _ = linked.Token; });
    }

    private sealed class CompleteThrowsPipeReader : PipeReader
    {
        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => throw new InvalidOperationException("complete-failed");

        public override ValueTask CompleteAsync(Exception? exception = null)
            => ValueTask.FromException(new InvalidOperationException("complete-failed"));

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task StreamReaders_DisposeWhilePollerInProbeWindow_WaitsForGetResultAndReturnsBuffers()
    {
        var ct = TestContext.Current.CancellationToken;
        FieldInfo? csvBufferField = typeof(HeroParser.SeparatedValues.Reading.Streaming.CsvAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwCharBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? fwByteBufferField = typeof(HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader)
            .GetField("byteBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(csvBufferField);
        Assert.NotNull(fwCharBufferField);
        Assert.NotNull(fwByteBufferField);

        // 1. CsvAsyncStreamReader: repeat DisposeAsync() while poller holds HANDOFF_ABORT_PROBING must block until GetResult runs and buffers return.
        {
            using var stream = new ProbeWindowStream([]);
            var csv = HeroParser.Csv.CreateAsyncStreamReader(stream, new CsvReadOptions(), leaveOpen: true);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await csv.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            stream.CompleteWithProbePause();
            Assert.True(stream.EnteredProbeWindow.Wait(TimeSpan.FromSeconds(5), ct));

            Task disposeWhileProbing = Task.Run(() => csv.DisposeAsync().AsTask(), ct);
            await Task.Delay(30, ct);
            Assert.False(disposeWhileProbing.IsCompleted);
            Assert.Equal(0, stream.GetResultCalls);

            stream.ReleaseProbeAdvance();
            await disposeWhileProbing.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, stream.GetResultCalls);
            Assert.Null(csvBufferField.GetValue(csv));
        }

        // 2. FixedWidthAsyncStreamReader across RawByteReadSource ([]) and SteadyStateRefillSource ("ROW1\n"), both DisposeAsync() and sync Dispose().
        foreach (byte[] firstChunk in new byte[][] { [], "ROW1\n"u8.ToArray() })
        {
            foreach (bool useAsyncDispose in new[] { true, false })
            {
                using var stream = new ProbeWindowStream(firstChunk);
                var fw = FixedWidth.CreateAsyncStreamReader(stream, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8, leaveOpen: true);
                if (firstChunk.Length > 0)
                {
                    Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                }

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

                await fw.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                stream.CompleteWithProbePause();
                Assert.True(stream.EnteredProbeWindow.Wait(TimeSpan.FromSeconds(5), ct));

                Task disposeWhileProbing = useAsyncDispose
                    ? Task.Run(() => fw.DisposeAsync().AsTask(), ct)
                    : Task.Run(fw.Dispose, ct);
                await Task.Delay(30, ct);
                Assert.False(disposeWhileProbing.IsCompleted);
                Assert.Equal(0, stream.GetResultCalls);

                stream.ReleaseProbeAdvance();
                await disposeWhileProbing.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(1, stream.GetResultCalls);
                Assert.Null(fwCharBufferField.GetValue(fw));
                Assert.Null(fwByteBufferField.GetValue(fw));
            }
        }
    }

    private sealed class ProbeWindowStream(byte[] firstChunk) : Stream, IValueTaskSource<int>
    {
        private readonly ManualResetEventSlim allowProbeAdvance = new(false);
        private ManualResetValueTaskSourceCore<int> core;
        private int reads;
        private int getResultCalls;
        private int probeState;

        public ManualResetEventSlim EnteredProbeWindow { get; } = new(false);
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
            int call = Interlocked.Increment(ref reads);
            if (call == 1 && firstChunk.Length > 0)
            {
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if ((firstChunk.Length == 0 && call == 1) || (firstChunk.Length > 0 && call == 2))
            {
                core.Reset();
                return new ValueTask<int>(this, core.Version);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public void CompleteWithProbePause()
        {
            Volatile.Write(ref probeState, 1);
            core.SetResult(0);
        }

        public void ReleaseProbeAdvance() => allowProbeAdvance.Set();

        public int GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            ValueTaskSourceStatus status = core.GetStatus(token);
            if (status != ValueTaskSourceStatus.Pending &&
                Volatile.Read(ref probeState) == 1 &&
                Interlocked.CompareExchange(ref probeState, 2, 1) == 1)
            {
                EnteredProbeWindow.Set();
                _ = allowProbeAdvance.Wait(TimeSpan.FromSeconds(5));
            }

            return status;
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                allowProbeAdvance.Set();
                allowProbeAdvance.Dispose();
                EnteredProbeWindow.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CsvTypedPipeReader_OverlappingDisposeRejected_PreservesLinkedCancellationAndScratchBuffer()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool cancelMethodToken in new[] { true, false })
        {
            using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pipe = new MultiSegmentThenAsyncPendingPipeReader(
                Encoding.UTF8.GetBytes("Name,Age\n" + new string('a', 600)),
                Encoding.UTF8.GetBytes(new string('b', 600) + ",30\n"),
                Encoding.UTF8.GetBytes("Bob,40\n"));

            await using var enumerator = Csv.DeserializeRecordsAsync<CoveragePerson>(pipe, cancellationToken: cts1.Token)
                .GetAsyncEnumerator(cts2.Token);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(30, enumerator.Current.Age);

            Type enumeratorType = enumerator.GetType();
            var linked = Assert.IsAssignableFrom<CancellationTokenSource>(
                enumeratorType.GetField("linkedCancellationSource", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(enumerator));
            FieldInfo scratchField = enumeratorType.GetField("scratchBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.NotNull(scratchField.GetValue(enumerator));

            ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
            await pipe.EnteredSecondRead.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(pendingMove.IsCompleted);

            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.False(linked.Token.IsCancellationRequested);
            Assert.NotNull(scratchField.GetValue(enumerator));

            if (cancelMethodToken)
            {
                cts1.Cancel();
            }
            else
            {
                cts2.Cancel();
            }

            // Even if data becomes ready after cancellation, the preserved linked token must fail with OperationCanceledException.
            pipe.ReleaseSecondReadIfNotCanceled();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Null(scratchField.GetValue(enumerator));
            Assert.Throws<ObjectDisposedException>(() => { _ = linked.Token; });
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task AsyncStreamReaders_PausedReadDisposedLeaveOpen_NeverConsumesSecondRead()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool syncBlockingMode in new[] { true, false })
        {
            // 1. CsvAsyncStreamReader with leaveOpen: true
            {
                using var stream = new PausedPartialRowStream(
                    Encoding.UTF8.GetBytes("a,b"),
                    Encoding.UTF8.GetBytes("c,d\n"),
                    syncBlockingMode);
                await using var reader = Csv.CreateAsyncStreamReader(stream, leaveOpen: true);

                ValueTask<bool> pendingMove = reader.MoveNextAsync(ct);
                await stream.EnteredFirstRead.WaitAsync(TimeSpan.FromSeconds(5), ct);

                await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(stream.IsDisposed);

                stream.ReleaseFirstRead();

                await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                    await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(1, stream.ReadCalls);

                byte[] remaining = new byte[4];
                int rest = stream.Read(remaining, 0, remaining.Length);
                Assert.Equal("c,d\n", Encoding.UTF8.GetString(remaining, 0, rest));
            }

            // 2. FixedWidthAsyncStreamReader (steady-state line-based path) with leaveOpen: true
            {
                using var stream = new PausedPartialRowStream(
                    Encoding.UTF8.GetBytes("ab"),
                    Encoding.UTF8.GetBytes("cd\n"),
                    syncBlockingMode);
                var options = new FixedWidthReadOptions { HasHeaderRow = false };
                await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options, Encoding.UTF8, leaveOpen: true);

                ValueTask<bool> pendingMove = reader.MoveNextAsync(ct);
                await stream.EnteredFirstRead.WaitAsync(TimeSpan.FromSeconds(5), ct);

                await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(stream.IsDisposed);

                stream.ReleaseFirstRead();

                await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                    await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(1, stream.ReadCalls);

                byte[] remaining = new byte[3];
                int rest = stream.Read(remaining, 0, remaining.Length);
                Assert.Equal("cd\n", Encoding.UTF8.GetString(remaining, 0, rest));
            }
        }
    }

    private sealed class MultiSegmentThenAsyncPendingPipeReader(byte[] seg1, byte[] seg2, byte[] delayedRow) : PipeReader
    {
        private readonly TaskCompletionSource enteredSecondRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ReadResult> secondReadTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration secondReadReg;
        private SequencePosition consumedPosition;
        private int readCalls;

        public Task EnteredSecondRead => enteredSecondRead.Task;

        public void ReleaseSecondReadIfNotCanceled()
            => _ = secondReadTcs.TrySetResult(new ReadResult(new ReadOnlySequence<byte>(delayedRow), isCanceled: false, isCompleted: true));

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref readCalls);
            if (call == 1)
            {
                var firstSegment = new LinkedBufferSegment(seg1, 0);
                var secondSegment = firstSegment.Append(seg2);
                var seq = new ReadOnlySequence<byte>(firstSegment, 0, secondSegment, seg2.Length);
                return ValueTask.FromResult(new ReadResult(seq, isCanceled: false, isCompleted: false));
            }

            if (call == 2)
            {
                enteredSecondRead.TrySetResult();
                secondReadReg = cancellationToken.Register(static state =>
                {
                    var tcs = (TaskCompletionSource<ReadResult>)state!;
                    _ = tcs.TrySetCanceled();
                }, secondReadTcs);
                return new ValueTask<ReadResult>(secondReadTcs.Task);
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) => consumedPosition = consumed;
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => consumedPosition = consumed;
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => secondReadReg.Dispose();

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            secondReadReg.Dispose();
            return ValueTask.CompletedTask;
        }

        public override bool TryRead(out ReadResult result)
        {
            _ = consumedPosition;
            result = default;
            return false;
        }

        private sealed class LinkedBufferSegment : ReadOnlySequenceSegment<byte>
        {
            public LinkedBufferSegment(ReadOnlyMemory<byte> memory, long runningIndex)
            {
                Memory = memory;
                RunningIndex = runningIndex;
            }

            public LinkedBufferSegment Append(ReadOnlyMemory<byte> memory)
            {
                var next = new LinkedBufferSegment(memory, RunningIndex + Memory.Length);
                Next = next;
                return next;
            }
        }
    }

    private sealed class PausedPartialRowStream(byte[] firstChunk, byte[] remainingChunk, bool syncBlockingMode) : Stream
    {
        private readonly TaskCompletionSource enteredFirstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim releaseFirstSync = new(initialState: false);
        private readonly TaskCompletionSource<int> releaseFirstAsync = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int readCalls;
        private int remainingOffset;
        private bool disposed;
        private Memory<byte> pendingAsyncDestination;

        public Task EnteredFirstRead => enteredFirstRead.Task;
        public int ReadCalls => Volatile.Read(ref readCalls);
        public bool IsDisposed => Volatile.Read(ref disposed);

        public override bool CanRead => !disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void ReleaseFirstRead()
        {
            if (syncBlockingMode)
            {
                releaseFirstSync.Set();
            }
            else
            {
                firstChunk.CopyTo(pendingAsyncDestination);
                _ = releaseFirstAsync.TrySetResult(firstChunk.Length);
            }
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            int toCopy = Math.Min(count, remainingChunk.Length - remainingOffset);
            remainingChunk.AsSpan(remainingOffset, toCopy).CopyTo(buffer.AsSpan(offset, toCopy));
            remainingOffset += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            int call = Interlocked.Increment(ref readCalls);
            if (call == 1)
            {
                if (syncBlockingMode)
                {
                    return new ValueTask<int>(Task.Run(() =>
                    {
                        enteredFirstRead.TrySetResult();
                        _ = releaseFirstSync.Wait(TimeSpan.FromSeconds(5), cancellationToken);
                        firstChunk.CopyTo(buffer);
                        return firstChunk.Length;
                    }, cancellationToken));
                }

                pendingAsyncDestination = buffer;
                enteredFirstRead.TrySetResult();
                return new ValueTask<int>(releaseFirstAsync.Task);
            }

            int toCopy = Math.Min(buffer.Length, remainingChunk.Length - remainingOffset);
            remainingChunk.AsSpan(remainingOffset, toCopy).CopyTo(buffer.Span);
            remainingOffset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Volatile.Write(ref disposed, true);
                releaseFirstSync.Set();
                releaseFirstSync.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Volatile.Write(ref disposed, true);
            releaseFirstSync.Set();
            return ValueTask.CompletedTask;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task PipeSequenceReaders_CompleteAsyncWakesPollerIntoProbeWindow_WaitsForGetResultBeforeReturningOrThrowing()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (int completeMode in new[] { 0, 1, 2 }) // 0 = succeed, 1 = throw sync, 2 = throw async
        {
            // 1. CsvPipeSequenceReader
            {
                using var pipe = new ProbeOnCompletePendingPipeReader("a,b\n"u8.ToArray(), completeMode);
                var reader = Csv.CreatePipeSequenceReader(pipe, new CsvReadOptions());
                Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                Task disposeTask = reader.DisposeAsync().AsTask();
                await pipe.EnteredProbeWindow.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(disposeTask.IsCompleted);
                Assert.Equal(0, pipe.GetResultCalls);

                pipe.ReleaseProbeAdvance();
                if (completeMode == 0)
                {
                    await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                else
                {
                    var closeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("complete-fault", closeEx.Message);
                }

                Assert.Equal(1, pipe.GetResultCalls);
            }

            // 2. FixedWidthPipeSequenceReader via FixedWidth.ReadFromPipeReaderAsync
            {
                using var pipe = new ProbeOnCompletePendingPipeReader("ROW1\n"u8.ToArray(), completeMode);
                var enumerator = FixedWidth.ReadFromPipeReaderAsync(
                    pipe,
                    new FixedWidthReadOptions { HasHeaderRow = false },
                    ct).GetAsyncEnumerator(ct);
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("reg-fault", regEx.Message);

                Task disposeTask = enumerator.DisposeAsync().AsTask();
                await pipe.EnteredProbeWindow.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(disposeTask.IsCompleted);
                Assert.Equal(0, pipe.GetResultCalls);

                pipe.ReleaseProbeAdvance();
                if (completeMode == 0)
                {
                    await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                else
                {
                    var closeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.Equal("complete-fault", closeEx.Message);
                }

                Assert.Equal(1, pipe.GetResultCalls);
            }
        }
    }

    private sealed class ProbeOnCompletePendingPipeReader(byte[] firstChunk, int completeMode) : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly TaskCompletionSource enteredProbeWindow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim allowProbeAdvance = new(initialState: false);
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private int reads;
        private int completed;
        private int probeState;
        private int getResultCalls;

        public Task EnteredProbeWindow => enteredProbeWindow.Task;
        public int GetResultCalls => Volatile.Read(ref getResultCalls);
        public void ReleaseProbeAdvance() => allowProbeAdvance.Set();

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref reads);
            if (call == 1)
            {
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(firstChunk), isCanceled: false, isCompleted: false));
            }

            core.Reset();
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null)
        {
            if (Interlocked.Exchange(ref completed, 1) == 0)
            {
                Volatile.Write(ref probeState, 1);
                core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
                _ = enteredProbeWindow.Task.Wait(TimeSpan.FromSeconds(5));
            }
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Complete(exception);
            return completeMode switch
            {
                1 => throw new InvalidOperationException("complete-fault"),
                2 => ValueTask.FromException(new InvalidOperationException("complete-fault")),
                _ => ValueTask.CompletedTask
            };
        }

        public ReadResult GetResult(short token)
        {
            Interlocked.Increment(ref getResultCalls);
            return core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            ValueTaskSourceStatus status = core.GetStatus(token);
            if (status != ValueTaskSourceStatus.Pending &&
                Volatile.Read(ref probeState) == 1 &&
                Interlocked.CompareExchange(ref probeState, 2, 1) == 1)
            {
                enteredProbeWindow.TrySetResult();
                _ = allowProbeAdvance.Wait(TimeSpan.FromSeconds(5));
            }

            return status;
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("reg-fault");

        public void Dispose()
        {
            allowProbeAdvance.Set();
            allowProbeAdvance.Dispose();
        }
    }
}
