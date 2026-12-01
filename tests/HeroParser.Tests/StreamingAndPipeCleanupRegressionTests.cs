using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.SeparatedValues.Core;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed partial class StreamingAndPipeCleanupRegressionTests
{
    [GenerateBinder]
    public sealed class SamplePerson
    {
        public string? Name { get; set; }
    }

    [GenerateBinder]
    public sealed class SampleFixedRecord
    {
        [PositionalMap(Start = 0, Length = 4)]
        public string? Code { get; set; }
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

                ValueTask<bool> firstAttempt = csv.MoveNextAsync(ct);
                await csvStream.WaitForAbandonedCompletionAsync();

                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await firstAttempt.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Contains("reg-fault", regEx.Message, StringComparison.Ordinal);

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

                ValueTask<bool> firstAttempt = fw.MoveNextAsync(ct);
                await fwInitialStream.WaitForAbandonedCompletionAsync();

                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await firstAttempt.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Contains("reg-fault", regEx.Message, StringComparison.Ordinal);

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

                ValueTask<bool> firstAttempt = fw.MoveNextAsync(ct);
                await fwSteadyStream.WaitForAbandonedCompletionAsync();

                var regEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await firstAttempt.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Contains("reg-fault", regEx.Message, StringComparison.Ordinal);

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

    [Fact(Timeout = 15_000)]
    public async Task AsyncEnumDisposables_DelayedCleanupUnderNonPumpingSyncContext_DoNotCaptureSyncContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var nonPumping = new RecordingNonPumpingSyncContext();
        var priorSync = SynchronizationContext.Current;

        // 1. Csv FromStreamAsync(leaveOpen: false) with delayed async stream DisposeAsync
        {
            await using var stream = new DelayedDisposeAsyncStream("Name\nAlice\n"u8.ToArray());
            var enumerator = Csv.Read<SamplePerson>().FromStreamAsync(stream, leaveOpen: false, ct).GetAsyncEnumerator(ct);
            SynchronizationContext.SetSynchronizationContext(nonPumping);
            ValueTask<bool> first;
            try
            {
                first = enumerator.MoveNextAsync();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }

            Assert.True(await first.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("Alice", enumerator.Current.Name);

            SynchronizationContext.SetSynchronizationContext(nonPumping);
            ValueTask disposeTask;
            try
            {
                disposeTask = enumerator.DisposeAsync();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }

            await stream.WaitUntilDisposeStartedAsync(ct);
            stream.CompleteDispose();
            await disposeTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(0, nonPumping.PostCount);
        }

        // 2. FixedWidth UTF-16 FromPipeReaderAsync with delayed async PipeReader.CompleteAsync
        {
            var pipe = new DelayedCompletePipeReader(Encoding.Unicode.GetBytes("ABCD\nEFGH\n"));
            var enumerator = FixedWidth.Read<SampleFixedRecord>().WithEncoding(Encoding.Unicode).FromPipeReaderAsync(pipe, ct).GetAsyncEnumerator(ct);
            SynchronizationContext.SetSynchronizationContext(nonPumping);
            ValueTask<bool> first;
            try
            {
                first = enumerator.MoveNextAsync();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }

            Assert.True(await first.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ABCD", enumerator.Current.Code);

            SynchronizationContext.SetSynchronizationContext(nonPumping);
            ValueTask disposeTask;
            try
            {
                disposeTask = enumerator.DisposeAsync();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorSync);
            }

            await pipe.WaitUntilCompleteStartedAsync(ct);
            pipe.CompleteFinish();
            await disposeTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(0, nonPumping.PostCount);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidthUtf16PipeReader_SharedPipeWhileAbandonedReadInAdvanceTo_WaitsBeforeReading()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pipe = new CrossReaderPausedDrainPipeReader("{\"a\":1}\n"u8.ToArray(), ct);

        var jsonl = Jsonl.ReadLinesAsync(pipe, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await jsonl.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await jsonl.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        await jsonl.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

        Task drainTask = pipe.CompleteAbandonedReadAndWaitAsync(pauseInAdvance: true);
        pipe.WaitUntilDrainEnteredAdvance();

        var enumerator = FixedWidth.Read<SampleFixedRecord>()
            .WithEncoding(Encoding.Unicode)
            .FromPipeReaderAsync(pipe, ct)
            .GetAsyncEnumerator(ct);
        Task<bool> moveTask = enumerator.MoveNextAsync().AsTask();
        await Task.Delay(50, ct);
        Assert.False(moveTask.IsCompleted);
        Assert.Equal(2, pipe.ReadCalls);

        pipe.ReleaseDrainAdvance();
        await drainTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await moveTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidthPipeReader_StrictUtf8CommentWithInvalidBytes_ThrowsDecoderFallbackException()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [(byte)'#', (byte)' ', 0xFF, (byte)'\n', (byte)'A', (byte)'B', (byte)'C', (byte)'D', (byte)'\n'];
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var options = new FixedWidthReadOptions { CommentCharacter = '#', HasHeaderRow = false };

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (SampleFixedRecord _ in FixedWidth.DeserializeRecordsAsync<SampleFixedRecord>(pipe.Reader, options, strictUtf8, cancellationToken: ct))
            {
            }
        }).WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_AdvanceToThrowsOnLimitViolation_PreservesParserLimitException()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. CsvPipeSequenceReader MaxInputSize
        {
            var pipe = new ThrowOnAdvancePipeReader("a,b\n1234567890\n"u8.ToArray());
            await using var reader = Csv.CreatePipeSequenceReader(pipe, new CsvReadOptions { MaxInputSize = 4 });
            var ex = await Assert.ThrowsAsync<CsvException>(async () =>
                await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(CsvErrorCode.InvalidOptions, ex.ErrorCode);
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync MaxInputSize
        {
            var pipe = new ThrowOnAdvancePipeReader("1234567890\n"u8.ToArray());
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(
                pipe,
                new FixedWidthReadOptions { MaxInputSize = 4 },
                ct).GetAsyncEnumerator(ct);
            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(FixedWidthErrorCode.InvalidOptions, ex.ErrorCode);
        }

        // 3. Jsonl.ReadLinesAsync MaxLineSizeBytes
        {
            var pipe = new ThrowOnAdvancePipeReader("{\"Name\":\"TooLongForFourBytes\"}\n"u8.ToArray());
            await using var enumerator = Jsonl.ReadLinesAsync(pipe, new JsonlReadOptions { MaxLineSizeBytes = 4 }, ct).GetAsyncEnumerator(ct);
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(JsonlErrorCode.LineTooLong, ex.ErrorCode);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlDeserializeRecordsAsync_InvalidOptionsOnOwnedStream_ThrowsAndDisposesStream()
    {
        var ct = TestContext.Current.CancellationToken;
        var invalidOptions = new JsonlReadOptions { MaxLineSizeBytes = 0 };

        // 1. Reflection overload with ThrowOnDisposeAsyncStream(leaveOpen: false)
        {
            await using var stream = new ThrowOnDisposeAsyncStream("{\"Name\":\"Alice\"}\n"u8.ToArray());
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.DeserializeRecordsAsync<SamplePerson>(stream, invalidOptions, leaveOpen: false, ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(JsonlErrorCode.InvalidOptions, ex.ErrorCode);
            Assert.Equal(1, stream.DisposeCalls);
        }

        // 2. JsonTypeInfo<T> overload with ThrowOnDisposeAsyncStream(leaveOpen: false)
        {
            await using var stream = new ThrowOnDisposeAsyncStream("{\"Name\":\"Alice\"}\n"u8.ToArray());
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
            {
                await foreach (SamplePerson _ in Jsonl.DeserializeRecordsAsync(
                    stream,
                    SamplePersonJsonContext.Default.SamplePerson,
                    invalidOptions,
                    leaveOpen: false,
                    ct))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(JsonlErrorCode.InvalidOptions, ex.ErrorCode);
            Assert.Equal(1, stream.DisposeCalls);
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
        private readonly ManualResetEventSlim enteredGetResult = new(false);
        private readonly ManualResetEventSlim allowGetResultFinish = new(false);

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
            else
            {
                allowGetResultFinish.Set();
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
            if (!delayCompletion)
            {
                enteredGetResult.Set();
                _ = allowGetResultFinish.Wait(TimeSpan.FromSeconds(5), testToken);
            }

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
                    new Thread(() => continuation(state)) { IsBackground = true }.Start();
                    Assert.True(enteredGetResult.Wait(TimeSpan.FromSeconds(5), testToken));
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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                allowGetResultFinish.Set();
                allowGetResultFinish.Dispose();
                enteredGetResult.Dispose();
            }

            base.Dispose(disposing);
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

        public int ReadCalls => Volatile.Read(ref reads);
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

    private sealed class RecordingNonPumpingSyncContext : SynchronizationContext
    {
        private int postCount;
        public int PostCount => Volatile.Read(ref postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref postCount);
            // Intentionally do not invoke d(state) to expose any SynchronizationContext capture.
        }
    }

    private sealed class DelayedDisposeAsyncStream(byte[] payload) : MemoryStream(payload)
    {
        private readonly TaskCompletionSource disposeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource disposeFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilDisposeStartedAsync(CancellationToken ct)
            => disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        public void CompleteDispose() => disposeFinish.TrySetResult();

        public override async ValueTask DisposeAsync()
        {
            base.Dispose();
            disposeStarted.TrySetResult();
            await disposeFinish.Task.ConfigureAwait(false);
        }
    }

    private sealed class DelayedCompletePipeReader(byte[] payload) : PipeReader
    {
        private readonly TaskCompletionSource completeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource completeFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool served;

        public Task WaitUntilCompleteStartedAsync(CancellationToken ct)
            => completeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        public void CompleteFinish() => completeFinish.TrySetResult();

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        public override async ValueTask CompleteAsync(Exception? exception = null)
        {
            completeStarted.TrySetResult();
            await completeFinish.Task.ConfigureAwait(false);
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (!served)
            {
                served = true;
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

    [Fact(Timeout = 15_000)]
    public async Task FixedWidthPipeReader_ReplacementCharComment_RawMatchesLiteralUtf8WhileTypedMatchesDecoderReplacement()
    {
        var ct = TestContext.Current.CancellationToken;

        // Raw byte reader (encoding is null) matches literal UTF-8 bytes EF BF BD for '\uFFFD',
        // retaining malformed UTF-8 FF 41 0A as a data row while skipping EF BF BD 42 0A.
        byte[] rawPayload = [0xFF, (byte)'A', (byte)'\n', 0xEF, 0xBF, 0xBD, (byte)'B', (byte)'\n'];
        var rawOptions = new FixedWidthReadOptions
        {
            CommentCharacter = '\uFFFD',
            HasHeaderRow = false
        };
        var rawPipe = PipeReader.Create(new ReadOnlySequence<byte>(rawPayload));
        List<byte[]> rawRows = [];
        try
        {
            await foreach (FixedWidthPipeRow row in FixedWidth.ReadFromPipeReaderAsync(rawPipe, rawOptions, ct))
            {
                rawRows.Add(row.RawRecord.ToArray());
            }
        }
        finally
        {
            await rawPipe.CompleteAsync();
        }

        Assert.Single(rawRows);
        Assert.Equal([0xFF, (byte)'A'], rawRows[0]);

        // Typed reader with explicit Encoding.UTF8 enables decoder-replacement matching for '\uFFFD',
        // skipping both malformed UTF-8 FF ... and EF BF BD ... when leading decoded char is '\uFFFD'.
        byte[] typedPayload =
        [
            0xFF, (byte)'A', (byte)'B', (byte)'C', (byte)'\n',
            (byte)'D', (byte)'E', (byte)'F', (byte)'G', (byte)'\n'
        ];
        var typedPipe = PipeReader.Create(new ReadOnlySequence<byte>(typedPayload));
        List<string?> typedRecords = [];
        try
        {
            await foreach (SampleFixedRecord rec in FixedWidth.Read<SampleFixedRecord>()
                .WithCommentCharacter('\uFFFD')
                .WithoutHeader()
                .WithEncoding(Encoding.UTF8)
                .FromPipeReaderAsync(typedPipe, ct))
            {
                typedRecords.Add(rec.Code);
            }
        }
        finally
        {
            await typedPipe.CompleteAsync();
        }

        Assert.Equal(["DEFG"], typedRecords);
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_CancellationWhenAdvanceToThrowsOnce_ReleasesActiveReadOnRetryAndDispose()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. CsvPipeSequenceReader & Csv.ReadFromPipeReaderAsync retry after canceled read + transient AdvanceTo throw.
        {
            var cancelPipe = new Pipe();
            await cancelPipe.Writer.WriteAsync("a,b\n1,2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await cancelPipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            cancelPipe.Reader.CancelPendingRead();
            var cancelProxy = new ThrowOnceAdvancePipeReader(cancelPipe.Reader);
            await using var seqReader = Csv.CreatePipeSequenceReader(cancelProxy, new CsvReadOptions());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", seqReader.Current[0].ToString());
            Assert.True(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("1", seqReader.Current[0].ToString());
            Assert.False(await seqReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("a,b\n1,2\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Reader.CancelPendingRead();
            var proxy = new ThrowOnceAdvancePipeReader(pipe.Reader);
            await using var enumerator = Csv.ReadFromPipeReaderAsync(proxy, new CsvReadOptions(), ct).GetAsyncEnumerator(ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("a", enumerator.Current[0].ToString());
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("1", enumerator.Current[0].ToString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. FixedWidth.ReadFromPipeReaderAsync retry after CancelPendingRead + transient AdvanceTo throw.
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync("ROW1\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipe.Reader.CancelPendingRead();
            var proxy = new ThrowOnceAdvancePipeReader(pipe.Reader);
            await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(
                proxy,
                new FixedWidthReadOptions { HasHeaderRow = false },
                ct).GetAsyncEnumerator(ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("ROW1", enumerator.Current.ToDecodedString());
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 3. Jsonl.ReadLinesAsync: Subcase A retry after CancelPendingRead + transient AdvanceTo throw;
        //    Subcase B DisposeAsync after transient AdvanceTo throw releases the active read on inner PipeReader before reopening.
        {
            var pipeA = new Pipe();
            await pipeA.Writer.WriteAsync("{\"Name\":\"A\"}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipeA.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipeA.Reader.CancelPendingRead();
            var proxyA = new ThrowOnceAdvancePipeReader(pipeA.Reader);
            await using var enumA = Jsonl.ReadLinesAsync(proxyA, cancellationToken: ct).GetAsyncEnumerator(ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"Name\":\"A\"}", enumA.Current.ToString());
            Assert.False(await enumA.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            await pipeA.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var pipeB = new Pipe();
            await pipeB.Writer.WriteAsync("{\"Name\":\"B\"}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipeB.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            pipeB.Reader.CancelPendingRead();
            var proxyB = new ThrowOnceAdvancePipeReader(pipeB.Reader);
            await using (IAsyncEnumerator<JsonlLine> enumB = Jsonl.ReadLinesAsync(proxyB, cancellationToken: ct).GetAsyncEnumerator(ct))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await enumB.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            List<string> reopened = [];
            await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipeB.Reader, cancellationToken: ct))
            {
                reopened.Add(line.ToString());
            }

            Assert.Equal(["{\"Name\":\"B\"}"], reopened);
            await pipeB.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlPipeLineReader_OversizedLineOnOpenPipe_ReopenedReaderReadsBufferedAndSubsequentLines()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("oversized-line\n{\"Name\":\"Valid\"}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

        await using (IAsyncEnumerator<JsonlLine> first = Jsonl.ReadLinesAsync(
            pipe.Reader,
            new JsonlReadOptions { MaxLineSizeBytes = 8 },
            ct).GetAsyncEnumerator(ct))
        {
            var ex = await Assert.ThrowsAsync<JsonlException>(async () =>
                await first.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(JsonlErrorCode.LineTooLong, ex.ErrorCode);
        }

        // First reader marked the scanned bytes as examined to release writer backpressure; appending new data
        // on the still-open pipe wakes the reopened reader and yields both the buffered valid line and the new one.
        await pipe.Writer.WriteAsync("{\"Name\":\"Next\"}\n"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        await using (IAsyncEnumerator<JsonlLine> second = Jsonl.ReadLinesAsync(
            pipe.Reader,
            new JsonlReadOptions { MaxLineSizeBytes = 64 },
            ct).GetAsyncEnumerator(ct))
        {
            Assert.True(await second.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"Name\":\"Valid\"}", second.Current.ToString());

            Assert.True(await second.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"Name\":\"Next\"}", second.Current.ToString());

            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(await second.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        await pipe.Reader.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private sealed class ThrowOnceAdvancePipeReader(PipeReader inner) : PipeReader
    {
        private int advanceCalls;

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (Interlocked.Increment(ref advanceCalls) == 1)
            {
                throw new InvalidOperationException("transient-advance");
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
