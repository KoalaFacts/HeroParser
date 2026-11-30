using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;
using HeroParser.JsonLines;
using HeroParser.SeparatedValues.Core;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed partial class StreamingAndPipeCleanupRegressionTests
{
    public sealed class SamplePerson
    {
        public string? Name { get; set; }
    }

    [JsonSerializable(typeof(SamplePerson))]
    private sealed partial class SamplePersonJsonContext : JsonSerializerContext;

    [Fact(Timeout = 15_000)]
    public async Task AsyncStreamReaders_AbandonedReadCrossesMaxInputSize_RetryThrowsLimitException()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (bool delayCompletion in new[] { false, true })
        {
            // 1. CSV: first partial row ("12345", 5 bytes) leaves caller waiting for a newline;
            // abandoned second read ("6789\n", 5 bytes) pushes BytesRead to 10 > MaxInputSize (8).
            using (var csvStream = new RegistrationAbortSizeStream("12345"u8.ToArray(), "6789\n"u8.ToArray(), delayCompletion, ct))
            {
                await using var csv = Csv.CreateAsyncStreamReader(
                    csvStream,
                    new CsvReadOptions { MaxInputSize = 8 },
                    leaveOpen: true,
                    bufferSize: 4096);

                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Contains("reg-fault", regEx.Message, StringComparison.Ordinal);

                await csvStream.WaitForAbandonedCompletionAsync();

                var limitEx = await Assert.ThrowsAsync<CsvException>(async () =>
                    await csv.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(CsvErrorCode.InvalidOptions, limitEx.ErrorCode);
            }

            // 2. Fixed-Width RawByteReadSource (initial BOM detection with partial 0xEF prefix):
            // abandoned second read ([0xBB, 0xBF, "ROW123456\n"]) > MaxInputSize (8) followed by EOF.
            using (var fwInitialStream = new RegistrationAbortSizeStream([0xEF], [0xBB, 0xBF, .. "ROW123456\n"u8], delayCompletion, ct))
            {
                await using var fw = FixedWidth.CreateAsyncStreamReader(
                    fwInitialStream,
                    new FixedWidthReadOptions { HasHeaderRow = false, MaxInputSize = 8 },
                    Encoding.UTF8,
                    leaveOpen: true,
                    bufferSize: 128);

                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Contains("reg-fault", regEx.Message, StringComparison.Ordinal);

                await fwInitialStream.WaitForAbandonedCompletionAsync();

                var limitEx = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(FixedWidthErrorCode.InvalidOptions, limitEx.ErrorCode);
            }

            // 3. Fixed-Width SteadyStateRefillSource: first read emits "ROW1\n" (5 bytes),
            // abandoned second read delivers "ROW234\n" (7 bytes) => 12 > MaxInputSize (8) followed by EOF.
            using (var fwSteadyStream = new RegistrationAbortSizeStream("ROW1\n"u8.ToArray(), "ROW234\n"u8.ToArray(), delayCompletion, ct))
            {
                await using var fw = FixedWidth.CreateAsyncStreamReader(
                    fwSteadyStream,
                    new FixedWidthReadOptions { HasHeaderRow = false, MaxInputSize = 8 },
                    Encoding.UTF8,
                    leaveOpen: true,
                    bufferSize: 128);

                Assert.True(await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("ROW1", fw.Current.RawRecord.ToString());

                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Contains("reg-fault", regEx.Message, StringComparison.Ordinal);

                await fwSteadyStream.WaitForAbandonedCompletionAsync();

                var limitEx = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                    await fw.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(FixedWidthErrorCode.InvalidOptions, limitEx.ErrorCode);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlPipeReaders_PrimaryFailureWhenCleanupThrows_PreservesJsonlExceptionAndNormalCleanupStillThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] badPayload = "{bad}\n"u8.ToArray();
        byte[] twoValidRows = "{\"Name\":\"Alice\"}\n{\"Name\":\"Bob\"}\n"u8.ToArray();

        // 1. FromPipeReaderAsync: malformed JSON preserves JsonlException(LineNumber == 1) when AdvanceTo throws.
        {
            var pipe = new ThrowOnAdvancePipeReader(badPayload);
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.Read<SamplePerson>().FromPipeReaderAsync(pipe, ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, ex.LineNumber);
        }

        // 2. FromPipeReaderAsync: MaxRowCount exceeded preserves JsonlException(TooManyRows, LineNumber == 2) when AdvanceTo throws.
        {
            var pipe = new ThrowOnAdvancePipeReader(twoValidRows);
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.Read<SamplePerson>().WithMaxRowCount(1).FromPipeReaderAsync(pipe, ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(JsonlErrorCode.TooManyRows, ex.ErrorCode);
            Assert.Equal(2, ex.LineNumber);
        }

        // 3. DeserializeRecordsAsync<T>(PipeReader): malformed JSON preserves JsonlException when AdvanceTo throws.
        {
            var pipe = new ThrowOnAdvancePipeReader(badPayload);
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.DeserializeRecordsAsync<SamplePerson>(pipe, cancellationToken: ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, ex.LineNumber);
        }

        // 4. DeserializeRecordsAsync<T>(PipeReader, JsonTypeInfo<T>): malformed JSON preserves JsonlException when AdvanceTo throws.
        {
            var pipe = new ThrowOnAdvancePipeReader(badPayload);
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.DeserializeRecordsAsync(
                    pipe,
                    SamplePersonJsonContext.Default.SamplePerson,
                    cancellationToken: ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, ex.LineNumber);
        }

        // 5. DeserializeRecordsAsync<T>(Stream, leaveOpen: false): malformed JSON preserves JsonlException when DisposeAsync throws.
        {
            await using var reflectionStream = new ThrowOnDisposeAsyncStream(badPayload);
            var refEx = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.DeserializeRecordsAsync<SamplePerson>(reflectionStream, leaveOpen: false, cancellationToken: ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, refEx.LineNumber);
            Assert.Equal(1, reflectionStream.DisposeCalls);

            await using var typedStream = new ThrowOnDisposeAsyncStream(badPayload);
            var typedEx = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.DeserializeRecordsAsync(
                    typedStream,
                    SamplePersonJsonContext.Default.SamplePerson,
                    leaveOpen: false,
                    cancellationToken: ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, typedEx.LineNumber);
            Assert.Equal(1, typedStream.DisposeCalls);
        }

        // 6. Normal completion & early break when AdvanceTo throws still surface "advance-failed".
        foreach (bool earlyBreak in new[] { false, true })
        {
            var builderPipe = new ThrowOnAdvancePipeReader(twoValidRows);
            var builderEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.Read<SamplePerson>().FromPipeReaderAsync(builderPipe, ct))
                {
                    if (earlyBreak)
                        break;
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("advance-failed", builderEx.Message);

            var staticPipe = new ThrowOnAdvancePipeReader(twoValidRows);
            var staticEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.DeserializeRecordsAsync(
                    staticPipe,
                    SamplePersonJsonContext.Default.SamplePerson,
                    cancellationToken: ct))
                {
                    if (earlyBreak)
                        break;
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("advance-failed", staticEx.Message);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_SharedPipeSecondReaderDisposeWhileFirstAbandonedReadInAdvanceTo_SerializesCompleteAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Reader 1 = Jsonl.ReadLinesAsync -> abandoned read, Reader 2 = CsvPipeSequenceReader (canceled MoveNextAsync, then DisposeAsync)
        await AssertCrossReaderSerializedCompleteAsync(
            pipe => Csv.CreatePipeSequenceReader(pipe, new CsvReadOptions()),
            async reader => await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await reader.MoveNextAsync(new CancellationToken(canceled: true)).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct)),
            reader => reader.DisposeAsync().AsTask(),
            ct);

        // 2. Reader 1 = Jsonl.ReadLinesAsync -> abandoned read, Reader 2 = FixedWidthPipeSequenceReader (canceled MoveNextAsync, then DisposeAsync)
        await AssertCrossReaderSerializedCompleteAsync(
            pipe => new HeroParser.FixedWidthPipeSequenceReader(pipe, new FixedWidthReadOptions { HasHeaderRow = false }, Encoding.UTF8),
            async reader => await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await reader.MoveNextAsync(new CancellationToken(canceled: true)).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct)),
            reader => reader.DisposeAsync().AsTask(),
            ct);

        // 3. Reader 1 = Jsonl.ReadLinesAsync -> abandoned read, Reader 2 = FixedWidth.ReadFromPipeReaderAsync (pre-canceled MoveNextAsync hits CompletePipeSafelyAsync)
        await AssertCrossReaderSerializedCompleteAsync(
            pipe =>
            {
                var canceledToken = new CancellationToken(canceled: true);
                return FixedWidth.ReadFromPipeReaderAsync(pipe, new FixedWidthReadOptions { HasHeaderRow = false }, canceledToken).GetAsyncEnumerator(canceledToken);
            },
            _ => Task.CompletedTask,
            async enumerator =>
            {
                try
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await enumerator.MoveNextAsync());
                }
                finally
                {
                    await enumerator.DisposeAsync();
                }
            },
            ct);

        // 4. Reader 1 = Jsonl.ReadLinesAsync -> abandoned read, Reader 2 = Csv.DeserializeRecordsAsync (canceled MoveNextAsync, then DisposeAsync)
        await AssertCrossReaderSerializedCompleteAsync(
            pipe =>
            {
                var canceledToken = new CancellationToken(canceled: true);
                return Csv.DeserializeRecordsAsync<SamplePerson>(pipe, cancellationToken: canceledToken).GetAsyncEnumerator(canceledToken);
            },
            async enumerator => await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct)),
            enumerator => enumerator.DisposeAsync().AsTask(),
            ct);

        static async Task AssertCrossReaderSerializedCompleteAsync<TSecond>(
            Func<CrossReaderPausedDrainPipeReader, TSecond> createSecond,
            Func<TSecond, Task> triggerRejectBeforeDispose,
            Func<TSecond, Task> runSerializedCompleteAsync,
            CancellationToken token)
            where TSecond : IAsyncDisposable
        {
            using var pipe = new CrossReaderPausedDrainPipeReader("{\"a\":1}\n"u8.ToArray(), token);

            var jsonl = Jsonl.ReadLinesAsync(pipe, cancellationToken: token).GetAsyncEnumerator(token);
            Assert.True(await jsonl.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));

            var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await jsonl.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("reg-fault", regEx.Message);

            await jsonl.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);

            Task drainTask = pipe.CompleteAbandonedReadAndWaitAsync(pauseInAdvance: true);
            pipe.WaitUntilDrainEnteredAdvance();

            TSecond second = createSecond(pipe);
            await triggerRejectBeforeDispose(second);

            Task secondCompleteTask = runSerializedCompleteAsync(second);
            await Task.Delay(50, token);
            Assert.False(secondCompleteTask.IsCompleted);
            Assert.False(pipe.CompleteCalledDuringAdvance);
            Assert.Equal(0, pipe.CompleteCalls);

            pipe.ReleaseDrainAdvance();
            await Task.WhenAll(drainTask, secondCompleteTask).WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.False(pipe.CompleteCalledDuringAdvance);
            Assert.Equal(1, pipe.CompleteCalls);
        }
    }

    private sealed class RegistrationAbortSizeStream(
        byte[] firstChunk,
        byte[] secondChunk,
        bool delayCompletion,
        CancellationToken testToken) : Stream, IValueTaskSource<int>
    {
        private int reads;
        private int onCompletedCalls;
        private int inAdvanceOrComplete;
        private Memory<byte> destination;
        private ManualResetValueTaskSourceCore<int> core;
        private readonly TaskCompletionSource callbackEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
                firstChunk.CopyTo(buffer.Span);
                return ValueTask.FromResult(firstChunk.Length);
            }

            if (call == 2)
            {
                destination = buffer;
                core.Reset();
                if (!delayCompletion)
                {
                    Volatile.Write(ref inAdvanceOrComplete, 1);
                }

                return new ValueTask<int>(this, core.Version);
            }

            return ValueTask.FromResult(0);
        }

        public async Task WaitForAbandonedCompletionAsync()
        {
            if (delayCompletion)
            {
                await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), testToken);
                await Task.Delay(30, testToken);
                secondChunk.CopyTo(destination.Span);
                core.SetResult(secondChunk.Length);
            }

            // Wait for background drain or synchronous drain to consume GetResult.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref inAdvanceOrComplete) != 2)
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for abandoned stream read to drain.");
                await Task.Delay(5, testToken);
            }
        }

        public int GetResult(short token)
        {
            int result = core.GetResult(token);
            Volatile.Write(ref inAdvanceOrComplete, 2);
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            int call = Interlocked.Increment(ref onCompletedCalls);
            if (call == 1)
            {
                if (!delayCompletion)
                {
                    secondChunk.CopyTo(destination.Span);
                    core.SetResult(secondChunk.Length);
                    _ = Task.Run(() => continuation(state), testToken);
                    throw new InvalidOperationException("reg-fault-callback-active");
                }

                throw new InvalidOperationException("reg-fault-before-register");
            }

            if (delayCompletion)
            {
                core.OnCompleted(continuation, state, token, flags);
                callbackEntered.TrySetResult();
            }
        }
    }

    private sealed class ThrowOnAdvancePipeReader(byte[] payload) : PipeReader
    {
        private bool readServed;

        public override void AdvanceTo(SequencePosition consumed) => throw new InvalidOperationException("advance-failed");
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => throw new InvalidOperationException("advance-failed");
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (!readServed)
            {
                readServed = true;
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

    private sealed class ThrowOnDisposeAsyncStream(byte[] payload) : MemoryStream(payload)
    {
        private int disposeCalls;
        public int DisposeCalls => Volatile.Read(ref disposeCalls);

        public override ValueTask DisposeAsync()
        {
            base.Dispose();
            if (Interlocked.Increment(ref disposeCalls) == 1)
            {
                return ValueTask.FromException(new InvalidOperationException("dispose-failed"));
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class CrossReaderPausedDrainPipeReader(byte[] firstChunk, CancellationToken testToken)
        : PipeReader, IValueTaskSource<ReadResult>, IDisposable
    {
        private readonly ManualResetEventSlim enteredDrainAdvance = new(false);
        private readonly ManualResetEventSlim releaseDrainAdvance = new(false);
        private int reads;
        private int onCompletedCalls;
        private int advancingCount;
        private int completeCalls;
        private int completeCalledDuringAdvance;
        private bool pauseNextAdvance;
        private ManualResetValueTaskSourceCore<ReadResult> core;
        private Action<object?>? storedContinuation;
        private object? storedState;

        public int CompleteCalls => Volatile.Read(ref completeCalls);
        public bool CompleteCalledDuringAdvance => Volatile.Read(ref completeCalledDuringAdvance) != 0;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (pauseNextAdvance)
            {
                pauseNextAdvance = false;
                Interlocked.Increment(ref advancingCount);
                try
                {
                    enteredDrainAdvance.Set();
                    Assert.True(releaseDrainAdvance.Wait(TimeSpan.FromSeconds(5), testToken));
                }
                finally
                {
                    Interlocked.Decrement(ref advancingCount);
                }
            }
        }

        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null)
        {
            if (Volatile.Read(ref advancingCount) > 0)
            {
                Volatile.Write(ref completeCalledDuringAdvance, 1);
            }

            Interlocked.Increment(ref completeCalls);
        }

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
                throw new OperationCanceledException("upstream-pipe-canceled");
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
            int call = Interlocked.Increment(ref onCompletedCalls);
            if (call == 1)
            {
                throw new InvalidOperationException("reg-fault");
            }

            storedState = state;
            Volatile.Write(ref storedContinuation, continuation);
        }

        public void Dispose()
        {
            enteredDrainAdvance.Dispose();
            releaseDrainAdvance.Dispose();
        }
    }
}
