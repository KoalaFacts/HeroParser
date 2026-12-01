using System.IO.Compression;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Records;
using HeroParser.FixedWidths.Streaming;
using Xunit;

namespace HeroParser.Tests.FixedWidths;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class FixedWidthAsyncStreamingRecordTests
{
    [GenerateBinder]
    public sealed class StreamedRecord
    {
        [PositionalMap(Start = 0, Length = 5, Alignment = FieldAlignment.Right, PadChar = '0')]
        public int Id { get; set; }

        [PositionalMap(Start = 5, Length = 10)]
        public string Name { get; set; } = string.Empty;
    }

    public sealed class MappedRecord
    {
        public string Name { get; set; } = string.Empty;
        public int Age { get; set; }
    }

    [Fact(Timeout = 15_000)]
    public async Task Builder_FromStreamAsync_EnforcesMaxInputSize_OnNonSeekableStream()
    {
        var ct = TestContext.Current.CancellationToken;
        string payload = "00001Alice     \n00002Bob       \n00003Charlie   \n";
        using var stream = new NonSeekableStream(Encoding.UTF8.GetBytes(payload));

        var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
        {
            await foreach (var _ in FixedWidth.Read<StreamedRecord>()
                .WithMaxInputSize(16)
                .FromStreamAsync(stream, ct))
            {
            }
        });

