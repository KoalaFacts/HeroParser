using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Streaming;
using System.Text;
using Xunit;

namespace HeroParser.Tests.FixedWidths;

/// <summary>
/// Comprehensive tests for FixedWidthAsyncStreamReader.
/// </summary>
public class FixedWidthAsyncStreamReaderTests
{
    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_SingleLine_ReadsCorrectly()
    {
        var data = "ALICE               00030NYC            ";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));

        var row = reader.Current;
        Assert.Equal(1, row.RecordNumber);
        Assert.Equal(40, row.Length);

        Assert.False(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_MultipleLines_ReadsAllRecords()
    {
        var data = "ALICE               00030NYC            \r\n" +
                   "BOB                 00025LOS ANGELES    \r\n" +
                   "CHARLIE             00035SAN FRANCISCO  ";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        var recordCount = 0;
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            recordCount++;
            Assert.Equal(recordCount, reader.Current.RecordNumber);
        }

        Assert.Equal(3, recordCount);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_UnixLineEndings_ReadsCorrectly()
    {
        var data = "LINE1               \n" +
                   "LINE2               \n" +
                   "LINE3               ";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        var recordCount = 0;
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            recordCount++;
        }

        Assert.Equal(3, recordCount);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task Current_RawRecord_ReturnsCorrectSpan()
    {
        var data = "TEST DATA HERE     ";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));

        var rawRecord = reader.Current.RawRecord;
        Assert.Equal(data, new string(rawRecord));
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task Current_GetField_ExtractsFieldCorrectly()
    {
        var data = "ALICE               00030NYC            ";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));

        var name = reader.Current.GetField(0, 20);
        var age = reader.Current.GetField(20, 5);
        var city = reader.Current.GetField(25, 15);

        Assert.Equal("ALICE", name.ToString());
        Assert.Equal("00030", age.ToString());
        Assert.Equal("NYC", city.ToString());
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_FixedLength_ReadsRecordsWithoutNewlines()
    {
        // Three 20-char records with no newlines
        var data = "RECORD1             " +
                   "RECORD2             " +
                   "RECORD3             ";

        var options = new FixedWidthReadOptions { RecordLength = 20 };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(3, records.Count);
        Assert.Equal("RECORD1", records[0]);
        Assert.Equal("RECORD2", records[1]);
        Assert.Equal("RECORD3", records[2]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_FixedLength_SkipRows_SkipsRecords()
    {
        // Three 20-char records with no newlines
        var data = "RECORD1             " +
                   "RECORD2             " +
                   "RECORD3             ";

        var options = new FixedWidthReadOptions { RecordLength = 20, SkipRows = 1 };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(2, records.Count);
        Assert.Equal("RECORD2", records[0]);
        Assert.Equal("RECORD3", records[1]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_FixedLength_ThrowsOnPartialRecord()
    {
        // Two full records + partial record (only 10 chars)
        var data = "RECORD1             " +
                   "RECORD2             " +
                   "PARTIAL   ";

        var options = new FixedWidthReadOptions { RecordLength = 20 };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        // Read first two records successfully
        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));

        // Third record should throw due to partial data
        var ex = await Assert.ThrowsAsync<FixedWidthException>(
            () => reader.MoveNextAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(FixedWidthErrorCode.InvalidRecordLength, ex.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_SkipEmptyLines_SkipsEmptyLines()
    {
        var data = "LINE1               \r\n" +
                   "\r\n" +
                   "LINE2               \r\n" +
                   "\r\n" +
                   "\r\n" +
                   "LINE3               ";

        var options = new FixedWidthReadOptions { SkipEmptyLines = true };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).TrimEnd());
        }

        Assert.Equal(3, records.Count);
        Assert.Equal("LINE1", records[0].Trim());
        Assert.Equal("LINE2", records[1].Trim());
        Assert.Equal("LINE3", records[2].Trim());
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_IncludeEmptyLines_IncludesEmptyLines()
    {
        var data = "LINE1\r\n\r\nLINE2";

        var options = new FixedWidthReadOptions { SkipEmptyLines = false };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var recordCount = 0;
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            recordCount++;
        }

        Assert.Equal(3, recordCount); // LINE1, empty, LINE2
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_CommentCharacter_SkipsCommentLines()
    {
        var data = "# This is a comment\r\n" +
                   "DATA LINE 1         \r\n" +
                   "# Another comment\r\n" +
                   "DATA LINE 2         ";

        var options = new FixedWidthReadOptions { CommentCharacter = '#' };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(2, records.Count);
        Assert.StartsWith("DATA LINE 1", records[0]);
        Assert.StartsWith("DATA LINE 2", records[1]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_SkipRows_SkipsInitialRows()
    {
        var data = "HEADER ROW          \r\n" +
                   "HEADER ROW 2        \r\n" +
                   "DATA ROW 1          \r\n" +
                   "DATA ROW 2          ";

        var options = new FixedWidthReadOptions { SkipRows = 2 };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(2, records.Count);
        Assert.StartsWith("DATA ROW 1", records[0]);
        Assert.StartsWith("DATA ROW 2", records[1]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_SkipMoreRowsThanAvailable_ReturnsNoRecords()
    {
        var data = "ROW1\r\nROW2\r\nROW3";

        var options = new FixedWidthReadOptions { SkipRows = 10 };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        Assert.False(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_HasHeaderRow_SkipsHeaderRow()
    {
        var data = "Name      Value\r\n" +
                   "Alice       100\r\n" +
                   "Bob         200";

        var options = new FixedWidthReadOptions { HasHeaderRow = true };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(2, records.Count);
        Assert.Equal("Alice       100", records[0]);
        Assert.Equal("Bob         200", records[1]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_HasHeaderRow_WithSkipRows_SkipsBoth()
    {
        var data = "# Metadata line\r\n" +
                   "Name      Value\r\n" +
                   "Alice       100\r\n" +
                   "Bob         200";

        var options = new FixedWidthReadOptions { SkipRows = 1, HasHeaderRow = true };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(2, records.Count);
        Assert.Equal("Alice       100", records[0]);
        Assert.Equal("Bob         200", records[1]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_FixedLength_HasHeaderRow_SkipsHeaderRecord()
    {
        // Three 20-char records: header + 2 data
        var data = "HEADER              " +
                   "RECORD1             " +
                   "RECORD2             ";

        var options = new FixedWidthReadOptions { RecordLength = 20, HasHeaderRow = true };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(2, records.Count);
        Assert.Equal("RECORD1", records[0]);
        Assert.Equal("RECORD2", records[1]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_MaxRecordCount_ThrowsWhenExceeded()
    {
        var data = "ROW1\r\nROW2\r\nROW3\r\nROW4\r\nROW5";

        var options = new FixedWidthReadOptions { MaxRecordCount = 3 };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        // Read 3 records successfully
        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));

        // Fourth record should throw
        var ex = await Assert.ThrowsAsync<FixedWidthException>(
            () => reader.MoveNextAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task BytesRead_TracksApproximateBytesRead()
    {
        var data = "LINE 1\r\nLINE 2\r\nLINE 3";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        Assert.Equal(0, reader.BytesRead);

        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            // BytesRead should increase
        }

        Assert.True(reader.BytesRead > 0, "BytesRead should be greater than 0 after reading");
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task SourceLineNumber_WhenTracked_ReturnsCorrectLineNumber()
    {
        var data = "LINE1\r\nLINE2\r\nLINE3";

        var options = new FixedWidthReadOptions { TrackSourceLineNumbers = true };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, reader.Current.SourceLineNumber);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, reader.Current.SourceLineNumber);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(3, reader.Current.SourceLineNumber);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task SourceLineNumber_WithSkippedRows_CorrectlyOffsets()
    {
        var data = "HEADER\r\nDATA1\r\nDATA2";

        var options = new FixedWidthReadOptions
        {
            TrackSourceLineNumbers = true,
            SkipRows = 1
        };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, reader.Current.SourceLineNumber); // Line 2 (after header)
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_CancellationToken_ThrowsWhenCancelled()
    {
        var data = GenerateLargeData(1000);
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => reader.MoveNextAsync(cts.Token).AsTask());
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task DisposeAsync_CanBeCalledMultipleTimes()
    {
        var data = "TEST";
        await using var stream = CreateStream(data);
        var reader = FixedWidth.CreateAsyncStreamReader(stream);

        await reader.DisposeAsync();
        await reader.DisposeAsync(); // Should not throw
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task DisposeAsync_LeaveOpenFalse_DisposesUnderlyingStream()
    {
        var data = "TEST";
        var stream = CreateStream(data);
        var reader = FixedWidth.CreateAsyncStreamReader(stream, leaveOpen: false);

        await reader.DisposeAsync();

        Assert.False(stream.CanRead, "Stream should be disposed");
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task DisposeAsync_LeaveOpenTrue_KeepsStreamOpen()
    {
        var data = "TEST";
        await using var stream = CreateStream(data);
        var reader = FixedWidth.CreateAsyncStreamReader(stream, leaveOpen: true);

        await reader.DisposeAsync();

        Assert.True(stream.CanRead, "Stream should still be readable");
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_UnicodeContent_ReadsCorrectly()
    {
        var data = "日本語テスト        \r\n" +
                   "한국어 테스트       \r\n" +
                   "中文测试            ";
        await using var stream = CreateStream(data, Encoding.UTF8);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, encoding: Encoding.UTF8);

        var records = new List<string>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add(new string(reader.Current.RawRecord).Trim());
        }

        Assert.Equal(3, records.Count);
        Assert.Contains("日本語", records[0]);
        Assert.Contains("한국어", records[1]);
        Assert.Contains("中文", records[2]);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_UTF8BOM_HandlesCorrectly()
    {
        var data = "TEST DATA";
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(data)).ToArray();
        await using var stream = new MemoryStream(bytes);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));

        var rawRecord = new string(reader.Current.RawRecord);
        Assert.Equal("TEST DATA", rawRecord);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.INTEGRATION)]
    public async Task MoveNextAsync_LargeFile_StreamsEfficiently()
    {
        const int recordCount = 10_000;
        var data = GenerateLargeData(recordCount);
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        var count = 0;
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            count++;
        }

        Assert.Equal(recordCount, count);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.INTEGRATION)]
    public async Task MoveNextAsync_LargeRecords_HandlesBufferGrowth()
    {
        // Create a record larger than default buffer
        var longLine = new string('X', 50_000) + "\r\n";
        var data = longLine + longLine;

        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, bufferSize: 1024);

        var count = 0;
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            count++;
            Assert.Equal(50_000, reader.Current.Length);
        }

        Assert.Equal(2, count);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task Builder_FromFileAsync_CreatesReader()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"fixedwidth_reader_test_{Guid.NewGuid()}.dat");
        var data = "LINE1\r\nLINE2\r\nLINE3";

        try
        {
            await File.WriteAllTextAsync(tempPath, data, TestContext.Current.CancellationToken);

            await using var reader = FixedWidth.Read()
                .SkipEmptyLines()
                .FromFileAsync(tempPath);

            var count = 0;
            while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
            {
                count++;
            }

            Assert.Equal(3, count);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task Builder_FromStreamAsync_CreatesReader()
    {
        var data = "LINE1\r\nLINE2\r\nLINE3";
        await using var stream = CreateStream(data);

        await using var reader = FixedWidth.Read()
            .SkipEmptyLines()
            .FromStreamAsync(stream, leaveOpen: true);

        var count = 0;
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            count++;
        }

        Assert.Equal(3, count);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task Builder_WithAllOptions_CreatesConfiguredReader()
    {
        // SkipRows happens before any processing (including comment handling)
        // So we skip the comment line with SkipRows, then process remaining lines
        var data = "# Skip this\r\n# Comment\r\nDATA1\r\n\r\nDATA2";
        await using var stream = CreateStream(data);

        await using var reader = FixedWidth.Read()
            .WithCommentCharacter('#')
            .SkipRows(1)  // Skip first line (# Skip this)
            .SkipEmptyLines()
            .TrackLineNumbers()
            .FromStreamAsync(stream);

        // After SkipRows=1: # Comment, DATA1, (empty), DATA2
        // Comment handling skips: # Comment
        // Empty line handling skips: (empty)
        // Remaining: DATA1, DATA2
        var records = new List<(string Data, int LineNumber)>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            records.Add((new string(reader.Current.RawRecord).Trim(), reader.Current.SourceLineNumber));
        }

        Assert.Equal(2, records.Count);
        Assert.Equal("DATA1", records[0].Data);
        Assert.Equal("DATA2", records[1].Data);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_EmptyFile_ReturnsFalse()
    {
        await using var stream = CreateStream("");
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        Assert.False(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_OnlyNewlines_WithSkipEmpty_ReturnsFalse()
    {
        var data = "\r\n\r\n\r\n";
        var options = new FixedWidthReadOptions { SkipEmptyLines = true };
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        Assert.False(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_SingleCharacterLines_ReadsCorrectly()
    {
        var data = "A\r\nB\r\nC";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        var chars = new List<char>();
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            chars.Add(reader.Current.RawRecord[0]);
        }

        Assert.Equal(['A', 'B', 'C'], chars);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_NoTrailingNewline_ReadsLastRecord()
    {
        var data = "LINE1\r\nLINE2\r\nLINE3"; // No trailing newline
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        var count = 0;
        string? lastRecord = null;
        while (await reader.MoveNextAsync(TestContext.Current.CancellationToken))
        {
            count++;
            lastRecord = new string(reader.Current.RawRecord);
        }

        Assert.Equal(3, count);
        Assert.Equal("LINE3", lastRecord);
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CreateAsyncStreamReader_FromFile_OpensFileCorrectly()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"fixedwidth_api_test_{Guid.NewGuid()}.dat");
        var data = "TEST DATA";

        try
        {
            await File.WriteAllTextAsync(tempPath, data, TestContext.Current.CancellationToken);

            await using var reader = FixedWidth.CreateAsyncStreamReader(tempPath);

            Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
            Assert.Equal("TEST DATA", new string(reader.Current.RawRecord));
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CreateAsyncStreamReader_FromStream_ReadsCorrectly()
    {
        var data = "TEST DATA";
        await using var stream = CreateStream(data);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        Assert.True(await reader.MoveNextAsync(TestContext.Current.CancellationToken));
        Assert.Equal("TEST DATA", new string(reader.Current.RawRecord));
    }

    [Theory(Timeout = 15_000)]
    [InlineData("X\n")]
    [InlineData("\nX\n")]
    [InlineData("")]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_TrailingCrAtMaxBufferSize_AcrossSeparateReads_ReadsCleanly(string tailChunk)
    {
        var ct = TestContext.Current.CancellationToken;
        string maxLine = new('A', 4095);
        byte[] firstChunk = Encoding.UTF8.GetBytes(maxLine + "\r");
        byte[] secondChunk = Encoding.UTF8.GetBytes(tailChunk);

        await using var stream = new TwoChunkStream(firstChunk, secondChunk);
        await using var reader = new FixedWidthAsyncStreamReader(
            stream,
            FixedWidthReadOptions.Default,
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(maxLine, new string(reader.Current.RawRecord));

        if (tailChunk.Length > 0)
        {
            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal("X", new string(reader.Current.RawRecord));
        }

        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Theory(Timeout = 15_000)]
    [InlineData("DATA\n")]
    [InlineData("\nDATA\n")]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task SkipRowsAndHeader_TrailingCrAtMaxBufferSize_AcrossSeparateReads_ReadsCleanly(string tailChunk)
    {
        var ct = TestContext.Current.CancellationToken;
        string maxLine = new('H', 4095);
        byte[] firstChunk = Encoding.UTF8.GetBytes(maxLine + "\r");
        byte[] secondChunk = Encoding.UTF8.GetBytes(tailChunk);

        await using var skipStream = new TwoChunkStream(firstChunk, secondChunk);
        await using (var skipReader = new FixedWidthAsyncStreamReader(
            skipStream,
            new FixedWidthReadOptions { SkipRows = 1 },
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096))
        {
            Assert.True(await skipReader.MoveNextAsync(ct));
            Assert.Equal("DATA", new string(skipReader.Current.RawRecord));
            Assert.False(await skipReader.MoveNextAsync(ct));
        }

        await using var headerStream = new TwoChunkStream(firstChunk, secondChunk);
        await using var headerReader = new FixedWidthAsyncStreamReader(
            headerStream,
            FixedWidthReadOptions.Default,
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096);
        string? header = await headerReader.ReadHeaderRowTextAsync(ct);
        Assert.Equal(maxLine, header);
        Assert.True(await headerReader.MoveNextAsync(ct));
        Assert.Equal("DATA", new string(headerReader.Current.RawRecord));
        Assert.False(await headerReader.MoveNextAsync(ct));
    }

    [Theory(Timeout = 15_000)]
    [InlineData("\nDATA\n", "DATA")]
    [InlineData("\rDATA\n", "DATA")]
    [InlineData("\r\nDATA\n", "DATA")]
    [InlineData("", null)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAndSkipAndHeader_RecordExactlyAtMaxBufferSize_ReadsCleanly(string tailChunk, string? expectedSecond)
    {
        var ct = TestContext.Current.CancellationToken;
        string maxLine = new('M', 4096);
        byte[] firstChunk = Encoding.UTF8.GetBytes(maxLine);
        byte[] secondChunk = Encoding.UTF8.GetBytes(tailChunk);

        foreach (bool singleStream in (bool[])[true, false])
        {
            await using Stream stream = singleStream
                ? new MemoryStream([.. firstChunk, .. secondChunk], writable: false)
                : new TwoChunkStream(firstChunk, secondChunk);
            await using var reader = new FixedWidthAsyncStreamReader(
                stream,
                FixedWidthReadOptions.Default,
                Encoding.UTF8,
                leaveOpen: true,
                initialBufferSize: 128,
                maxBufferSize: 4096);

            Assert.True(await reader.MoveNextAsync(ct));
            Assert.Equal(maxLine, new string(reader.Current.RawRecord));
            if (expectedSecond is not null)
            {
                Assert.True(await reader.MoveNextAsync(ct));
                Assert.Equal(expectedSecond, new string(reader.Current.RawRecord));
            }

            Assert.False(await reader.MoveNextAsync(ct));
        }

        if (expectedSecond is not null)
        {
            await using var skipStream = new TwoChunkStream(firstChunk, secondChunk);
            await using var skipReader = new FixedWidthAsyncStreamReader(
                skipStream,
                new FixedWidthReadOptions { SkipRows = 1 },
                Encoding.UTF8,
                leaveOpen: true,
                initialBufferSize: 128,
                maxBufferSize: 4096);
            Assert.True(await skipReader.MoveNextAsync(ct));
            Assert.Equal(expectedSecond, new string(skipReader.Current.RawRecord));
            Assert.False(await skipReader.MoveNextAsync(ct));

            await using var headerStream = new TwoChunkStream(firstChunk, secondChunk);
            await using var headerReader = new FixedWidthAsyncStreamReader(
                headerStream,
                FixedWidthReadOptions.Default,
                Encoding.UTF8,
                leaveOpen: true,
                initialBufferSize: 128,
                maxBufferSize: 4096);
            Assert.Equal(maxLine, await headerReader.ReadHeaderRowTextAsync(ct));
            Assert.True(await headerReader.MoveNextAsync(ct));
            Assert.Equal(expectedSecond, new string(headerReader.Current.RawRecord));
            Assert.False(await headerReader.MoveNextAsync(ct));
        }

        await using var overLimitStream = new MemoryStream(Encoding.UTF8.GetBytes(new string('M', 4097) + "\n"), writable: false);
        await using var overLimitReader = new FixedWidthAsyncStreamReader(
            overLimitStream,
            FixedWidthReadOptions.Default,
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096);
        await Assert.ThrowsAsync<FixedWidthException>(async () => await overLimitReader.MoveNextAsync(ct));
    }

    [Theory(Timeout = 15_000)]
    [InlineData("\nDATA\n")]
    [InlineData("DATA\n")]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_CapLengthRecordCrLookaheadCanceled_RetryReadsRecordAndNextRow(string postCrTail)
    {
        var ct = TestContext.Current.CancellationToken;
        string maxLine = new('M', 4096);
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = new CancelOnThirdStageStream(
            Encoding.UTF8.GetBytes(maxLine),
            "\r"u8.ToArray(),
            Encoding.UTF8.GetBytes(postCrTail),
            cancelCts);
        await using var reader = new FixedWidthAsyncStreamReader(
            stream,
            FixedWidthReadOptions.Default,
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 128,
            maxBufferSize: 4096);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.MoveNextAsync(cancelCts.Token));
        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(maxLine, new string(reader.Current.RawRecord));
        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal("DATA", new string(reader.Current.RawRecord));
        Assert.False(await reader.MoveNextAsync(ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task ReadHeaderRowTextAsync_FixedLengthPartialHeader_ValidatesHeaderMismatchLikeSync()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PartialHeaderRecord>()
            .WithRecordLength(6)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var syncEx = Assert.Throws<InvalidOperationException>(() => builder.FromText("Oops"));
        await using var stream = CreateStream("Oops");
        var asyncEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in builder.FromStreamAsync(stream, ct).WithCancellation(ct))
            {
            }
        });
        Assert.Equal(syncEx.Message, asyncEx.Message);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FromText_And_FromStreamAsync_FixedLengthSkipRowsWithHeaderName_Agree()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PartialHeaderRecord>()
            .WithRecordLength(4)
            .SkipRows(1)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var syncValid = builder.FromText("PREANameData").Records;
        Assert.Single(syncValid);
        Assert.Equal("Data", syncValid[0].Name);

        await using (var validStream = CreateStream("PREANameData"))
        {
            var asyncValid = new List<PartialHeaderRecord>();
            await foreach (var item in builder.FromStreamAsync(validStream, ct).WithCancellation(ct))
            {
                asyncValid.Add(item);
            }

            Assert.Single(asyncValid);
            Assert.Equal("Data", asyncValid[0].Name);
        }

        var syncEx = Assert.Throws<InvalidOperationException>(() => builder.FromText("P\nName  Data"));
        await using var invalidStream = CreateStream("P\nName  Data");
        var asyncEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in builder.FromStreamAsync(invalidStream, ct).WithCancellation(ct))
            {
            }
        });
        Assert.Equal(syncEx.Message, asyncEx.Message);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_WhenStreamCancelsTokenDuringRead_ThrowsAndPreservesRowForRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = new CancelAfterFirstReadStream("JOHN\n"u8.ToArray(), cancelCts);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, leaveOpen: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.MoveNextAsync(cancelCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("JOHN", new string(reader.Current.RawRecord));
        Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_CapLengthRecordStagedLfLookaheadCanceled_RetryReadsBothRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = new CancelDuringSecondChunkReadStream(
            "ABCD"u8.ToArray(),
            "\nWXYZ"u8.ToArray(),
            cancelCts);
        await using var reader = new FixedWidthAsyncStreamReader(
            stream,
            FixedWidthReadOptions.Default,
            Encoding.UTF8,
            leaveOpen: true,
            initialBufferSize: 4,
            maxBufferSize: 4);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.MoveNextAsync(cancelCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("ABCD", new string(reader.Current.RawRecord));
        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("WXYZ", new string(reader.Current.RawRecord));
        Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task SkipInitialFixedLengthRows_CanceledDuringSkip_RetryPreservesSourceLineNumbers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = new CancelAfterFirstReadStream("A\nBCDE"u8.ToArray(), cancelCts);
        var options = new FixedWidthReadOptions
        {
            RecordLength = 3,
            SkipRows = 1,
            TrackSourceLineNumbers = true
        };
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.MoveNextAsync(cancelCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        Assert.True(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("CDE", new string(reader.Current.RawRecord));
        Assert.Equal(2, reader.Current.SourceLineNumber);
        Assert.False(await reader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task ReadHeaderRowTextAsync_FixedLengthDecoderFallbackCancelsToken_ThrowsCancellationNotHeaderMismatch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var encoding = (Encoding)Encoding.ASCII.Clone();
        encoding.DecoderFallback = new CancelingDecoderFallback(cancelCts);

        var builder = FixedWidth.Read<PartialHeaderRecord>()
            .WithEncoding(encoding)
            .WithRecordLength(4)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        await using var stream = new MemoryStream([0xFF, (byte)'a', (byte)'m', (byte)'e', (byte)'J', (byte)'O', (byte)'H', (byte)'N']);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in builder.FromStreamAsync(stream, cancelCts.Token).WithCancellation(cancelCts.Token))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task DisposeAsync_WhileReadSuspended_DefersByteBufferReturnUntilReadCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stream = new GatedFirstReadStream(ct);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream);

        ValueTask<bool> pendingMove = reader.MoveNextAsync(ct);
        Memory<byte> inFlightDest = await stream.EnteredFirstRead.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(inFlightDest, out var segment));
        byte[] rentedByteBuffer = segment.Array!;

        await reader.DisposeAsync();

        var probedBuffers = new List<byte[]>();
        try
        {
            for (int i = 0; i < 32; i++)
            {
                byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(rentedByteBuffer.Length);
                probedBuffers.Add(rented);
                Assert.NotSame(rentedByteBuffer, rented);
            }
        }
        finally
        {
            foreach (var b in probedBuffers)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(b, clearArray: false);
            }
        }

        Encoding.UTF8.GetBytes("ALICE", inFlightDest.Span);
        stream.ReleaseFirstRead(5);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await pendingMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task DisposeAsync_WhileDecoderActive_DefersCharAndByteBufferReturnUntilDecodeFinishes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var encoding = new GatedFirstDecodeEncoding(ct);
        await using var stream = CreateStream("ALICE\nBOB\n", Encoding.UTF8);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options: null, encoding: encoding);

        Task<bool> pendingMoveTask = Task.Run(() => reader.MoveNextAsync(ct).AsTask(), ct);
        (char[] inFlightCharBuffer, byte[] inFlightByteBuffer) = await encoding.EnteredDecode.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await reader.DisposeAsync();

        var probedChars = new List<char[]>();
        var probedBytes = new List<byte[]>();
        try
        {
            for (int i = 0; i < 32; i++)
            {
                char[] c = System.Buffers.ArrayPool<char>.Shared.Rent(inFlightCharBuffer.Length);
                probedChars.Add(c);
                Assert.NotSame(inFlightCharBuffer, c);

                byte[] b = System.Buffers.ArrayPool<byte>.Shared.Rent(inFlightByteBuffer.Length);
                probedBytes.Add(b);
                Assert.NotSame(inFlightByteBuffer, b);
            }
        }
        finally
        {
            foreach (var c in probedChars)
                System.Buffers.ArrayPool<char>.Shared.Return(c, clearArray: false);
            foreach (var b in probedBytes)
                System.Buffers.ArrayPool<byte>.Shared.Return(b, clearArray: false);
        }

        encoding.ReleaseDecode();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await pendingMoveTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    private sealed class GatedFirstDecodeEncoding(CancellationToken testCt) : Encoding, IDisposable
    {
        private readonly CancellationToken testCt = testCt;
        private readonly TaskCompletionSource<(char[] CharBuf, byte[] ByteBuf)> entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new(initialState: false);
        private int decodeCalls;

        public Task<(char[] CharBuf, byte[] ByteBuf)> EnteredDecode => entered.Task;
        public void ReleaseDecode() => release.Set();
        public void Dispose() => release.Dispose();

        public override int GetByteCount(char[] chars, int index, int count) => UTF8.GetByteCount(chars, index, count);
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
            => UTF8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
        public override int GetCharCount(byte[] bytes, int index, int count) => UTF8.GetCharCount(bytes, index, count);
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            => UTF8.GetChars(bytes, byteIndex, byteCount, chars, charIndex);
        public override int GetMaxByteCount(int charCount) => UTF8.GetMaxByteCount(charCount);
        public override int GetMaxCharCount(int byteCount) => UTF8.GetMaxCharCount(byteCount);
        public override Decoder GetDecoder() => new GatedDecoder(this);

        private sealed class GatedDecoder(GatedFirstDecodeEncoding owner) : Decoder
        {
            private readonly Decoder inner = UTF8.GetDecoder();

            public override int GetCharCount(byte[] bytes, int index, int count)
                => inner.GetCharCount(bytes, index, count);

            public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
                => GetChars(bytes, byteIndex, byteCount, chars, charIndex, flush: false);

            public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, bool flush)
            {
                if (Interlocked.Increment(ref owner.decodeCalls) == 1)
                {
                    owner.entered.TrySetResult((chars, bytes));
                    owner.release.Wait(TimeSpan.FromSeconds(5), owner.testCt);
                }

                return inner.GetChars(bytes, byteIndex, byteCount, chars, charIndex, flush);
            }
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task HeaderWithSkipEmptyLines_LeadingBlankLine_AgreesAcrossSyncStreamAndPipe()
    {
        var ct = TestContext.Current.CancellationToken;
        // When HasHeaderRow = true and SkipEmptyLines = true, the first physical line ("\n") IS the header;
        // subsequent nonempty rows ("AA", "BB") must both be yielded as data records across all readers.
        const string blankHeaderPayload = "\nAA\nBB\n";
        var options = new FixedWidthReadOptions { HasHeaderRow = true, SkipEmptyLines = true };

        var textRecords = new List<string>();
        foreach (var row in FixedWidth.ReadFromText(blankHeaderPayload, options))
        {
            textRecords.Add(row.RawRecord.ToString());
        }

        Assert.Equal(["AA", "BB"], textRecords);

        var spanRecords = new List<string>();
        foreach (var row in FixedWidth.ReadFromUtf8ByteSpan(Encoding.UTF8.GetBytes(blankHeaderPayload), options))
        {
            spanRecords.Add(Encoding.UTF8.GetString(row.RawRecord));
        }

        Assert.Equal(["AA", "BB"], spanRecords);

        await using var blankStream = CreateStream(blankHeaderPayload);
        await using var asyncStreamReader = FixedWidth.CreateAsyncStreamReader(blankStream, options);
        var asyncStreamRecords = new List<string>();
        while (await asyncStreamReader.MoveNextAsync(ct))
        {
            asyncStreamRecords.Add(asyncStreamReader.Current.RawRecord.ToString());
        }

        Assert.Equal(["AA", "BB"], asyncStreamRecords);

        var blankPipe = new System.IO.Pipelines.Pipe();
        await blankPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(blankHeaderPayload), ct);
        await blankPipe.Writer.CompleteAsync();
        var pipeRecords = new List<string>();
        await foreach (var row in FixedWidth.ReadFromPipeReaderAsync(blankPipe.Reader, options, ct).WithCancellation(ct))
        {
            pipeRecords.Add(row.ToDecodedString());
        }

        Assert.Equal(["AA", "BB"], pipeRecords);

        // Named-header extraction and validation must match across sync, stream, and pipe when line 1 is blank.
        var headerValidatedBuilder = FixedWidth.Read<PartialHeaderRecord>()
            .WithHeader()
            .SkipEmptyLines()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        Assert.Throws<InvalidOperationException>(() => headerValidatedBuilder.FromText("\nName\nJOHN\n"));
        await using var mismatchStream = CreateStream("\nName\nJOHN\n");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in headerValidatedBuilder.FromStreamAsync(mismatchStream, ct).WithCancellation(ct))
            {
            }
        });

        var mismatchPipe = new System.IO.Pipelines.Pipe();
        await mismatchPipe.Writer.WriteAsync("\nName\nJOHN\n"u8.ToArray(), ct);
        await mismatchPipe.Writer.CompleteAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in headerValidatedBuilder.FromPipeReaderAsync(mismatchPipe.Reader, ct).WithCancellation(ct))
            {
            }
        });

        // Blank lines AFTER a valid header row continue to be skipped cleanly.
        const string postHeaderBlankPayload = "Name\n\nJOHN\n";
        Assert.Equal("JOHN", Assert.Single(headerValidatedBuilder.FromText(postHeaderBlankPayload).Records).Name);
        await using var validStream = CreateStream(postHeaderBlankPayload);
        var validAsync = new List<PartialHeaderRecord>();
        await foreach (var item in headerValidatedBuilder.FromStreamAsync(validStream, ct).WithCancellation(ct))
        {
            validAsync.Add(item);
        }

        Assert.Equal("JOHN", Assert.Single(validAsync).Name);

        var validPipe = new System.IO.Pipelines.Pipe();
        await validPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(postHeaderBlankPayload), ct);
        await validPipe.Writer.CompleteAsync();
        var validPipeRecords = new List<PartialHeaderRecord>();
        await foreach (var item in headerValidatedBuilder.FromPipeReaderAsync(validPipe.Reader, ct).WithCancellation(ct))
        {
            validPipeRecords.Add(item);
        }

        Assert.Equal("JOHN", Assert.Single(validPipeRecords).Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FromStreamAsync_ProgressReportCancelsToken_StopsBeforeYieldingRecord()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = new SyncCancelProgress(cts);
        var builder = FixedWidth.Read<PartialHeaderRecord>()
            .WithProgress(progress, intervalRows: 1)
            .Map(x => x.Name, f => f.Start(0).Length(4));

        await using var stream = CreateStream("JOHN\nJANE\n");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in builder.FromStreamAsync(stream, cts.Token).WithCancellation(cts.Token))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task CreateAsyncStreamReader_Utf8MaxCharBoundExceedsRemainingSpaceButDecodedFits_DoesNotGrowBuffer()
    {
        var ct = TestContext.Current.CancellationToken;
        // UTF8.GetMaxCharCount(4096) == 4097; after 4096 ASCII bytes into an 8192-char pooled buffer,
        // 4095 'a' + '\n' (4096 decoded chars) fits in the 4096 remaining chars and must not double to 16384.
        byte[] chunk1 = new byte[4096];
        Array.Fill(chunk1, (byte)'a');
        byte[] chunk2 = new byte[4096];
        Array.Fill(chunk2, (byte)'a');
        chunk2[^1] = (byte)'\n';

        using var stream = new TwoChunkStream(chunk1, chunk2);
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, bufferSize: 4096);

        var bufferField = typeof(FixedWidthAsyncStreamReader).GetField(
            "buffer",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(bufferField);
        int initialAllocatedLength = ((char[])bufferField!.GetValue(reader)!).Length;
        Assert.Equal(8192, initialAllocatedLength);

        Assert.True(await reader.MoveNextAsync(ct));
        Assert.Equal(8191, reader.Current.Length);
        Assert.Equal(initialAllocatedLength, ((char[])bufferField.GetValue(reader)!).Length);
        Assert.False(await reader.MoveNextAsync(ct));
    }

    private sealed class SyncCancelProgress(CancellationTokenSource cts) : IProgress<HeroParser.FixedWidths.Records.FixedWidthProgress>
    {
        public void Report(HeroParser.FixedWidths.Records.FixedWidthProgress value) => cts.Cancel();
    }

    private sealed class GatedFirstReadStream(CancellationToken testCt) : Stream
    {
        private readonly TaskCompletionSource<Memory<byte>> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        public Task<Memory<byte>> EnteredFirstRead => entered.Task;
        public void ReleaseFirstRead(int bytesRead) => release.TrySetResult(bytesRead);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult(buffer);
                return await release.Task.WaitAsync(TimeSpan.FromSeconds(5), testCt).ConfigureAwait(false);
            }

            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PartialHeaderRecord
    {
        public string? Name { get; set; }
    }

    private sealed class CancelOnThirdStageStream(
        byte[] chunk1,
        byte[] chunk2,
        byte[] chunk3,
        CancellationTokenSource cancelCts) : Stream
    {
        private int stage;
        private int stageOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (true)
            {
                if (stage > 2)
                {
                    return 0;
                }

                if (stage == 2)
                {
                    cancelCts.Cancel();
                    cancelCts.Token.ThrowIfCancellationRequested();
                }

                byte[] source = stage switch
                {
                    0 => chunk1,
                    1 => chunk2,
                    _ => chunk3
                };

                if (stageOffset >= source.Length)
                {
                    stage++;
                    stageOffset = 0;
                    continue;
                }

                int toCopy = Math.Min(buffer.Length, source.Length - stageOffset);
                source.AsSpan(stageOffset, toCopy).CopyTo(buffer);
                stageOffset += toCopy;
                return toCopy;
            }
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stage == 2 && cancellationToken == cancelCts.Token)
            {
                cancelCts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (stage == 2)
            {
                byte[] source = chunk3;
                int toCopy = Math.Min(buffer.Length, source.Length - stageOffset);
                if (toCopy == 0)
                {
                    stage = 3;
                    return ValueTask.FromResult(0);
                }

                source.AsSpan(stageOffset, toCopy).CopyTo(buffer.Span);
                stageOffset += toCopy;
                if (stageOffset >= source.Length)
                {
                    stage = 3;
                }

                return ValueTask.FromResult(toCopy);
            }

            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_CanceledAfterSkippedCommentChunk_DoesNotReadAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = new CancelAfterFirstReadStream("#comment\n"u8.ToArray(), cts);
        var options = new FixedWidthReadOptions { CommentCharacter = '#' };
        await using var reader = FixedWidth.CreateAsyncStreamReader(stream, options);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.MoveNextAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        Assert.Equal(1, stream.ReadCalls);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task MoveNextAsync_FixedLength_MaxRecordCountWithTrailingPartial_ThrowsTooManyRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new FixedWidthReadOptions { RecordLength = 2, MaxRecordCount = 1 };

        await using (var partialStream = CreateStream("ABC"))
        await using (var partialReader = FixedWidth.CreateAsyncStreamReader(partialStream, options))
        {
            Assert.True(await partialReader.MoveNextAsync(ct));
            Assert.Equal("AB", new string(partialReader.Current.RawRecord));

            var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
                await partialReader.MoveNextAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
        }

        await using var exactStream = CreateStream("AB");
        await using var exactReader = FixedWidth.CreateAsyncStreamReader(exactStream, options);
        Assert.True(await exactReader.MoveNextAsync(ct));
        Assert.False(await exactReader.MoveNextAsync(ct));
    }

    private sealed class CancelAfterFirstReadStream(byte[] firstChunk, CancellationTokenSource cts) : Stream
    {
        public int ReadCalls { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++ReadCalls == 1)
            {
                firstChunk.CopyTo(buffer.Span);
                cts.Cancel();
                return ValueTask.FromResult(firstChunk.Length);
            }

            return ValueTask.FromResult(0);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TwoChunkStream(byte[] firstChunk, byte[] secondChunk) : Stream
    {
        private int stage;
        private int stageOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (true)
            {
                byte[] source = stage switch
                {
                    0 => firstChunk,
                    1 => secondChunk,
                    _ => []
                };
                if (stage > 1)
                {
                    return 0;
                }

                if (stageOffset >= source.Length)
                {
                    stage++;
                    stageOffset = 0;
                    continue;
                }

                int toCopy = Math.Min(buffer.Length, source.Length - stageOffset);
                source.AsSpan(stageOffset, toCopy).CopyTo(buffer);
                stageOffset += toCopy;
                return toCopy;
            }
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancelDuringSecondChunkReadStream(
        byte[] firstChunk,
        byte[] secondChunk,
        CancellationTokenSource cts) : Stream
    {
        private int stage;
        private int stageOffset;
        private bool canceled;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stage > 1)
            {
                return ValueTask.FromResult(0);
            }

            byte[] source = stage == 0 ? firstChunk : secondChunk;
            int toCopy = Math.Min(buffer.Length, source.Length - stageOffset);
            source.AsSpan(stageOffset, toCopy).CopyTo(buffer.Span);
            stageOffset += toCopy;
            if (stage == 1 && !canceled)
            {
                canceled = true;
                cts.Cancel();
            }

            if (stageOffset >= source.Length)
            {
                stage++;
                stageOffset = 0;
            }

            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancelingDecoderFallback(CancellationTokenSource cts) : DecoderFallback
    {
        public override int MaxCharCount => 1;

        public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer(cts);

        private sealed class Buffer(CancellationTokenSource cts) : DecoderFallbackBuffer
        {
            private bool hasChar;

            public override int Remaining => hasChar ? 1 : 0;

            public override bool Fallback(byte[] bytesUnknown, int index)
            {
                cts.Cancel();
                hasChar = true;
                return true;
            }

            public override char GetNextChar()
            {
                if (!hasChar)
                {
                    return '\0';
                }

                hasChar = false;
                return '?';
            }

            public override bool MovePrevious()
            {
                if (hasChar)
                {
                    return false;
                }

                hasChar = true;
                return true;
            }

            public override void Reset() => hasChar = false;
        }
    }

    private static MemoryStream CreateStream(string content, Encoding? encoding = null)
    {
        encoding ??= Encoding.UTF8;
        return new MemoryStream(encoding.GetBytes(content));
    }

    private static string GenerateLargeData(int recordCount)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < recordCount; i++)
        {
            sb.AppendLine($"RECORD{i:D5}          ");
        }
        return sb.ToString();
    }
}

