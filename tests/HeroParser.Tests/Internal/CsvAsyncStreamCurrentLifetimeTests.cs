using System.Diagnostics.Tracing;
using System.Reflection;
using System.Text;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Streaming;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Streaming;
using HeroParser.Tests.Memory;
using Xunit;

namespace HeroParser.Tests.Internal;

[Collection(MemoryRegressionCollection.NAME)]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class CsvAsyncStreamCurrentLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_IsValidOnlyAfterSuccessfulMoveAndBeforeEof(bool enableSimd)
    {
        var options = new CsvReadOptions
        {
            UseSimdIfAvailable = enableSimd,
            TrackSourceLineNumbers = true
        };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ONE,1\nTWO,2\n"), writable: false);
        await using var reader = Csv.CreateAsyncStreamReader(stream, options, leaveOpen: true);

        Assert.Throws<InvalidOperationException>(() => Assert.Equal(0, reader.Current.LineNumber));

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, reader.Current.ColumnCount);
        Assert.Equal("ONE", reader.Current.GetString(0));
        Assert.Equal("1", reader.Current.GetString(1));
        Assert.Equal(1, reader.Current.LineNumber);
        Assert.Equal(1, reader.Current.SourceLineNumber);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, reader.Current.ColumnCount);
        Assert.Equal("TWO", reader.Current.GetString(0));
        Assert.Equal("2", reader.Current.GetString(1));
        Assert.Equal(2, reader.Current.LineNumber);
        Assert.Equal(2, reader.Current.SourceLineNumber);

        Assert.False(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => Assert.Equal(2, reader.Current.LineNumber));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCanceledMove_InvalidatesCurrentAndRetainsBufferedNextRow(bool enableSimd)
    {
        var options = new CsvReadOptions { UseSimdIfAvailable = enableSimd };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ONE,1\nTWO,2\n"), writable: false);
        await using var reader = Csv.CreateAsyncStreamReader(stream, options, leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ONE", reader.Current.GetString(0));

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.MoveNextAsync(canceled.Token).AsTask());
        Assert.Throws<InvalidOperationException>(() => Assert.Equal(1, reader.Current.LineNumber));

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("TWO", reader.Current.GetString(0));
        Assert.Equal("2", reader.Current.GetString(1));
        Assert.Equal(2, reader.Current.LineNumber);
        Assert.False(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_RejectsCurrentAndFurtherReads(bool enableSimd)
    {
        var options = new CsvReadOptions { UseSimdIfAvailable = enableSimd };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ONE,1\n"), writable: false);
        await using var reader = Csv.CreateAsyncStreamReader(stream, options, leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ONE", reader.Current.GetString(0));

        await reader.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => Assert.Equal(1, reader.Current.LineNumber));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => reader.MoveNextAsync(TestContext.Current.CancellationToken).AsTask());
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvAsyncStreamReader_DisposedDuringBufferGrowth_NeverConsumesSecondRead()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] firstChunk = new byte[4096];
        Array.Fill(firstChunk, (byte)'a');
        byte[] remainingChunk = "bb\n"u8.ToArray();

        using var stream = new SyncChunkThenRemainingStream(firstChunk, remainingChunk);
        using var listener = new BufferGrowthPauseEventListener(8192);
        await using var reader = Csv.CreateAsyncStreamReader(stream, leaveOpen: true, bufferSize: 4096);

        Task<bool> pendingMoveTask = Task.Run(async () =>
        {
            listener.ArmCurrentThread();
            return await reader.MoveNextAsync(ct).ConfigureAwait(false);
        }, ct);

        await listener.EnteredRent.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(stream.IsDisposed);

        listener.ReleaseRent();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await pendingMoveTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(1, stream.ReadCalls);

        byte[] unread = new byte[remainingChunk.Length];
        int read = stream.Read(unread, 0, unread.Length);
        Assert.Equal(remainingChunk, unread[..read]);
    }

    [Fact(Timeout = 15_000)]
    public async Task AsyncStreamReaders_FileStreamSubclassThrowingOnCompleted_FaultsMoveNextWithoutHanging()
    {
        var ct = TestContext.Current.CancellationToken;
        string tempFile = Path.Combine(Path.GetTempPath(), $"heroparser-sub-fs-{Guid.NewGuid():N}.dat");
        await File.WriteAllBytesAsync(tempFile, "a,b\n1,2\n"u8.ToArray(), ct);

        int unobservedCount = 0;
        void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs args)
        {
            Interlocked.Increment(ref unobservedCount);
            args.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;

        try
        {
            await using (var csvFs = new ThrowingOnCompletedFileStream(tempFile))
            await using (var csvReader = Csv.CreateAsyncStreamReader(csvFs, leaveOpen: true))
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await csvReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("fs-subclass-oncompleted-fault", ex.Message);
            }

            await using (var fwFs = new ThrowingOnCompletedFileStream(tempFile))
            await using (var fwReader = FixedWidth.CreateAsyncStreamReader(
                fwFs,
                new FixedWidthReadOptions { HasHeaderRow = false },
                Encoding.UTF8,
                leaveOpen: true))
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await fwReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("fs-subclass-oncompleted-fault", ex.Message);
            }

            // Also verify the pooled bridges themselves fault their ValueTask cleanly if OnCompleted throws.
            MethodInfo? csvBridgeMethod = typeof(CsvAsyncStreamReader)
                .GetMethod("BridgePendingFileStreamReadAsync", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(csvBridgeMethod);
            var csvBridge = csvBridgeMethod.CreateDelegate<Func<ValueTask<int>, ValueTask<int>>>();

            MethodInfo? fwBridgeMethod = typeof(CountingReadStream)
                .GetMethod("BridgePendingFileStreamReadAsync", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(fwBridgeMethod);
            var fwBridge = fwBridgeMethod.CreateDelegate<Func<ValueTask<int>, ValueTask<int>>>();

            foreach (Func<ValueTask<int>, ValueTask<int>> bridge in new[] { csvBridge, fwBridge })
            {
                var throwingSource = new ThrowingOnCompletedValueTaskSource();
                ValueTask<int> bridged = bridge(new ValueTask<int>(throwingSource, 0));
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await bridged.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("fs-subclass-oncompleted-fault", ex.Message);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }

        Assert.Equal(0, Volatile.Read(ref unobservedCount));
    }

    private sealed class ThrowingOnCompletedValueTaskSource : IValueTaskSource<int>
    {
        public int GetResult(short token) => 0;
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("fs-subclass-oncompleted-fault");
    }

    private sealed class ThrowingOnCompletedFileStream(string path)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, useAsync: true)
    {
        private readonly ThrowingOnCompletedValueTaskSource source = new();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(source, 0);
    }

    private sealed class SyncChunkThenRemainingStream(byte[] firstChunk, byte[] remainingChunk) : Stream
    {
        private int readCalls;
        private int remainingOffset;
        private bool disposed;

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
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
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
            Volatile.Write(ref disposed, true);
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Volatile.Write(ref disposed, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BufferGrowthPauseEventListener(int minSize) : EventListener
    {
        private readonly TaskCompletionSource enteredRent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim allowResume = new(initialState: false);
        private int armedThreadId;
        private int triggered;

        public Task EnteredRent => enteredRent.Task;
        public void ArmCurrentThread() => Volatile.Write(ref armedThreadId, Environment.CurrentManagedThreadId);
        public void ReleaseRent() => allowResume.Set();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (Volatile.Read(ref armedThreadId) != Environment.CurrentManagedThreadId ||
                eventData.EventName != "BufferRented" ||
                eventData.Payload is not { Count: >= 2 } payload ||
                payload[1] is not int size ||
                size < minSize)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref triggered, 1, 0) == 0)
            {
                enteredRent.TrySetResult();
                _ = allowResume.Wait(TimeSpan.FromSeconds(5));
            }
        }

        public override void Dispose()
        {
            Volatile.Write(ref armedThreadId, 0);
            allowResume.Set();
            base.Dispose();
            allowResume.Dispose();
        }
    }
}
