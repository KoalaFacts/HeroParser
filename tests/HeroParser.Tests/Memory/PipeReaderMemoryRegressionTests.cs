using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;
using HeroParser.JsonLines.Reading;
using HeroParser.SeparatedValues.Core;
using Xunit;

namespace HeroParser.Tests.Memory;

[GenerateBinder]
public struct PrimitiveFixedStreamRow
{
    [PositionalMap(Start = 0, Length = 6, Alignment = FieldAlignment.Right, PadChar = '0')]
    public int Id { get; set; }

    [PositionalMap(Start = 6, Length = 10, Alignment = FieldAlignment.Right, PadChar = '0')]
    public long BigId { get; set; }
}

[Collection(MemoryRegressionCollection.NAME)]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class PipeReaderMemoryRegressionTests
{
    private const int SMALL_ROWS = 1_000;
    private const int LARGE_ROWS = 10_000;
    private const int DELTA_ROWS = LARGE_ROWS - SMALL_ROWS;

    [Fact(Timeout = 15_000)]
    public async Task Csv_ReadFromPipeReader_ZeroPerRowGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] smallPayload = BuildCsvPayload(SMALL_ROWS);
        byte[] largePayload = BuildCsvPayload(LARGE_ROWS);
        var options = new CsvReadOptions { MaxRowCount = 20_000 };

        async Task RunAsync(byte[] payload, int expectedColumns)
        {
            using var stream = new MemoryStream(payload, writable: false);
            var reader = PipeReader.Create(stream);
            int total = 0;
            await foreach (var row in Csv.ReadFromPipeReaderAsync(reader, options, ct))
            {
                total += row.ColumnCount;
            }

            Assert.Equal(expectedColumns, total);
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunAsync(smallPayload, SMALL_ROWS * 4),
            () => RunAsync(largePayload, LARGE_ROWS * 4),
            DELTA_ROWS,
            scenario: "Csv.ReadFromPipeReaderAsync");
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidth_ReadFromPipeReader_ZeroPerRowGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] smallPayload = BuildFixedWidthPayload(SMALL_ROWS);
        byte[] largePayload = BuildFixedWidthPayload(LARGE_ROWS);
        var options = new FixedWidthReadOptions { MaxRecordCount = 20_000 };

        async Task RunAsync(byte[] payload, int expectedBytes)
        {
            using var stream = new MemoryStream(payload, writable: false);
            var reader = PipeReader.Create(stream);
            int total = 0;
            await foreach (var row in FixedWidth.ReadFromPipeReaderAsync(reader, options, ct))
            {
                total += row.Length;
            }

            Assert.Equal(expectedBytes, total);
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunAsync(smallPayload, SMALL_ROWS * 10),
            () => RunAsync(largePayload, LARGE_ROWS * 10),
            DELTA_ROWS,
            scenario: "FixedWidth.ReadFromPipeReaderAsync");
    }

    [Fact(Timeout = 15_000)]
    public async Task Jsonl_ReadLinesAsync_ZeroPerRowGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] smallPayload = BuildJsonlPayload(SMALL_ROWS);
        byte[] largePayload = BuildJsonlPayload(LARGE_ROWS);

        async Task RunAsync(byte[] payload, int expectedLines)
        {
            using var stream = new MemoryStream(payload, writable: false);
            var reader = PipeReader.Create(stream);
            int lines = 0;
            long totalBytes = 0;
            await foreach (JsonlLine line in Jsonl.ReadLinesAsync(reader, cancellationToken: ct))
            {
                lines++;
                totalBytes += line.Utf8.Length;
            }

            await reader.CompleteAsync();
            Assert.Equal(expectedLines, lines);
            Assert.True(totalBytes > 0);
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunAsync(smallPayload, SMALL_ROWS),
            () => RunAsync(largePayload, LARGE_ROWS),
            DELTA_ROWS,
            scenario: "Jsonl.ReadLinesAsync");
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidth_TypedStreamAndBuilder_ZeroPerRowGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] smallPayload = BuildPrimitiveFixedStreamPayload(SMALL_ROWS);
        byte[] largePayload = BuildPrimitiveFixedStreamPayload(LARGE_ROWS);
        var options = new FixedWidthReadOptions { MaxRecordCount = LARGE_ROWS + 10 };
        using var smallMs = new MemoryStream(smallPayload, writable: false);
        using var largeMs = new MemoryStream(largePayload, writable: false);
        long checksum = 0;

        async Task RunBuilderStreamAsync(MemoryStream stream)
        {
            stream.Position = 0;
            long sum = 0;
            await foreach (var row in FixedWidth.Read<PrimitiveFixedStreamRow>()
                .WithMaxRecords(LARGE_ROWS + 10)
                .FromStreamAsync(stream, ct))
            {
                sum += row.Id + (row.BigId & 0xFF);
            }

            checksum = sum;
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunBuilderStreamAsync(smallMs),
            () => RunBuilderStreamAsync(largeMs),
            DELTA_ROWS,
            scenario: "FixedWidth.Read<PrimitiveFixedStreamRow>().FromStreamAsync");
        Assert.NotEqual(0L, checksum);

        async Task RunStaticStreamAsync(MemoryStream stream)
        {
            stream.Position = 0;
            long sum = 0;
            await foreach (var row in FixedWidth.DeserializeRecordsAsync<PrimitiveFixedStreamRow>(
                stream,
                options,
                leaveOpen: true,
                cancellationToken: ct))
            {
                sum += row.Id + (row.BigId & 0xFF);
            }

            checksum = sum;
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunStaticStreamAsync(smallMs),
            () => RunStaticStreamAsync(largeMs),
            DELTA_ROWS,
            scenario: "FixedWidth.DeserializeRecordsAsync<PrimitiveFixedStreamRow>(Stream)");
        Assert.NotEqual(0L, checksum);
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_SuspendingReads_ZeroPerRowGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        const int smallLines = 200;
        const int largeLines = 2_000;
        const int delta = largeLines - smallLines;

        ReadOnlyMemory<byte>[] csvSmall = BuildLineChunks(BuildCsvPayload(smallLines));
        ReadOnlyMemory<byte>[] csvLarge = BuildLineChunks(BuildCsvPayload(largeLines));
        var csvOptions = new CsvReadOptions { MaxRowCount = largeLines + 10 };

        async Task RunCsvSuspendingAsync(ReadOnlyMemory<byte>[] chunks)
        {
            var reader = new SuspendingPipeReader(chunks);
            int total = 0;
            var enumerator = Csv.ReadFromPipeReaderAsync(reader, csvOptions, ct).GetAsyncEnumerator(ct);
            await using (enumerator.ConfigureAwait(false))
            {
                while (true)
                {
                    if (!await AdvanceNextAsync(enumerator.MoveNextAsync(), reader, ct))
                    {
                        break;
                    }

                    total += enumerator.Current.ColumnCount;
                }
            }

            Assert.Equal(chunks.Length * 4, total);
            Assert.True(reader.SuspendedReads >= chunks.Length);
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunCsvSuspendingAsync(csvSmall),
            () => RunCsvSuspendingAsync(csvLarge),
            delta,
            scenario: "Csv.ReadFromPipeReaderAsync (suspending reads)");

        ReadOnlyMemory<byte>[] fwSmall = BuildLineChunks(BuildFixedWidthPayload(smallLines));
        ReadOnlyMemory<byte>[] fwLarge = BuildLineChunks(BuildFixedWidthPayload(largeLines));
        var fwOptions = new FixedWidthReadOptions { MaxRecordCount = largeLines + 10 };

        async Task RunFixedWidthSuspendingAsync(ReadOnlyMemory<byte>[] chunks)
        {
            var reader = new SuspendingPipeReader(chunks);
            int total = 0;
            var enumerator = FixedWidth.ReadFromPipeReaderAsync(reader, fwOptions, ct).GetAsyncEnumerator(ct);
            await using (enumerator.ConfigureAwait(false))
            {
                while (true)
                {
                    if (!await AdvanceNextAsync(enumerator.MoveNextAsync(), reader, ct))
                    {
                        break;
                    }

                    total += enumerator.Current.Length;
                }
            }

            Assert.Equal(chunks.Length * 10, total);
            Assert.True(reader.SuspendedReads >= chunks.Length);
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunFixedWidthSuspendingAsync(fwSmall),
            () => RunFixedWidthSuspendingAsync(fwLarge),
            delta,
            scenario: "FixedWidth.ReadFromPipeReaderAsync (suspending reads)");

        ReadOnlyMemory<byte>[] jsonlSmall = BuildLineChunks(BuildJsonlPayload(smallLines));
        ReadOnlyMemory<byte>[] jsonlLarge = BuildLineChunks(BuildJsonlPayload(largeLines));
        var jsonlOptions = new JsonlReadOptions { MaxRowCount = largeLines + 10 };

        async Task RunJsonlSuspendingAsync(ReadOnlyMemory<byte>[] chunks)
        {
            var reader = new SuspendingPipeReader(chunks);
            int total = 0;
            var enumerator = Jsonl.ReadLinesAsync(reader, jsonlOptions, ct).GetAsyncEnumerator(ct);
            await using (enumerator.ConfigureAwait(false))
            {
                while (true)
                {
                    if (!await AdvanceNextAsync(enumerator.MoveNextAsync(), reader, ct))
                    {
                        break;
                    }

                    total += enumerator.Current.Utf8.Length;
                }
            }

            await reader.CompleteAsync();
            Assert.True(total > 0);
            Assert.True(reader.SuspendedReads >= chunks.Length);
        }

        await AllocationMeter.AssertZeroPerRowGrowthAsync(
            () => RunJsonlSuspendingAsync(jsonlSmall),
            () => RunJsonlSuspendingAsync(jsonlLarge),
            delta,
            scenario: "Jsonl.ReadLinesAsync (suspending reads)");
    }

    [Fact(Timeout = 15_000)]
    public async Task PipeReaders_CustomSynchronizationContext_SuspendingReads_ZeroPerRowGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        const int smallLines = 200;
        const int largeLines = 2_000;
        const int delta = largeLines - smallLines;

        ReadOnlyMemory<byte>[] csvSmall = BuildLineChunks(BuildCsvPayload(smallLines));
        ReadOnlyMemory<byte>[] csvLarge = BuildLineChunks(BuildCsvPayload(largeLines));
        ReadOnlyMemory<byte>[] fwSmall = BuildLineChunks(BuildFixedWidthPayload(smallLines));
        ReadOnlyMemory<byte>[] fwLarge = BuildLineChunks(BuildFixedWidthPayload(largeLines));
        ReadOnlyMemory<byte>[] jsonlSmall = BuildLineChunks(BuildJsonlPayload(smallLines));
        ReadOnlyMemory<byte>[] jsonlLarge = BuildLineChunks(BuildJsonlPayload(largeLines));

        var csvOptions = new CsvReadOptions { MaxRowCount = largeLines + 10 };
        var fwOptions = new FixedWidthReadOptions { MaxRecordCount = largeLines + 10 };
        var jsonlOptions = new JsonlReadOptions { MaxRowCount = largeLines + 10 };

        var customSyncCtx = new InlinePostSynchronizationContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(customSyncCtx);
        try
        {
            static Task<int> RunPausedWithSyncContextAsync<T>(
                SuspendingPipeReader reader,
                IAsyncEnumerator<T> enumerator,
                Func<T, int> measureRow)
            {
                var driver = new SyncContextStepDriver();

                int total = 0;
                while (true)
                {
                    ValueTask<bool> vt = enumerator.MoveNextAsync();
                    bool hasRow;
                    if (vt.IsCompleted)
                    {
                        hasRow = vt.Result;
                    }
                    else
                    {
                        driver.StepCompleted = false;
                        driver.PendingAwaiter = vt.GetAwaiter(); // Preserves UseSchedulingContext -> exercises PipeSynchronizationContextContinuation
                        driver.PendingAwaiter.OnCompleted(driver.OnCompleted);
                        for (int i = 0; i < 4 && !driver.StepCompleted; i++)
                        {
                            Assert.True(reader.TryCompletePendingRead());
                        }

                        Assert.True(driver.StepCompleted, "Suspended MoveNextAsync continuation did not fire.");
                        hasRow = driver.StepHasRow;
                    }

                    if (!hasRow)
                    {
                        break;
                    }

                    total += measureRow(enumerator.Current);
                }

                return FinishAsync(enumerator, total);

                static async Task<int> FinishAsync(IAsyncEnumerator<T> e, int count)
                {
                    await e.DisposeAsync().ConfigureAwait(false);
                    return count;
                }
            }

            async Task RunCsvAsync(ReadOnlyMemory<byte>[] chunks)
            {
                customSyncCtx.ResetCount();
                var reader = new SuspendingPipeReader(chunks);
                var enumerator = Csv.ReadFromPipeReaderAsync(reader, csvOptions, ct).GetAsyncEnumerator(ct);
                int total = await RunPausedWithSyncContextAsync(reader, enumerator, static r => r.ColumnCount);
                Assert.Equal(chunks.Length * 4, total);
                Assert.True(customSyncCtx.PostCount >= chunks.Length);
            }

            await AllocationMeter.AssertZeroPerRowGrowthAsync(
                () => RunCsvAsync(csvSmall),
                () => RunCsvAsync(csvLarge),
                delta,
                scenario: "Csv.ReadFromPipeReaderAsync (custom SynchronizationContext)");

            async Task RunFixedWidthAsync(ReadOnlyMemory<byte>[] chunks)
            {
                customSyncCtx.ResetCount();
                var reader = new SuspendingPipeReader(chunks);
                var enumerator = FixedWidth.ReadFromPipeReaderAsync(reader, fwOptions, ct).GetAsyncEnumerator(ct);
                int total = await RunPausedWithSyncContextAsync(reader, enumerator, static r => r.Length);
                Assert.Equal(chunks.Length * 10, total);
                Assert.True(customSyncCtx.PostCount >= chunks.Length);
            }

            await AllocationMeter.AssertZeroPerRowGrowthAsync(
                () => RunFixedWidthAsync(fwSmall),
                () => RunFixedWidthAsync(fwLarge),
                delta,
                scenario: "FixedWidth.ReadFromPipeReaderAsync (custom SynchronizationContext)");

            async Task RunJsonlAsync(ReadOnlyMemory<byte>[] chunks)
            {
                customSyncCtx.ResetCount();
                var reader = new SuspendingPipeReader(chunks);
                var enumerator = Jsonl.ReadLinesAsync(reader, jsonlOptions, ct).GetAsyncEnumerator(ct);
                int total = await RunPausedWithSyncContextAsync(reader, enumerator, static l => l.Utf8.Length);
                await reader.CompleteAsync();
                Assert.True(total > 0);
                Assert.True(customSyncCtx.PostCount >= chunks.Length);
            }

            await AllocationMeter.AssertZeroPerRowGrowthAsync(
                () => RunJsonlAsync(jsonlSmall),
                () => RunJsonlAsync(jsonlLarge),
                delta,
                scenario: "Jsonl.ReadLinesAsync (custom SynchronizationContext)");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class SyncContextStepDriver
    {
        public ValueTaskAwaiter<bool> PendingAwaiter;
        public bool StepCompleted;
        public bool StepHasRow;
        public readonly Action OnCompleted;

        public SyncContextStepDriver()
        {
            OnCompleted = Complete;
        }

        private void Complete()
        {
            StepHasRow = PendingAwaiter.GetResult();
            StepCompleted = true;
        }
    }

    private sealed class InlinePostSynchronizationContext : SynchronizationContext
    {
        public int PostCount { get; private set; }

        public void ResetCount() => PostCount = 0;

        public override void Post(SendOrPostCallback d, object? state)
        {
            PostCount++;
            d(state);
        }
    }

    private static ValueTask<bool> AdvanceNextAsync(ValueTask<bool> next, SuspendingPipeReader reader, CancellationToken ct)
    {
        if (next.IsCompleted)
        {
            return next;
        }

        const int maxCompletionsPerStep = 4;
        for (int i = 0; i < maxCompletionsPerStep && !next.IsCompleted; i++)
        {
            ct.ThrowIfCancellationRequested();
            Assert.True(
                reader.TryCompletePendingRead(),
                "Enumerator remained incomplete even though no PipeReader.ReadAsync call is pending.");
        }

        Assert.True(
            next.IsCompleted,
            "Enumerator remained incomplete after bounded PipeReader completions.");
        return next;
    }

    private static ReadOnlyMemory<byte>[] BuildLineChunks(byte[] payload)
    {
        var chunks = new List<ReadOnlyMemory<byte>>();
        int start = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            if (payload[i] == (byte)'\n')
            {
                int len = i - start + 1;
                chunks.Add(payload.AsMemory(start, len));
                start = i + 1;
            }
        }

        return [.. chunks];
    }

    private sealed class SuspendingPipeReader(ReadOnlyMemory<byte>[] chunks) : PipeReader, IValueTaskSource<ReadResult>
    {
        private ManualResetValueTaskSourceCore<ReadResult> core; // RunContinuationsAsynchronously defaults to false
        private int nextChunk;
        private bool pending;

        public int SuspendedReads { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            core.Reset();
            pending = true;
            SuspendedReads++;
            return new ValueTask<ReadResult>(this, core.Version);
        }

        public bool TryCompletePendingRead()
        {
            if (!pending)
            {
                return false;
            }

            pending = false;
            if (nextChunk < chunks.Length)
            {
                ReadOnlyMemory<byte> mem = chunks[nextChunk++];
                bool eof = nextChunk >= chunks.Length;
                core.SetResult(new ReadResult(new ReadOnlySequence<byte>(mem), isCanceled: false, isCompleted: eof));
            }
            else
            {
                core.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
            }

            return true;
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

    private static byte[] BuildCsvPayload(int rows)
    {
        var sb = new StringBuilder(rows * 48);
        for (int i = 0; i < rows; i++)
        {
            sb.Append("val").Append(i).Append("_0,val").Append(i).Append("_1,val").Append(i).Append("_2,val").Append(i).Append("_3\n");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildFixedWidthPayload(int rows)
    {
        var sb = new StringBuilder(rows * 12);
        for (int i = 0; i < rows; i++)
        {
            sb.Append((i % 10_000).ToString("D4", CultureInfo.InvariantCulture))
              .Append("Alice \n");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildJsonlPayload(int rows)
    {
        var sb = new StringBuilder(rows * 36);
        for (int i = 0; i < rows; i++)
        {
            sb.Append("{\"id\":").Append(i).Append(",\"name\":\"Item_").Append(i).Append("\"}\n");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildPrimitiveFixedStreamPayload(int rows)
    {
        var sb = new StringBuilder(rows * 17);
        for (int i = 1; i <= rows; i++)
        {
            sb.Append(i.ToString("D6", CultureInfo.InvariantCulture))
              .Append((10_000_000L + i).ToString("D10", CultureInfo.InvariantCulture))
              .Append('\n');
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}