        Assert.Equal(FixedWidthErrorCode.InvalidOptions, ex.ErrorCode);
    }

    [Fact(Timeout = 15_000)]
    public async Task Builder_FromStreamAsync_And_FromFileAsync_ValidateHeaderNames_WithSkipRowsAndBlankLines()
    {
        var ct = TestContext.Current.CancellationToken;
        const string data =
            "PREAMBLE\n" +
            "Name      Age\n" +
            "\n" +
            "Alice     030\n" +
            "Bob       025\n";

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(data), writable: false);
        var rows = new List<MappedRecord>();
        await foreach (var item in FixedWidth.Read<MappedRecord>()
            .SkipRows(1)
            .WithHeader()
            .CaseSensitiveHeaders()
            .Map(x => x.Name, f => f.Start(0).Length(10).WithHeaderName("Name"))
            .Map(x => x.Age, f => f.Start(10).Length(3).WithHeaderName("Age"))
            .FromStreamAsync(ms, ct))
        {
            rows.Add(item);
        }

        Assert.Equal(2, rows.Count);
        Assert.Equal("Alice", rows[0].Name);
        Assert.Equal(30, rows[0].Age);
        Assert.Equal("Bob", rows[1].Name);
        Assert.Equal(25, rows[1].Age);
        Assert.True(ms.CanRead);

        string tempFile = Path.Combine(Path.GetTempPath(), $"fw-header-{Guid.NewGuid():N}.dat");
        try
        {
            await File.WriteAllTextAsync(tempFile, data, Encoding.UTF8, ct);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in FixedWidth.Read<MappedRecord>()
                    .SkipRows(1)
                    .WithHeader()
                    .CaseSensitiveHeaders()
                    .Map(x => x.Name, f => f.Start(0).Length(10).WithHeaderName("name"))
                    .Map(x => x.Age, f => f.Start(10).Length(3).WithHeaderName("Age"))
                    .FromFileAsync(tempFile, ct))
                {
                }
            });

            Assert.Contains("mismatch", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task Static_DeserializeRecordsAsync_SupportsGzipFile_OnError_And_Utf16Bom()
    {
        var ct = TestContext.Current.CancellationToken;
        string tempGz = Path.Combine(Path.GetTempPath(), $"fw-stream-{Guid.NewGuid():N}.dat.gz");
        try
        {
            const string gzContent = "00001Alice     \nBADIDBob       \n00003Charlie   \n";
            await using (var fs = File.Create(tempGz))
            await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(gzContent);
                await gz.WriteAsync(bytes, ct);
            }

            int skippedErrors = 0;
            var results = new List<StreamedRecord>();
            await foreach (var r in FixedWidth.DeserializeRecordsAsync<StreamedRecord>(
                tempGz,
                onError: (_, _) =>
                {
                    skippedErrors++;
                    return FixedWidthDeserializeErrorAction.SkipRecord;
                },
                cancellationToken: ct))
            {
                results.Add(r);
            }

            Assert.Equal(1, skippedErrors);
            Assert.Equal(2, results.Count);
            Assert.Equal(1, results[0].Id);
            Assert.Equal("Alice", results[0].Name);
            Assert.Equal(3, results[1].Id);
            Assert.Equal("Charlie", results[1].Name);
        }
        finally
        {
            if (File.Exists(tempGz))
                File.Delete(tempGz);
        }

        byte[] utf16Bytes = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("00007Zoe       \n")];
        using var utf16Stream = new MemoryStream(utf16Bytes, writable: false);
        var utf16Rows = new List<StreamedRecord>();
        await foreach (var r in FixedWidth.DeserializeRecordsAsync<StreamedRecord>(
            utf16Stream,
            encoding: Encoding.Unicode,
            leaveOpen: true,
            cancellationToken: ct))
        {
            utf16Rows.Add(r);
        }

        var single = Assert.Single(utf16Rows);
        Assert.Equal(7, single.Id);
        Assert.Equal("Zoe", single.Name);
        Assert.True(utf16Stream.CanRead);
    }

    [Fact(Timeout = 15_000)]
    public async Task DeserializeRecordsAsync_LiveStream_YieldsCompleteRecordWithoutWaitingAfter16KiBMultibyteUtf8()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] firstLine = Encoding.UTF8.GetBytes("00001Alice     \n");
        byte[] fillerChars = Encoding.UTF8.GetBytes(new string('é', (16 * 1024 - firstLine.Length) / 2));
        byte[] firstChunk = [.. firstLine, .. fillerChars];
        Assert.Equal(16 * 1024, firstChunk.Length);

        var allowSecondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var liveStream = new LiveChunkStream(firstChunk, allowSecondRead.Task);
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        await using var enumerator = FixedWidth.DeserializeRecordsAsync<StreamedRecord>(
            liveStream,
            leaveOpen: true,
            cancellationToken: readTimeoutCts.Token).GetAsyncEnumerator(readTimeoutCts.Token);

        Task<bool>? pendingMove = null;
        try
        {
            pendingMove = enumerator.MoveNextAsync().AsTask();
            bool moved = await pendingMove.WaitAsync(TimeSpan.FromSeconds(5), ct);
            pendingMove = null;
            Assert.True(moved);
            Assert.Equal(1, enumerator.Current.Id);
            Assert.Equal("Alice", enumerator.Current.Name);
            Assert.Equal(1, liveStream.ReadCount);
        }
        finally
        {
            allowSecondRead.TrySetResult();
            if (pendingMove is { IsCompleted: false } inFlight)
            {
                try
                {
                    await inFlight.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                catch
                {
                    // Finish in-flight MoveNextAsync before async disposal runs.
                }
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_LiveLatin1Stream_RecordLengthTwoStartingWithNullBytes_DoesNotStall()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] firstChunk = [0x00, (byte)'A'];
        var allowSecondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var liveStream = new LiveChunkStream(firstChunk, allowSecondRead.Task);
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        await using var reader = FixedWidth.CreateAsyncStreamReader(
            liveStream,
            new FixedWidthReadOptions { RecordLength = 2 },
            Encoding.Latin1,
            leaveOpen: true);

        Task<bool>? pendingMove = null;
        try
        {
            pendingMove = reader.MoveNextAsync(readTimeoutCts.Token).AsTask();
            bool moved = await pendingMove.WaitAsync(TimeSpan.FromSeconds(5), ct);
            pendingMove = null;
            Assert.True(moved);
            Assert.Equal("\0A", reader.Current.RawRecord.ToString());
            Assert.Equal(1, liveStream.ReadCount);
        }
        finally
        {
            allowSecondRead.TrySetResult();
            if (pendingMove is { IsCompleted: false } inFlight)
            {
                try
                {
                    await inFlight.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                catch
                {
                    // Finish in-flight MoveNextAsync before async disposal runs.
                }
            }
        }

        var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true);
        byte[] utf32BePayload = [0x00, 0x00, 0xFE, 0xFF, .. utf32Be.GetBytes("AB")];
        foreach (int chunkSize in new[] { 1, 2, 3, utf32BePayload.Length })
        {
            await using var chunkedStream = new ChunkedReadStream(utf32BePayload, chunkSize);
            await using var utf32Reader = FixedWidth.CreateAsyncStreamReader(
                chunkedStream,
                new FixedWidthReadOptions { RecordLength = 1 },
                Encoding.Latin1,
                leaveOpen: true);

            var rows = new List<string>();
            while (await utf32Reader.MoveNextAsync(ct))
            {
                rows.Add(utf32Reader.Current.RawRecord.ToString());
            }

            Assert.Equal(["A", "B"], rows);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_LongFragmentedPreamble_MatchesLinearly()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] preamble = new byte[64 * 1024];
        Array.Fill(preamble, (byte)'P');
        byte[] body = Encoding.ASCII.GetBytes("ALICE\n");
        byte[] payload = [.. preamble, .. body];

        await using var chunkedStream = new ChunkedReadStream(payload, chunkSize: 1);
        await using var reader = FixedWidth.CreateAsyncStreamReader(
            chunkedStream,
            encoding: new LongPreambleAsciiEncoding(preamble),
            leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("ALICE", reader.Current.RawRecord.ToString());
        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_UnicodeEncodingWithLeadingNullChar_DoesNotMisdetectUtf32Bom()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [0xFF, 0xFE, 0x00, 0x00, (byte)'A', 0x00];

        using var ms = new MemoryStream(payload, writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(ms, encoding: Encoding.Unicode, leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("\0A", reader.Current.RawRecord.ToString());
        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_CustomEncodingWithDefaultDecoder_ReachesEofWithoutThrowing()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = Encoding.ASCII.GetBytes("ALICE\nBOB\n");

        using var ms = new MemoryStream(payload, writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(ms, encoding: new DefaultDecoderAsciiEncoding(), leaveOpen: true);

        var lines = new List<string>();
        while (await reader.MoveNextAsync(ct))
        {
            lines.Add(reader.Current.RawRecord.ToString());
        }

        Assert.Equal(["ALICE", "BOB"], lines);
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_StrictUtf8WithoutPreambleWithBomInput_UsesDetectedReplacementFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [0xEF, 0xBB, 0xBF, (byte)'A', 0xFF, (byte)'B', (byte)'\n'];

        using var ms = new MemoryStream(payload, writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(
            ms,
            encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("A\uFFFDB", reader.Current.RawRecord.ToString());
        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_SplitOneByteStandardBoms_StripsBomAndSwitchesEncoding()
    {
        var ct = TestContext.Current.CancellationToken;

        // Split UTF-8 BOM [EF] [BB] [BF] across 1-byte reads on Encoding.Unicode and Encoding.Latin1.
        await using (var unicodeBomStream = new MultiChunkReadStream([0xEF], [0xBB], [0xBF], [(byte)'A'], [(byte)'B'], [(byte)'\n']))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(unicodeBomStream, encoding: Encoding.Unicode, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("AB", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct));
        }

        await using (var latin1BomStream = new MultiChunkReadStream([0xEF], [0xBB], [0xBF], [0xC3], [0xA9], [(byte)'\n']))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(latin1BomStream, encoding: Encoding.Latin1, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("é", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct));
        }

        // Split UTF-16LE, UTF-16BE, UTF-32LE, and UTF-32BE BOMs when configured with Encoding.UTF8.
        await using (var utf16LeStream = new MultiChunkReadStream([0xFF], [0xFE], [(byte)'A', 0x00, (byte)'\n', 0x00]))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(utf16LeStream, encoding: Encoding.UTF8, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("A", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct));
        }

        await using (var utf16BeStream = new MultiChunkReadStream([0xFE], [0xFF], [0x00, (byte)'B', 0x00, (byte)'\n']))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(utf16BeStream, encoding: Encoding.UTF8, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("B", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct));
        }

        await using (var utf32LeStream = new MultiChunkReadStream([0xFF], [0xFE], [0x00], [0x00], [(byte)'C', 0x00, 0x00, 0x00]))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(utf32LeStream, encoding: Encoding.UTF8, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("C", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct));
        }

        await using (var utf32BeStream = new MultiChunkReadStream([0x00], [0x00], [0xFE], [0xFF], [0x00, 0x00, 0x00, (byte)'D']))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(utf32BeStream, encoding: Encoding.UTF8, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("D", reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct));
        }

        // Exact UTF-16LE BOM alone at EOF must strip the 2-byte BOM rather than yielding garbage.
        await using (var eofBomOnly = new MultiChunkReadStream([0xFF], [0xFE]))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(eofBomOnly, encoding: Encoding.UTF8, leaveOpen: true))
        {
            Assert.False(await reader.MoveNextAsync(ct));
        }

        // Non-BOM chunks must still yield without blocking on the next read.
        var unicodeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var unicodeLiveStream = new LiveChunkStream([(byte)'A', 0x00, (byte)'\n', 0x00], unicodeGate.Task);
        await using (var reader = FixedWidth.CreateAsyncStreamReader(unicodeLiveStream, encoding: Encoding.Unicode, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("A", reader.Current.RawRecord.ToString());
            Assert.Equal(1, unicodeLiveStream.ReadCount);
            unicodeGate.SetResult();
            Assert.False(await reader.MoveNextAsync(ct));
        }

        var latin1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var latin1LiveStream = new LiveChunkStream([(byte)'A', (byte)'\n'], latin1Gate.Task);
        await using (var reader = FixedWidth.CreateAsyncStreamReader(latin1LiveStream, encoding: Encoding.Latin1, leaveOpen: true))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("A", reader.Current.RawRecord.ToString());
            Assert.Equal(1, latin1LiveStream.ReadCount);
            latin1Gate.SetResult();
            Assert.False(await reader.MoveNextAsync(ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_ExplicitUtf16LeAndUtf32Bom_PreservesRecordsAcrossSplitReads()
    {
        var ct = TestContext.Current.CancellationToken;
        // Encoding.Unicode has the FF FE preamble, so its configured preamble consumes FF FE and preserves leading \0A.
        await using (var utf16Stream = new MultiChunkReadStream(
            [0xFF, 0xFE],
            [0x00, 0x00],
            [(byte)'A', 0x00],
            [(byte)'B', 0x00],
            [(byte)'C', 0x00]))
        await using (var reader = FixedWidth.CreateAsyncStreamReader(
            utf16Stream,
            new FixedWidthReadOptions { RecordLength = 2 },
            Encoding.Unicode,
            leaveOpen: true))
        {
            var rows = new List<string>();
            while (await reader.MoveNextAsync(ct))
            {
                rows.Add(reader.Current.RawRecord.ToString());
            }

            Assert.Equal(["\0A", "BC"], rows);
        }

        // BOM-less UTF-16LE has no configured preamble, so BOM auto-detection checks 4-byte UTF-32LE before 2-byte UTF-16LE.
        var utf16LeNoPreamble = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
        byte[] utf32LePayload = [.. Encoding.UTF32.GetPreamble(), .. Encoding.UTF32.GetBytes("ABCD")];
        foreach (int chunkSize in new[] { 1, 2, 3, utf32LePayload.Length })
        {
            await using var utf32LeStream = new ChunkedReadStream(utf32LePayload, chunkSize);
            await using var reader = FixedWidth.CreateAsyncStreamReader(
                utf32LeStream,
                new FixedWidthReadOptions { RecordLength = 2 },
                utf16LeNoPreamble,
                leaveOpen: true);

            var rows = new List<string>();
            while (await reader.MoveNextAsync(ct))
            {
                rows.Add(reader.Current.RawRecord.ToString());
            }

            Assert.Equal(["AB", "CD"], rows);
        }

        var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: false);
        byte[] utf32BePayload = [0x00, 0x00, 0xFE, 0xFF, .. utf32Be.GetBytes("ABCD")];
        foreach (int chunkSize in new[] { 1, 2, 3, utf32BePayload.Length })
        {
            await using var utf32Stream = new ChunkedReadStream(utf32BePayload, chunkSize);
            await using var reader = FixedWidth.CreateAsyncStreamReader(
                utf32Stream,
                new FixedWidthReadOptions { RecordLength = 2 },
                utf32Be,
                leaveOpen: true);

            var rows = new List<string>();
            while (await reader.MoveNextAsync(ct))
            {
                rows.Add(reader.Current.RawRecord.ToString());
            }

            Assert.Equal(["AB", "CD"], rows);
        }

        // Default Encoding.UTF8 with RecordLength = 1 must also assemble 1-byte-chunked UTF-32BE BOM identically to single-read.
        byte[] utf32BeSingleCharRecords = [0x00, 0x00, 0xFE, 0xFF, .. utf32Be.GetBytes("AB")];
        foreach (int chunkSize in new[] { 1, 2, 3, utf32BeSingleCharRecords.Length })
        {
            await using var utf32Stream = new ChunkedReadStream(utf32BeSingleCharRecords, chunkSize);
            await using var reader = FixedWidth.CreateAsyncStreamReader(
                utf32Stream,
                new FixedWidthReadOptions { RecordLength = 1 },
                Encoding.UTF8,
                leaveOpen: true);

            var rows = new List<string>();
            while (await reader.MoveNextAsync(ct))
            {
                rows.Add(reader.Current.RawRecord.ToString());
            }

            Assert.Equal(["A", "B"], rows);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_LongConfiguredPreambleExceeding16KiB_ReadsFullPayload()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] preamble = new byte[20_000];
        Array.Fill(preamble, (byte)'P');
        byte[] body = Encoding.ASCII.GetBytes("ALICE\n");
        byte[] payload = [.. preamble, .. body];

        using var ms = new MemoryStream(payload, writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(
            ms,
            encoding: new LongPreambleAsciiEncoding(preamble),
            leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("ALICE", reader.Current.RawRecord.ToString());
        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_ShortFirstReadThenBomBytes_PreservesMidstreamBytesAndEncoding()
    {
        var ct = TestContext.Current.CancellationToken;

        // Mid-stream U+FEFF must never be stripped or trigger encoding switches under 1-byte or 2-byte reads.
        byte[] linePayload = Encoding.UTF8.GetBytes("AB\n\uFEFFZQ\n");
        var singleReadLines = await ReadAllLinesAsync(linePayload, linePayload.Length, Encoding.UTF8, recordLength: null, ct);
        var oneByteLines = await ReadAllLinesAsync(linePayload, 1, Encoding.UTF8, recordLength: null, ct);
        var twoByteLines = await ReadAllLinesAsync(linePayload, 2, Encoding.UTF8, recordLength: null, ct);
        Assert.Equal(["AB", "\uFEFFZQ"], singleReadLines);
        Assert.Equal(singleReadLines, oneByteLines);
        Assert.Equal(singleReadLines, twoByteLines);

        // Fixed-length records with embedded U+FEFF must preserve all records under 1-byte reads.
        byte[] fixedPayload = Encoding.UTF8.GetBytes("A\uFEFFB");
        var singleFixed = await ReadAllLinesAsync(fixedPayload, fixedPayload.Length, Encoding.UTF8, recordLength: 1, ct);
        var oneByteFixed = await ReadAllLinesAsync(fixedPayload, 1, Encoding.UTF8, recordLength: 1, ct);
        Assert.Equal(["A", "\uFEFF", "B"], singleFixed);
        Assert.Equal(singleFixed, oneByteFixed);

        // Latin-1 short first read followed by EF BB BF must keep the Latin-1 decoder active.
        byte[] latin1Payload = [(byte)'A', 0xEF, 0xBB, 0xBF, 0xE9, (byte)'\n'];
        var singleLatin1 = await ReadAllLinesAsync(latin1Payload, latin1Payload.Length, Encoding.Latin1, recordLength: null, ct);
        await using var multiChunk = new MultiChunkReadStream(
            [(byte)'A'],
            [0xEF, 0xBB, 0xBF, 0xE9, (byte)'\n']);
        await using var latin1Reader = FixedWidth.CreateAsyncStreamReader(multiChunk, encoding: Encoding.Latin1, leaveOpen: true);
        var multiLatin1 = new List<string>();
        while (await latin1Reader.MoveNextAsync(ct))
        {
            multiLatin1.Add(latin1Reader.Current.RawRecord.ToString());
        }

        Assert.Equal(singleLatin1, multiLatin1);

        static async Task<List<string>> ReadAllLinesAsync(
            byte[] payload,
            int chunkSize,
            Encoding encoding,
            int? recordLength,
            CancellationToken token)
        {
            await using var stream = new ChunkedReadStream(payload, chunkSize);
            var options = new FixedWidthReadOptions { RecordLength = recordLength };
            await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options, encoding, leaveOpen: true);
            var rows = new List<string>();
            while (await reader.MoveNextAsync(token))
            {
                rows.Add(reader.Current.RawRecord.ToString());
            }

            return rows;
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_Long32767CharUtf8Line_DoesNotRetainStagedBuffer()
    {
        var ct = TestContext.Current.CancellationToken;
        string longLine = new('x', 32_767);
        byte[] payload = Encoding.UTF8.GetBytes(longLine + "\n" + new string('y', 40_000) + "\n");

        using var ms = new MemoryStream(payload, writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(ms, encoding: Encoding.UTF8, leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(longLine, reader.Current.RawRecord.ToString());
        Assert.False(reader.HasRetainedStagedBuffer);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(40_000, reader.Current.RawRecord.Length);
        Assert.False(reader.HasRetainedStagedBuffer);

        Assert.False(await reader.MoveNextAsync(ct));
        Assert.False(reader.HasRetainedStagedBuffer);
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_IncompleteConfiguredPreambleAtEof_FlushesOriginalDecoder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ms = new MemoryStream([0xFF, 0xFE], writable: false);
        var strictUtf32 = new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
        await using var reader = FixedWidth.CreateAsyncStreamReader(ms, encoding: strictUtf32, leaveOpen: true);

        await Assert.ThrowsAsync<DecoderFallbackException>(async () => await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_IncompleteUtf8AtEof_InvokesFallbackOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var fallback = new CountingDecoderFallback();
        var encoding = Encoding.GetEncoding(Encoding.UTF8.CodePage, EncoderFallback.ReplacementFallback, fallback);
        using var ms = new MemoryStream([(byte)'A', 0xC3], writable: false);
        await using var reader = FixedWidth.CreateAsyncStreamReader(ms, encoding: encoding, leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("A?", reader.Current.RawRecord.ToString());
        Assert.False(await reader.MoveNextAsync(ct));
        Assert.Equal(1, fallback.FallbackCalls);
    }

    [Fact]
    public void CreateAsyncStreamReader_UnreadableStream_ThrowsArgumentExceptionAtConstruction()
    {
        using var writeOnly = new WriteOnlyStream();
        Assert.Throws<ArgumentException>(() => FixedWidth.CreateAsyncStreamReader(writeOnly, leaveOpen: true));
    }

    [Fact(Timeout = 15_000)]
    public async Task FromStreamAsync_LongLineInSmallChunks_ScansLinearly()
    {
        var ct = TestContext.Current.CancellationToken;
        string longName = new('Z', 512 * 1024);
        byte[] payload = Encoding.UTF8.GetBytes($"00042{longName}\n");

        await using var chunkedStream = new ChunkedReadStream(payload, chunkSize: 128);
        var records = new List<LongLineRecord>();
        await foreach (var rec in FixedWidth.Read<LongLineRecord>()
            .WithMaxInputSize(payload.Length + 16)
            .FromStreamAsync(chunkedStream, ct))
        {
            records.Add(rec);
        }

        var single = Assert.Single(records);
        Assert.Equal(42, single.Id);
        Assert.Equal(longName.Length, single.Payload.Length);
        Assert.Equal(longName, single.Payload);
    }

    [Fact(Timeout = 15_000)]
    public async Task FromStreamAsync_WithProgressIntervalOne_ReportsBeforeYield()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = Encoding.UTF8.GetBytes("00001Alice     \n00002Bob       \n");
        var reported = new List<int>();
        var progress = new ImmediateProgress(reported.Add);

        using var ms = new MemoryStream(payload, writable: false);
        await foreach (var rec in FixedWidth.Read<StreamedRecord>()
            .WithProgress(progress, intervalRows: 1)
            .FromStreamAsync(ms, ct))
        {
            Assert.Equal(1, rec.Id);
            Assert.Single(reported);
            Assert.Equal(1, reported[0]);
            break;
        }

        Assert.Equal([1], reported);
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_SmallBufferSize_RespectsLogicalReadSizeForMaxInputSize()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = Encoding.UTF8.GetBytes("A\r\n" + new string('B', 2000));
        using var stream = new NonSeekableStream(payload);
        var options = new FixedWidthReadOptions { MaxInputSize = 1026 };

        await using var reader = FixedWidth.CreateAsyncStreamReader(
            stream,
            options,
            Encoding.UTF8,
            leaveOpen: true,
            bufferSize: 0);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("A", reader.Current.RawRecord.ToString());
        Assert.Equal(1024, reader.BytesRead);

        var ex = await Assert.ThrowsAsync<FixedWidthException>(async () => await reader.MoveNextAsync(ct));
        Assert.Equal(FixedWidthErrorCode.InvalidOptions, ex.ErrorCode);
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_StatelessDefaultDecoder_PreservesReadBoundariesForMultibyteChars()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] firstChunk = new byte[16 * 1024];
        Array.Fill(firstChunk, (byte)'a');
        byte[] secondChunk = new byte[16 * 1024];
        Array.Fill(secondChunk, (byte)'a', 0, secondChunk.Length - 2);
        secondChunk[^2] = 0xC3;
        secondChunk[^1] = 0xA9; // UTF-8 'é'

        await using var multiChunk = new MultiChunkReadStream(firstChunk, secondChunk);
        await using var reader = FixedWidth.CreateAsyncStreamReader(
            multiChunk,
            FixedWidthReadOptions.Default,
            new DefaultDecoderUtf8Encoding(),
            leaveOpen: true);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(new string('a', 32766) + "é", reader.Current.RawRecord.ToString());
        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_NearBufferCapWithTwoCharFallback_ChecksActualEofOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        var encoding = Encoding.GetEncoding(
            Encoding.UTF8.CodePage,
            EncoderFallback.ReplacementFallback,
            new DecoderReplacementFallback("??"));

        byte[] belowCapPayload = new byte[4095];
        Array.Fill(belowCapPayload, (byte)'a');
        using (var ms = new MemoryStream(belowCapPayload, writable: false))
        await using (var reader = new FixedWidthAsyncStreamReader(
            ms, FixedWidthReadOptions.Default, encoding, leaveOpen: true, initialBufferSize: 128, maxBufferSize: 4096))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal(4095, reader.Current.RawRecord.Length);
            Assert.False(await reader.MoveNextAsync(ct));
        }

        byte[] exactCapPayload = new byte[4096];
        Array.Fill(exactCapPayload, (byte)'a');
        using (var ms = new MemoryStream(exactCapPayload, writable: false))
        await using (var reader = new FixedWidthAsyncStreamReader(
            ms, FixedWidthReadOptions.Default, encoding, leaveOpen: true, initialBufferSize: 128, maxBufferSize: 4096))
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal(4096, reader.Current.RawRecord.Length);
            Assert.False(await reader.MoveNextAsync(ct));
        }

        byte[] overflowPayload = [.. belowCapPayload, 0xC3];
        using (var ms = new MemoryStream(overflowPayload, writable: false))
        await using (var reader = new FixedWidthAsyncStreamReader(
            ms, FixedWidthReadOptions.Default, encoding, leaveOpen: true, initialBufferSize: 128, maxBufferSize: 4096))
        {
            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () => await reader.MoveNextAsync(ct));
            Assert.Equal(FixedWidthErrorCode.ParseError, ex.ErrorCode);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_FragmentedPreambleWithOddBufferSize_PreservesLogicalReadSize()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] secondChunk = [0xBB, 0xBF, .. Encoding.UTF8.GetBytes("ALICE\n" + new string('B', 200))];
        await using var multiChunk = new MultiChunkReadStream([0xEF], secondChunk);
        var options = new FixedWidthReadOptions { MaxInputSize = 129 };

        await using var reader = FixedWidth.CreateAsyncStreamReader(
            multiChunk,
            options,
            Encoding.UTF8,
            leaveOpen: true,
            bufferSize: 129);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("ALICE", reader.Current.RawRecord.ToString());
        Assert.Equal(129, reader.BytesRead);

        var ex = await Assert.ThrowsAsync<FixedWidthException>(async () => await reader.MoveNextAsync(ct));
        Assert.Equal(FixedWidthErrorCode.InvalidOptions, ex.ErrorCode);
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_AtBufferCap_PreservesIntactMultibyteWithStatelessDefaultDecoder()
    {
        var ct = TestContext.Current.CancellationToken;

        // Exercise actual stagedChars decode at cap: 4,095 ASCII bytes leave 1 char slot before [0xC3, 0xA9] ('é') arrives.
        byte[] prefixAscii = new byte[4095];
        Array.Fill(prefixAscii, (byte)'a');
        await using (var stagedStream = new MultiChunkReadStream(prefixAscii, [0xC3, 0xA9]))
        await using (var fixedReader = new FixedWidthAsyncStreamReader(
            stagedStream,
            new FixedWidthReadOptions { RecordLength = 4096 },
            new DefaultDecoderUtf8Encoding(),
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096))
        {
            Assert.True(await fixedReader.MoveNextAsync(ct));
            Assert.Equal(new string('a', 4095) + "é", fixedReader.Current.RawRecord.ToString());
            Assert.False(await fixedReader.MoveNextAsync(ct));
        }

        byte[] chunk1 = [.. Encoding.UTF8.GetBytes(new string('a', 4000) + "\n" + new string('b', 90))];
        byte[] chunk2 = [.. Encoding.UTF8.GetBytes(new string('b', 100) + "é\n")];
        await using var multiChunk = new MultiChunkReadStream(chunk1, chunk2);

        await using var reader = new FixedWidthAsyncStreamReader(
            multiChunk,
            FixedWidthReadOptions.Default,
            new DefaultDecoderUtf8Encoding(),
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(new string('a', 4000), reader.Current.RawRecord.ToString());
        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(new string('b', 190) + "é", reader.Current.RawRecord.ToString());
        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_AtBufferCapOverflowAndSurrogatePair_ThrowsParseErrorAndPreservesFallbackException()
    {
        var ct = TestContext.Current.CancellationToken;

        byte[] exactFillPlusOne = [.. Encoding.UTF8.GetBytes(new string('a', 4096)), (byte)'x'];
        using (var ms = new MemoryStream(exactFillPlusOne, writable: false))
        await using (var reader = new FixedWidthAsyncStreamReader(
            ms, FixedWidthReadOptions.Default, Encoding.UTF8, leaveOpen: true, initialBufferSize: 128, maxBufferSize: 4096))
        {
            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () => await reader.MoveNextAsync(ct));
            Assert.Equal(FixedWidthErrorCode.ParseError, ex.ErrorCode);
        }

        byte[] surrogateAtLastSlot = [.. Encoding.UTF8.GetBytes(new string('a', 4095)), 0xF0, 0x9F, 0x98, 0x80];
        using (var ms = new MemoryStream(surrogateAtLastSlot, writable: false))
        await using (var reader = new FixedWidthAsyncStreamReader(
            ms, FixedWidthReadOptions.Default, Encoding.UTF8, leaveOpen: true, initialBufferSize: 128, maxBufferSize: 4096))
        {
            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () => await reader.MoveNextAsync(ct));
            Assert.Equal(FixedWidthErrorCode.ParseError, ex.ErrorCode);
        }

        byte[] invalidBytes = [.. Encoding.UTF8.GetBytes("aaaaaaaaaa"), 0xFF];
        using (var ms = new MemoryStream(invalidBytes, writable: false))
        await using (var reader = new FixedWidthAsyncStreamReader(
            ms,
            FixedWidthReadOptions.Default,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096))
        {
            await Assert.ThrowsAsync<DecoderFallbackException>(async () => await reader.MoveNextAsync(ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateAsyncStreamReader_AtBufferCap_EofUtf16TwoReplacementsThrowsParseError_AndNewlineSplitFallbackYieldsBothRows()
    {
        var ct = TestContext.Current.CancellationToken;

        // Pass B P2: 4,095 chars + UTF-16LE high surrogate + odd byte emits 2 replacement chars at EOF -> ParseError, not ArgumentException.
        byte[] utf16Prefix = Encoding.Unicode.GetBytes(new string('a', 4095));
        byte[] utf16Payload = [.. utf16Prefix, 0x00, 0xD8, 0x61];
        using (var ms = new MemoryStream(utf16Payload, writable: false))
        await using (var reader = new FixedWidthAsyncStreamReader(
            ms, FixedWidthReadOptions.Default, Encoding.Unicode, leaveOpen: true, initialBufferSize: 128, maxBufferSize: 4096))
        {
            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () => await reader.MoveNextAsync(ct));
            Assert.Equal(FixedWidthErrorCode.ParseError, ex.ErrorCode);
        }

        // Pass A P2 + Pass B P3: 4,095 chars + incomplete UTF-8 with "\nX", "\rX", and "\r\nX" fallbacks stage EOF output across row boundaries at cap.
        string[] splitFallbacks = ["\nX", "\rX", "\r\nX"];
        foreach (string fallbackText in splitFallbacks)
        {
            var splitEncoding = Encoding.GetEncoding(
                Encoding.UTF8.CodePage,
                EncoderFallback.ReplacementFallback,
                new DecoderReplacementFallback(fallbackText));
            byte[] splitPayload = [.. Encoding.UTF8.GetBytes(new string('a', 4095)), 0xC3];
            using var splitMs = new MemoryStream(splitPayload, writable: false);
            await using var splitReader = new FixedWidthAsyncStreamReader(
                splitMs, FixedWidthReadOptions.Default, splitEncoding, leaveOpen: true, initialBufferSize: 128, maxBufferSize: 4096);

            Assert.True(await splitReader.MoveNextAsync(ct));
            Assert.Equal(new string('a', 4095), splitReader.Current.RawRecord.ToString());
            Assert.True(await splitReader.MoveNextAsync(ct));
            Assert.Equal("X", splitReader.Current.RawRecord.ToString());
            Assert.False(await splitReader.MoveNextAsync(ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CreateDeserializationStreamReader_AllowsLargeUnboundedRecords_WhileCreateAsyncStreamReaderKeeps128MiCap()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ms = new MemoryStream("00001Hello\n"u8.ToArray());

        await using var rawReader = FixedWidth.CreateAsyncStreamReader(ms);
        Assert.Equal(128 * 1024 * 1024, rawReader.GetMaxBufferSize());

        await using var typedReader = FixedWidth.CreateDeserializationStreamReader(
            ms,
            FixedWidthReadOptions.Default,
            Encoding.UTF8,
            leaveOpen: true);
        Assert.Equal(Array.MaxLength, typedReader.GetMaxBufferSize());

        string longPayload = new('X', 512 * 1024);
        string line = "00007" + longPayload + "\n";
        using var recordStream = new NonSeekableStream(Encoding.UTF8.GetBytes(line));

        var staticRecords = new List<LongLineRecord>();
        await foreach (var item in FixedWidth.DeserializeRecordsAsync<LongLineRecord>(
            recordStream,
            cancellationToken: ct))
        {
            staticRecords.Add(item);
        }

        var single = Assert.Single(staticRecords);
        Assert.Equal(7, single.Id);
        Assert.Equal(longPayload, single.Payload);
    }

    [GenerateBinder]
    public sealed class LongLineRecord
    {
        [PositionalMap(Start = 0, Length = 5, Alignment = FieldAlignment.Right, PadChar = '0')]
        public int Id { get; set; }

        [PositionalMap(Start = 5, Length = 512 * 1024)]
        public string Payload { get; set; } = string.Empty;
    }

    private sealed class ImmediateProgress(Action<int> callback) : IProgress<FixedWidthProgress>
    {
        public void Report(FixedWidthProgress value) => callback(value.RecordsProcessed);
    }

    private sealed class DefaultDecoderUtf8Encoding : Encoding
    {
        public override int GetByteCount(char[] chars, int index, int count) => UTF8.GetByteCount(chars, index, count);
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
            => UTF8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
        public override int GetCharCount(byte[] bytes, int index, int count) => UTF8.GetCharCount(bytes, index, count);
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            => UTF8.GetChars(bytes, byteIndex, byteCount, chars, charIndex);
        public override int GetMaxByteCount(int charCount) => UTF8.GetMaxByteCount(charCount);
        public override int GetMaxCharCount(int byteCount) => UTF8.GetMaxCharCount(byteCount);
    }

    private sealed class DefaultDecoderAsciiEncoding : Encoding
    {
        public override int GetByteCount(char[] chars, int index, int count) => ASCII.GetByteCount(chars, index, count);
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
            => ASCII.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
        public override int GetCharCount(byte[] bytes, int index, int count) => ASCII.GetCharCount(bytes, index, count);
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            => ASCII.GetChars(bytes, byteIndex, byteCount, chars, charIndex);
        public override int GetMaxByteCount(int charCount) => ASCII.GetMaxByteCount(charCount);
        public override int GetMaxCharCount(int byteCount) => ASCII.GetMaxCharCount(byteCount);
    }

    private sealed class LongPreambleAsciiEncoding(byte[] preamble) : Encoding
    {
        public override byte[] GetPreamble() => [.. preamble];
        public override int GetByteCount(char[] chars, int index, int count) => ASCII.GetByteCount(chars, index, count);
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
            => ASCII.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
        public override int GetCharCount(byte[] bytes, int index, int count) => ASCII.GetCharCount(bytes, index, count);
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            => ASCII.GetChars(bytes, byteIndex, byteCount, chars, charIndex);
        public override int GetMaxByteCount(int charCount) => ASCII.GetMaxByteCount(charCount);
        public override int GetMaxCharCount(int byteCount) => ASCII.GetMaxCharCount(byteCount);
    }

    private sealed class CountingDecoderFallback : DecoderFallback
    {
        public int FallbackCalls { get; private set; }
        public override int MaxCharCount => 1;

        public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer(this);

        private sealed class Buffer(CountingDecoderFallback owner) : DecoderFallbackBuffer
        {
            private bool hasChar;

            public override int Remaining => hasChar ? 1 : 0;

            public override bool Fallback(byte[] bytesUnknown, int index)
            {
                owner.FallbackCalls++;
                hasChar = true;
                return true;
            }

            public override char GetNextChar()
            {
                if (!hasChar)
                    return '\0';
                hasChar = false;
                return '?';
            }

            public override bool MovePrevious() => false;
            public override void Reset() => hasChar = false;
        }
    }

    private sealed class MultiChunkReadStream(params byte[][] chunks) : Stream
    {
        private int index;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index >= chunks.Length)
                return ValueTask.FromResult(0);

            byte[] chunk = chunks[index++];
            int toCopy = Math.Min(buffer.Length, chunk.Length);
            chunk.AsMemory(0, toCopy).CopyTo(buffer);
            if (toCopy < chunk.Length)
            {
                chunks[--index] = chunk[toCopy..];
            }

            return ValueTask.FromResult(toCopy);
        }
    }

    private sealed class WriteOnlyStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private sealed class ChunkedReadStream(byte[] data, int chunkSize) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toCopy = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - position);
            if (toCopy <= 0)
            {
                return ValueTask.FromResult(0);
            }

            data.AsMemory(position, toCopy).CopyTo(buffer);
            position += toCopy;
            return ValueTask.FromResult(toCopy);
        }
    }

    private sealed class LiveChunkStream(byte[] firstChunk, Task secondReadGate) : Stream
    {
        private int readCount;

        public int ReadCount => Volatile.Read(ref readCount);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int attempt = Interlocked.Increment(ref readCount);
            if (attempt == 1)
            {
                int toCopy = Math.Min(buffer.Length, firstChunk.Length);
                firstChunk.AsMemory(0, toCopy).CopyTo(buffer);
                return toCopy;
            }

            await secondReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int toCopy = Math.Min(count, data.Length - position);
            if (toCopy <= 0)
                return 0;

            Buffer.BlockCopy(data, position, buffer, offset, toCopy);
            position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toCopy = Math.Min(buffer.Length, data.Length - position);
            if (toCopy <= 0)
                return ValueTask.FromResult(0);

            data.AsMemory(position, toCopy).CopyTo(buffer);
            position += toCopy;
            return ValueTask.FromResult(toCopy);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CreateAsyncStreamReader_SuspendedRefillAtBufferCapFollowedBySuspendedLookahead_CompletesWithoutHanging()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] capLine = new byte[128];
        Array.Fill(capLine, (byte)'a');

        using var stream = new SuspendedCapLookaheadStream("x\n"u8.ToArray(), capLine, "\n"u8.ToArray());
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
        Assert.Equal(new string('a', 128), reader.Current.RawRecord.ToString());

        Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    private sealed class SuspendedCapLookaheadStream(byte[] firstChunk, byte[] capChunk, byte[] lookaheadChunk) : Stream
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

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                firstChunk.CopyTo(buffer);
                return firstChunk.Length;
            }

            await Task.Yield();
            if (call == 2)
            {
                int toCopy = Math.Min(buffer.Length, capChunk.Length);
                capChunk.AsMemory(0, toCopy).CopyTo(buffer);
                return toCopy;
            }

            if (call == 3)
            {
                lookaheadChunk.CopyTo(buffer);
                return lookaheadChunk.Length;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CreateAsyncStreamReader_SuspendedRefillAtBufferCapLookahead_PreservesCallerExecutionContextAndSuppressFlow()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] capLine = new byte[128];
        Array.Fill(capLine, (byte)'a');
        var ambient = new AsyncLocal<string?>();

        // 1. Caller ExecutionContext flows into suspended cap lookahead read (call 3), not producer thread context.
        using (var stream = new ContextObservingCapLookaheadStream(ambient, "x\n"u8.ToArray(), capLine, "\n"u8.ToArray()))
        await using (var reader = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
            stream,
            new FixedWidthReadOptions(),
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 128))
        {
            Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            ambient.Value = "caller";
            ValueTask<bool> pendingCapRow = reader.MoveNextAsync(ct);
            Assert.False(pendingCapRow.IsCompleted);

            await Task.Run(() =>
            {
                ambient.Value = "producer";
                stream.CompleteCapRead();
            }, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(await pendingCapRow.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("caller", stream.LookaheadObservedAmbient);
            Assert.False(stream.LookaheadObservedFlowSuppressed);
            Assert.Equal(new('a', 128), reader.Current.RawRecord.ToString());
            Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // 2. ExecutionContext.SuppressFlow() at MoveNextAsync call site is preserved across cap lookahead.
        using var suppressedStream = new ContextObservingCapLookaheadStream(ambient, "x\n"u8.ToArray(), capLine, "\n"u8.ToArray());
        await using var suppressedReader = new HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader(
            suppressedStream,
            new FixedWidthReadOptions(),
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 128);
        Assert.True(await suppressedReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        ambient.Value = "caller-suppressed";
        ValueTask<bool> pendingSuppressed = MoveWithSuppressedFlow(suppressedReader, ct);
        Assert.False(pendingSuppressed.IsCompleted);

        await Task.Run(() =>
        {
            ambient.Value = "producer";
            suppressedStream.CompleteCapRead();
        }, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(await pendingSuppressed.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.True(suppressedStream.LookaheadObservedFlowSuppressed);
        Assert.NotEqual("caller-suppressed", suppressedStream.LookaheadObservedAmbient);
        Assert.Equal(new('a', 128), suppressedReader.Current.RawRecord.ToString());

        static ValueTask<bool> MoveWithSuppressedFlow(
            HeroParser.FixedWidths.Streaming.FixedWidthAsyncStreamReader reader,
            CancellationToken token)
        {
            using (ExecutionContext.SuppressFlow())
            {
                return reader.MoveNextAsync(token);
            }
        }
    }

    private sealed class ContextObservingCapLookaheadStream(
        AsyncLocal<string?> ambient,
        byte[] firstChunk,
        byte[] capChunk,
        byte[] lookaheadChunk) : Stream, System.Threading.Tasks.Sources.IValueTaskSource<int>
    {
        private int calls;
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<int> core;
        private Memory<byte> destination;

        public string? LookaheadObservedAmbient { get; private set; }
        public bool LookaheadObservedFlowSuppressed { get; private set; }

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
                LookaheadObservedAmbient = ambient.Value;
                LookaheadObservedFlowSuppressed = ExecutionContext.IsFlowSuppressed();
                lookaheadChunk.CopyTo(buffer);
                return ValueTask.FromResult(lookaheadChunk.Length);
            }

            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public void CompleteCapRead()
        {
            int toCopy = Math.Min(destination.Length, capChunk.Length);
            capChunk.AsMemory(0, toCopy).CopyTo(destination);
            core.SetResult(toCopy);
        }

        public int GetResult(short token) => core.GetResult(token);
        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(continuation, state, token, flags);
    }
}
