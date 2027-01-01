using System.Text;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using Xunit;
using JsonlApi = HeroParser.Jsonl;

namespace HeroParser.Tests.JsonLines;

/// <summary>The life of an asynchronous enumeration: cancellation, failures, disposal and overlapping calls.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlAsyncEnumerationTests
{
    private const string THREE_LINES = "{\"Id\":1}\n{\"Id\":2}\n{\"Id\":3}\n";

    [Fact]
    public async Task MoveNext_AfterTheEnd_ReturnsFalseAndStreamIsDisposed()
    {
        var stream = new TrackedStream(THREE_LINES);
        await using var records = JsonlApi.Read<EdgeRecord>().FromStreamAsync(stream, leaveOpen: false, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        for (int id = 1; id <= 3; id++)
        {
            Assert.True(await records.MoveNextAsync());
            Assert.Equal(id, records.Current.Id);
            Assert.False(stream.IsDisposed);
        }

        Assert.False(await records.MoveNextAsync());
        Assert.True(stream.IsDisposed);
        Assert.False(await records.MoveNextAsync());
    }

    [Theory]
    [InlineData("{\"Id\":1}\nbad\n{\"Id\":3}\n", 1)]
    [InlineData("bad\n{\"Id\":3}\n", 0)]
    public async Task MoveNext_BadLine_FailsOnceAndStreamIsDisposed(string text, int good)
    {
        var stream = new TrackedStream(text);
        await using var records = JsonlApi.Read<EdgeRecord>().FromStreamAsync(stream, leaveOpen: false, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        for (int i = 0; i < good; i++)
            Assert.True(await records.MoveNextAsync());

        await Assert.ThrowsAsync<JsonlException>(async () => await records.MoveNextAsync());

        Assert.True(stream.IsDisposed);
        Assert.False(await records.MoveNextAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveNext_TokenCancelledBetweenBufferedRecords_Throws(bool cancelsMethodToken)
    {
        using var method = new CancellationTokenSource();
        using var enumerator = new CancellationTokenSource();
        var stream = new TrackedStream(THREE_LINES);
        await using var records = JsonlApi.Read<EdgeRecord>().FromStreamAsync(stream, leaveOpen: false, method.Token)
            .GetAsyncEnumerator(enumerator.Token);
        Assert.True(await records.MoveNextAsync());

        await (cancelsMethodToken ? method : enumerator).CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await records.MoveNextAsync());
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task Dispose_BeforeTheFirstRecord_LeavesTheStreamAlone()
    {
        var stream = new TrackedStream(THREE_LINES);
        var records = JsonlApi.Read<EdgeRecord>().FromStreamAsync(stream, leaveOpen: false, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        await records.DisposeAsync();

        Assert.False(stream.IsDisposed);
        Assert.False(await records.MoveNextAsync());
    }

    [Fact]
    public async Task Dispose_AfterSomeRecords_DisposesTheStream()
    {
        var stream = new TrackedStream(THREE_LINES);
        var records = JsonlApi.Read<EdgeRecord>().FromStreamAsync(stream, leaveOpen: false, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await records.MoveNextAsync());

        await records.DisposeAsync();
        await records.DisposeAsync();

        Assert.True(stream.IsDisposed);
        Assert.False(await records.MoveNextAsync());
    }

    [Fact]
    public async Task MoveNextAndDispose_WhileAReadIsPending_AreRefused()
    {
        var stream = new TrackedStream(THREE_LINES) { Gate = new TaskCompletionSource() };
        await using var records = JsonlApi.Read<EdgeRecord>().FromStreamAsync(stream, leaveOpen: false, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Task<bool> pending = records.MoveNextAsync().AsTask();

        await Assert.ThrowsAsync<NotSupportedException>(async () => await records.MoveNextAsync());
        await Assert.ThrowsAsync<NotSupportedException>(async () => await records.DisposeAsync());

        stream.Gate.SetResult();
        Assert.True(await pending);
        Assert.Equal(1, records.Current.Id);
        Assert.True(await records.MoveNextAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ErrorHandler_ThatChangesTheContexts_DoesNotReachTheCaller(bool suppressesFlow)
    {
        // The stream completes synchronously, and the contexts belong to one thread, so nothing here may await.
        var local = new AsyncLocal<string?> { Value = "caller" };
        SynchronizationContext? synchronization = SynchronizationContext.Current;
        var options = new JsonlReadOptions
        {
            OnError = (_, _) =>
            {
                local.Value = "handler";
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                return JsonlDeserializeErrorAction.SkipRecord;
            }
        };
        using var stream = new TrackedStream("bad\n{\"Id\":1}\nbad\n{\"Id\":3}\n");
        IAsyncEnumerator<EdgeRecord> records = JsonlApi.DeserializeRecordsAsync(
                stream, EdgeContext.Default.EdgeRecord, options, cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        foreach (int id in new[] { 1, 3 })
        {
            if (suppressesFlow)
            {
                using (ExecutionContext.SuppressFlow())
                    MoveNext();
            }
            else
            {
                MoveNext();
            }

            Assert.Equal(id, records.Current.Id);
            Assert.Equal("caller", local.Value);
            Assert.Same(synchronization, SynchronizationContext.Current);
        }

        void MoveNext()
        {
            ValueTask<bool> moved = records.MoveNextAsync();
            Assert.True(moved.IsCompletedSuccessfully && moved.Result);
        }
    }

    private sealed class TrackedStream(string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public bool IsDisposed { get; private set; }

        public TaskCompletionSource? Gate { get; init; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Gate is not null)
                await Gate.Task;
            return Read(buffer.Span);
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
