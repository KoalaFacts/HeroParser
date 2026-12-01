using System.Text;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Reading.Data;
using Xunit;

namespace HeroParser.Tests.FixedWidths;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class FixedWidthAsyncStreamLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_RequiresSuccessfulMoveNextAndDoesNotExposeTheLastRowAfterEof(bool fixedLength)
    {
        string input = fixedLength ? "ONETWO" : "ONE\nTWO\n";
        var options = new FixedWidthReadOptions
        {
            RecordLength = fixedLength ? 3 : null,
            TrackSourceLineNumbers = true
        };

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input), writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options, leaveOpen: true);

        Assert.Throws<InvalidOperationException>(() => Assert.Equal(0, reader.Current.RecordNumber));

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ONE", reader.Current.RawRecord.ToString());
        Assert.Equal(1, reader.Current.RecordNumber);
        Assert.Equal(1, reader.Current.SourceLineNumber);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("TWO", reader.Current.RawRecord.ToString());
        Assert.Equal(2, reader.Current.RecordNumber);
        Assert.Equal(fixedLength ? 1 : 2, reader.Current.SourceLineNumber);

        Assert.False(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => Assert.Equal(2, reader.Current.RecordNumber));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_IsInvalidatedWhenNextMoveIsCancelled(bool fixedLength)
    {
        string input = fixedLength ? "ONETWO" : "ONE\nTWO\n";
        var options = new FixedWidthReadOptions { RecordLength = fixedLength ? 3 : null };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input), writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options, leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ONE", reader.Current.RawRecord.ToString());

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.MoveNextAsync(cancellation.Token).AsTask());
        Assert.Throws<InvalidOperationException>(() => Assert.Equal(1, reader.Current.RecordNumber));

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("TWO", reader.Current.RawRecord.ToString());
        Assert.Equal(2, reader.Current.RecordNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_RejectsCurrentAndFurtherReads(bool fixedLength)
    {
        string input = fixedLength ? "ONETWO" : "ONE\nTWO\n";
        var options = new FixedWidthReadOptions { RecordLength = fixedLength ? 3 : null };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input), writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options, leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ONE", reader.Current.RawRecord.ToString());

        await reader.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => Assert.Equal(1, reader.Current.RecordNumber));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => reader.MoveNextAsync(TestContext.Current.CancellationToken).AsTask());
    }

    [Fact(Timeout = 15_000)]
    public void FixedWidthDataReader_SyncDispose_UsesSyncDisposeWithoutAsyncYieldDeadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var priorSyncCtx = SynchronizationContext.Current;
        var deadlockingCtx = new NonPumpingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(deadlockingCtx);
        try
        {
            using var stream = new AsyncYieldDisposeTrackingStream("ALICE     00030\n");
            var readerOptions = new FixedWidthDataReaderOptions
            {
                Columns =
                [
                    new FixedWidthDataReaderColumn { Name = "Name", Start = 0, Length = 10 },
                    new FixedWidthDataReaderColumn { Name = "Age", Start = 10, Length = 5 }
                ]
            };

            using var dataReader = FixedWidth.CreateDataReader(stream, readerOptions: readerOptions, leaveOpen: false);
            dataReader.Dispose();

            Assert.Equal(1, stream.SyncDisposeCount);
            Assert.Equal(0, stream.AsyncDisposeCount);
            Assert.Equal(0, deadlockingCtx.PostCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(priorSyncCtx);
        }
    }

    [Fact(Timeout = 15_000)]
    public void FixedWidthCreateDataReader_ValidationFailure_UsesSyncDisposeWithoutAsyncYieldDeadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var priorSyncCtx = SynchronizationContext.Current;
        var deadlockingCtx = new NonPumpingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(deadlockingCtx);
        try
        {
            using var stream = new AsyncYieldDisposeTrackingStream("ALICE     00030\n");
            Assert.Throws<FixedWidthException>(() =>
                FixedWidth.CreateDataReader(stream, readerOptions: FixedWidthDataReaderOptions.Default, leaveOpen: false));

            Assert.Equal(1, stream.SyncDisposeCount);
            Assert.Equal(0, stream.AsyncDisposeCount);
            Assert.Equal(0, deadlockingCtx.PostCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(priorSyncCtx);
        }
    }

    private sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        public int PostCount { get; private set; }

        public override void Post(SendOrPostCallback d, object? state)
            => PostCount++;
    }

    private sealed class AsyncYieldDisposeTrackingStream(string payload) : MemoryStream(Encoding.UTF8.GetBytes(payload), writable: false)
    {
        public int SyncDisposeCount { get; private set; }
        public int AsyncDisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SyncDisposeCount++;
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            AsyncDisposeCount++;
            // Captures SynchronizationContext.Current intentionally so sync-over-async deadlocks if invoked.
            await Task.Yield();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
