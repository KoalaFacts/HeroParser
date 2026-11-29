using System.IO.Pipelines;
using System.Text;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlPipeBoundaryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ExactLimit_CrLf_SucceedsAtEveryWriteBoundary(int split)
    {
        var pipe = new Pipe();
        byte[] data = Encoding.UTF8.GetBytes("{}\r\n");
        try
        {
            await pipe.Writer.WriteAsync(data.AsMemory(0, split), TestContext.Current.CancellationToken);
            await using var lines = Jsonl.ReadLinesAsync(pipe.Reader,
                new JsonlReadOptions { MaxLineSizeBytes = 2 }, TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Task<bool> next = lines.MoveNextAsync().AsTask();
            await pipe.Writer.WriteAsync(data.AsMemory(split), TestContext.Current.CancellationToken);
            await pipe.Writer.CompleteAsync();

            Assert.True(await next);
            Assert.Equal("{}", lines.Current.ToString());
            Assert.Equal(1, lines.Current.LineNumber);
            Assert.False(await lines.MoveNextAsync());
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
            await pipe.Writer.CompleteAsync();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("x\n")]
    [InlineData("\r\n")]
    public async Task ExtraCr_WithoutMatchingLf_StillExceedsLimit(string suffix)
    {
        var pipe = new Pipe();
        try
        {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("{}\r"), TestContext.Current.CancellationToken);
            await using var lines = Jsonl.ReadLinesAsync(pipe.Reader,
                new JsonlReadOptions { MaxLineSizeBytes = 2 }, TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Task<bool> next = lines.MoveNextAsync().AsTask();
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(suffix), TestContext.Current.CancellationToken);
            await pipe.Writer.CompleteAsync();

            JsonlException error = await Assert.ThrowsAsync<JsonlException>(async () => await next);
            Assert.Equal(JsonlErrorCode.LineTooLong, error.ErrorCode);
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
            await pipe.Writer.CompleteAsync();
        }
    }

    [Theory(Timeout = 15_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadLinesAsync_AfterLineTooLong_EndsEnumerationWithoutStaleLineNumber(bool newlineTerminated)
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        try
        {
            byte[] initialPayload = newlineTerminated
                ? "{\"k\":1}\n12345678\n{\"k\":3}\n"u8.ToArray()
                : "{\"k\":1}\n12345678"u8.ToArray();
            await pipe.Writer.WriteAsync(initialPayload, ct);
            if (!newlineTerminated)
            {
                await pipe.Writer.CompleteAsync();
            }

            await using var lines = Jsonl.ReadLinesAsync(
                pipe.Reader,
                new JsonlReadOptions { MaxLineSizeBytes = 7 },
                ct).GetAsyncEnumerator(ct);

            Assert.True(await lines.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("{\"k\":1}", lines.Current.ToString());
            Assert.Equal(1, lines.Current.LineNumber);

            JsonlException error = await Assert.ThrowsAsync<JsonlException>(async () =>
                await lines.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(JsonlErrorCode.LineTooLong, error.ErrorCode);
            Assert.Equal(2, error.LineNumber);

            if (newlineTerminated)
            {
                await pipe.Writer.WriteAsync("{\"k\":4}\n"u8.ToArray(), ct);
                await pipe.Writer.CompleteAsync();
            }

            // Enumeration must stay permanently completed rather than resuming with a stale LineNumber.
            Assert.False(await lines.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
            await pipe.Writer.CompleteAsync();
        }
    }
}
