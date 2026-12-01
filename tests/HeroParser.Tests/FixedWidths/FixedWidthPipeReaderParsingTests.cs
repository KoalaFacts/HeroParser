using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using HeroParser.FixedWidths;
using Xunit;

namespace HeroParser.Tests.FixedWidths;

/// <summary>
/// Parsing, header validation, padding, and encoding tests for fixed-width <see cref="PipeReader"/> readers.
/// </summary>
public class FixedWidthPipeReaderParsingTests
{
    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_ValidatesHeaderNamesLikeSyncAndStream()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixedBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithRecordLength(4)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var syncEx = Assert.Throws<InvalidOperationException>(() => fixedBuilder.FromText("OopsJOHN"));
        var badPipe = new Pipe();
        await badPipe.Writer.WriteAsync("OopsJOHN"u8.ToArray(), ct);
        await badPipe.Writer.CompleteAsync();
        var pipeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in fixedBuilder.FromPipeReaderAsync(badPipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
        Assert.Equal(syncEx.Message, pipeEx.Message);

        var goodPipe = new Pipe();
        await goodPipe.Writer.WriteAsync("NameJOHN"u8.ToArray(), ct);
        await goodPipe.Writer.CompleteAsync();
        var goodRecords = new List<PipeHeaderRecord>();
        await foreach (var item in fixedBuilder.FromPipeReaderAsync(goodPipe.Reader, ct).WithCancellation(ct))
        {
            goodRecords.Add(item);
        }

        var singleFixed = Assert.Single(goodRecords);
        Assert.Equal("JOHN", singleFixed.Name);

        var blankLineBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .SkipEmptyLines()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var blankPipe = new Pipe();
        await blankPipe.Writer.WriteAsync("Name\n\nJOHN\n"u8.ToArray(), ct);
        await blankPipe.Writer.CompleteAsync();
        var blankRecords = new List<PipeHeaderRecord>();
        await foreach (var item in blankLineBuilder.FromPipeReaderAsync(blankPipe.Reader, ct).WithCancellation(ct))
        {
            blankRecords.Add(item);
        }

        var singleBlank = Assert.Single(blankRecords);
        Assert.Equal("JOHN", singleBlank.Name);

        var blankHeaderPayload = "\nName\nJOHN\n";
        var blankHeaderTextEx = Assert.Throws<InvalidOperationException>(() => blankLineBuilder.FromText(blankHeaderPayload));

        await using (var blankHeaderStream = new MemoryStream(Encoding.UTF8.GetBytes(blankHeaderPayload), writable: false))
        {
            var blankHeaderStreamEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in blankLineBuilder.FromStreamAsync(blankHeaderStream, ct).WithCancellation(ct))
                {
                }
            });
            Assert.Equal(blankHeaderTextEx.Message, blankHeaderStreamEx.Message);
        }

        var blankHeaderPipe = new Pipe();
        await blankHeaderPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(blankHeaderPayload), ct);
        await blankHeaderPipe.Writer.CompleteAsync();
        var blankHeaderPipeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in blankLineBuilder.FromPipeReaderAsync(blankHeaderPipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
        Assert.Equal(blankHeaderTextEx.Message, blankHeaderPipeEx.Message);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_FixedLengthMaxRecordCountWithTrailingPartial_ThrowsTooManyRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("ABC"u8.ToArray(), ct);
        await pipe.Writer.CompleteAsync();

        var options = new FixedWidthReadOptions { RecordLength = 2, MaxRecordCount = 1 };
        await using var enumerator = FixedWidth.ReadFromPipeReaderAsync(pipe.Reader, options, ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("AB", Encoding.UTF8.GetString(enumerator.Current.RawRecord));

        var ex = await Assert.ThrowsAsync<FixedWidthException>(async () =>
            await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(FixedWidthErrorCode.TooManyRecords, ex.ErrorCode);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_Utf8HeaderValidationUsesByteOffsets()
    {
        var ct = TestContext.Current.CancellationToken;
        var utf8Builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .Map(x => x.Name, f => f.Start(2).Length(4).WithHeaderName("Name"));

        var validPipe = new Pipe();
        await validPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éName\néJOHN\n"), ct);
        await validPipe.Writer.CompleteAsync();
        var records = new List<PipeHeaderRecord>();
        await foreach (var item in utf8Builder.FromPipeReaderAsync(validPipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("JOHN", single.Name);

        var badPipe = new Pipe();
        await badPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éOops\néJOHN\n"), ct);
        await badPipe.Writer.CompleteAsync();
        var badEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in utf8Builder.FromPipeReaderAsync(badPipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
        Assert.Contains("expected 'Name' but found 'Oops'", badEx.Message, StringComparison.Ordinal);

        var latin1Builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Latin1)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(1).Length(4).WithHeaderName("Name"));

        var latin1Pipe = new Pipe();
        await latin1Pipe.Writer.WriteAsync(Encoding.Latin1.GetBytes("éName\néJOHN\n"), ct);
        await latin1Pipe.Writer.CompleteAsync();
        var latin1Records = new List<PipeHeaderRecord>();
        await foreach (var item in latin1Builder.FromPipeReaderAsync(latin1Pipe.Reader, ct).WithCancellation(ct))
        {
            latin1Records.Add(item);
        }

        var singleLatin1 = Assert.Single(latin1Records);
        Assert.Equal("JOHN", singleLatin1.Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_HeaderValidationHonorsCenterNoneAndMaxLength()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<MultiFieldHeaderRecord>()
            .WithHeader()
            .AllowShortRows()
            .Map(x => x.CenterField, f => f.Start(0).Length(6).Alignment(FieldAlignment.Center).WithHeaderName("Name"))
            .Map(x => x.NoneField, f => f.Start(6).Length(6).Alignment(FieldAlignment.None).WithHeaderName("Code  "))
            .Map(x => x.TailField, f => f.Start(12).Length(int.MaxValue - 12).WithHeaderName("Tail"));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(" Name Code  Tail\n JOHN A1    X\n"u8.ToArray(), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<MultiFieldHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("JOHN", single.CenterField);
        Assert.Equal("A1    ", single.NoneField);
        Assert.Equal("X", single.TailField);

        var rangeOverflowBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .AllowShortRows()
            .Map(x => x.Name, f => f.Start(1).Length(int.MaxValue).WithHeaderName("Name"));

        var rangePipe = new Pipe();
        await rangePipe.Writer.WriteAsync(" Name\n JOHN\n"u8.ToArray(), ct);
        await rangePipe.Writer.CompleteAsync();
        await Assert.ThrowsAsync<FixedWidthException>(async () =>
        {
            await foreach (var _ in rangeOverflowBuilder.FromPipeReaderAsync(rangePipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_NamedHeaderOnEmptyOrSkippedEofPipe_DoesNotReadAfterEof()
    {
        var ct = TestContext.Current.CancellationToken;
        var emptyBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var emptyPipe = new SingleEofPipeReader([]);
        var emptyRecords = new List<PipeHeaderRecord>();
        await foreach (var item in emptyBuilder.FromPipeReaderAsync(emptyPipe, ct).WithCancellation(ct))
        {
            emptyRecords.Add(item);
        }

        Assert.Empty(emptyRecords);
        Assert.Equal(1, emptyPipe.ReadCalls);

        var skipBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .SkipRows(1)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var skippedPipe = new SingleEofPipeReader("SKIP\n"u8.ToArray());
        var skippedRecords = new List<PipeHeaderRecord>();
        await foreach (var item in skipBuilder.FromPipeReaderAsync(skippedPipe, ct).WithCancellation(ct))
        {
            skippedRecords.Add(item);
        }

        Assert.Empty(skippedRecords);
        Assert.Equal(1, skippedPipe.ReadCalls);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_Utf16LeAndUtf16Be_PreserveLineEndingsAndHeaders()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithEncoding(encoding)
                .WithHeader()
                .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(encoding.GetBytes("Name\r\nJohn\r\n"), ct);
            await pipe.Writer.CompleteAsync();

            var records = new List<PipeHeaderRecord>();
            await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
                records.Add(item);
            }

            var single = Assert.Single(records);
            Assert.Equal("John", single.Name);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_TypedBuilder_Utf8MultibytePadChar_TrimsHeaderAndDataConsistently()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(3).PadChar('é').WithHeaderName("A"));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("Aé\nBé\n"), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("B", single.Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_Utf16Fallback_CompletesPipeAsyncEvenWithCachedLeaveOpenStreamAndBackpressure()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
        ValueTask<FlushResult> pausedFlush = pipe.Writer.WriteAsync(new byte[32], ct);
        Assert.False(pausedFlush.IsCompleted);

        // Cache the internal leaveOpen adapter first to ensure fallback does not rely on adapter disposal to complete the pipe.
        using Stream cachedStream = pipe.Reader.AsStream(leaveOpen: true);

        using var preCanceledCts = new CancellationTokenSource();
        await preCanceledCts.CancelAsync();

        try
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithEncoding(Encoding.Unicode)
                .WithHeader()
                .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, preCanceledCts.Token))
                {
                }
            });

            FlushResult flushResult = await pausedFlush.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(flushResult.IsCanceled);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }

        var trackingPipe = new TrackingAsyncCompletePipeReader(Encoding.Unicode.GetBytes("JOHN\r\n"));
        var trackingBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Unicode)
            .Map(x => x.Name, f => f.Start(0).Length(4));
        var records = new List<PipeHeaderRecord>();
        await foreach (var item in trackingBuilder.FromPipeReaderAsync(trackingPipe, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("JOHN", single.Name);
        Assert.Equal(1, trackingPipe.CompleteAsyncCalls);
        Assert.Equal(0, trackingPipe.CompleteSyncCalls);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_Latin1NonAsciiCommentCharacter_SkipsCommentsLikeStream()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Latin1)
            .WithCommentCharacter('é')
            .Map(x => x.Name, f => f.Start(0).Length(4));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.Latin1.GetBytes("ébad\nGOOD\n"), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        var single = Assert.Single(records);
        Assert.Equal("GOOD", single.Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8Encoding_ThrowsDecoderFallbackExceptionOnInvalidDataByte()
    {
        var ct = TestContext.Current.CancellationToken;
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(strictUtf8)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(4).WithHeaderName("Name"));

        var pipe = new Pipe();
        byte[] payload = [(byte)'N', (byte)'a', (byte)'m', (byte)'e', (byte)'\n', 0xFF, (byte)'A', (byte)'B', (byte)'C', (byte)'\n'];
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8Encoding_ValidMultibytePreservesByteOffsetsAndHeaders()
    {
        var ct = TestContext.Current.CancellationToken;
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        var dataBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(strictUtf8)
            .Map(x => x.Name, f => f.Start(2).Length(2));

        var dataPipe = new Pipe();
        await dataPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éABX\n"), ct);
        await dataPipe.Writer.CompleteAsync();

        var dataRecords = new List<PipeHeaderRecord>();
        await foreach (var item in dataBuilder.FromPipeReaderAsync(dataPipe.Reader, ct).WithCancellation(ct))
        {
            dataRecords.Add(item);
        }

        Assert.Equal("AB", Assert.Single(dataRecords).Name);

        var headerBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(strictUtf8)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(2).Length(2).WithHeaderName("H1"));

        var headerPipe = new Pipe();
        await headerPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éH1X\néABX\n"), ct);
        await headerPipe.Writer.CompleteAsync();

        var headerRecords = new List<PipeHeaderRecord>();
        await foreach (var item in headerBuilder.FromPipeReaderAsync(headerPipe.Reader, ct).WithCancellation(ct))
        {
            headerRecords.Add(item);
        }

        Assert.Equal("AB", Assert.Single(headerRecords).Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8Encoding_InvalidUnmappedHeaderByteThrowsDecoderFallbackException()
    {
        var ct = TestContext.Current.CancellationToken;
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(strictUtf8)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(2).WithHeaderName("H1"));

        var pipe = new Pipe();
        byte[] payload = [(byte)'H', (byte)'1', 0xFF, (byte)'\n', (byte)'O', (byte)'K', (byte)'\n'];
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8Bom_MatchesFromStreamAsyncFallbackBehavior()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [0xEF, 0xBB, 0xBF, 0xFF, (byte)'\n'];

        var bomlessStrict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var bomlessBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(bomlessStrict)
            .Map(x => x.Name, f => f.Start(0).Length(1));

        await using var streamForBomless = new MemoryStream(payload);
        var streamRecords = new List<PipeHeaderRecord>();
        await foreach (var item in bomlessBuilder.FromStreamAsync(streamForBomless, ct).WithCancellation(ct))
        {
            streamRecords.Add(item);
        }

        var pipeForBomless = new Pipe();
        await pipeForBomless.Writer.WriteAsync(payload, ct);
        await pipeForBomless.Writer.CompleteAsync();
        var pipeRecords = new List<PipeHeaderRecord>();
        await foreach (var item in bomlessBuilder.FromPipeReaderAsync(pipeForBomless.Reader, ct).WithCancellation(ct))
        {
            pipeRecords.Add(item);
        }

        Assert.Equal("\uFFFD", Assert.Single(streamRecords).Name);
        Assert.Equal(Assert.Single(streamRecords).Name, Assert.Single(pipeRecords).Name);

        var bomStrict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        var bomStrictBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(bomStrict)
            .Map(x => x.Name, f => f.Start(0).Length(1));

        await using var streamForBomStrict = new MemoryStream(payload);
        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (var _ in bomStrictBuilder.FromStreamAsync(streamForBomStrict, ct).WithCancellation(ct))
            {
            }
        });

        var pipeForBomStrict = new Pipe();
        await pipeForBomStrict.Writer.WriteAsync(payload, ct);
        await pipeForBomStrict.Writer.CompleteAsync();
        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (var _ in bomStrictBuilder.FromPipeReaderAsync(pipeForBomStrict.Reader, ct).WithCancellation(ct))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_FixedLengthWithNonAsciiCommentAndMultibyteEncoding_PreservesByteFraming()
    {
        var ct = TestContext.Current.CancellationToken;
        var mbcsEncoding = new TwoByteNonAsciiTestEncoding();
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(mbcsEncoding)
            .WithRecordLength(4)
            .WithCommentCharacter('é')
            .Map(x => x.Name, f => f.Start(0).Length(3));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(mbcsEncoding.GetBytes("あABあCD"), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        Assert.Equal(["あAB", "あCD"], records.Select(r => r.Name).ToArray());
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_CustomReplacementFallbackUtf8_MatchesFromStreamAsyncAndPreservesByteOffsets()
    {
        var ct = TestContext.Current.CancellationToken;
        var bangUtf8 = Encoding.GetEncoding(
            Encoding.UTF8.CodePage,
            EncoderFallback.ReplacementFallback,
            new DecoderReplacementFallback("!"));

        byte[] malformedPayload = [0xFF, (byte)'A', (byte)'\n'];

        // 1. Source-generated [GenerateBinder] record honors DecoderReplacementFallback("!").
        var generatedBuilder = FixedWidth.Read<GeneratedPipeNameRecord>().WithEncoding(bangUtf8);
        await using var genStream = new MemoryStream(malformedPayload);
        var genStreamRecords = new List<GeneratedPipeNameRecord>();
        await foreach (var item in generatedBuilder.FromStreamAsync(genStream, ct).WithCancellation(ct))
        {
            genStreamRecords.Add(item);
        }

        var genPipe = new Pipe();
        await genPipe.Writer.WriteAsync(malformedPayload, ct);
        await genPipe.Writer.CompleteAsync();
        var genPipeRecords = new List<GeneratedPipeNameRecord>();
        await foreach (var item in generatedBuilder.FromPipeReaderAsync(genPipe.Reader, ct).WithCancellation(ct))
        {
            genPipeRecords.Add(item);
        }

        Assert.Equal("!A", Assert.Single(genStreamRecords).Name);
        Assert.Equal("!A", Assert.Single(genPipeRecords).Name);

        // 2. Fluent .Map(...) record also honors DecoderReplacementFallback("!").
        var fluentBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(bangUtf8)
            .Map(x => x.Name, f => f.Start(0).Length(2));

        await using var fluentStream = new MemoryStream(malformedPayload);
        var fluentStreamRecords = new List<PipeHeaderRecord>();
        await foreach (var item in fluentBuilder.FromStreamAsync(fluentStream, ct).WithCancellation(ct))
        {
            fluentStreamRecords.Add(item);
        }

        var fluentPipe = new Pipe();
        await fluentPipe.Writer.WriteAsync(malformedPayload, ct);
        await fluentPipe.Writer.CompleteAsync();
        var fluentPipeRecords = new List<PipeHeaderRecord>();
        await foreach (var item in fluentBuilder.FromPipeReaderAsync(fluentPipe.Reader, ct).WithCancellation(ct))
        {
            fluentPipeRecords.Add(item);
        }

        Assert.Equal("!A", Assert.Single(fluentStreamRecords).Name);
        Assert.Equal("!A", Assert.Single(fluentPipeRecords).Name);

        // 3. Valid multibyte UTF-8 with the same custom fallback preserves UTF-8 byte offsets.
        var offsetBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(bangUtf8)
            .Map(x => x.Name, f => f.Start(2).Length(2));
        var offsetPipe = new Pipe();
        await offsetPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éABX\n"), ct);
        await offsetPipe.Writer.CompleteAsync();
        var offsetRecords = new List<PipeHeaderRecord>();
        await foreach (var item in offsetBuilder.FromPipeReaderAsync(offsetPipe.Reader, ct).WithCancellation(ct))
        {
            offsetRecords.Add(item);
        }

        Assert.Equal("AB", Assert.Single(offsetRecords).Name);

        // 4. Malformed byte elsewhere in the row preserves UTF-8 byte offsets for valid fields in both fluent and generated bindings.
        byte[] mixedRowPayload = [0xC3, 0xA9, (byte)'A', (byte)'B', 0xFF, (byte)'\n'];

        var fluentMixedBuilder = FixedWidth.Read<MultiFieldMixedUtf8Record>()
            .WithEncoding(bangUtf8)
            .Map(x => x.ValidSlice, f => f.Start(2).Length(2))
            .Map(x => x.InvalidSlice, f => f.Start(4).Length(1));

        var fluentMixedPipe = new Pipe();
        await fluentMixedPipe.Writer.WriteAsync(mixedRowPayload, ct);
        await fluentMixedPipe.Writer.CompleteAsync();
        var fluentMixedRecords = new List<MultiFieldMixedUtf8Record>();
        await foreach (var item in fluentMixedBuilder.FromPipeReaderAsync(fluentMixedPipe.Reader, ct).WithCancellation(ct))
        {
            fluentMixedRecords.Add(item);
        }

        var singleFluentMixed = Assert.Single(fluentMixedRecords);
        Assert.Equal("AB", singleFluentMixed.ValidSlice);
        Assert.Equal("!", singleFluentMixed.InvalidSlice);

        var genMixedBuilder = FixedWidth.Read<GeneratedMixedUtf8Record>().WithEncoding(bangUtf8);
        var genMixedPipe = new Pipe();
        await genMixedPipe.Writer.WriteAsync(mixedRowPayload, ct);
        await genMixedPipe.Writer.CompleteAsync();
        var genMixedRecords = new List<GeneratedMixedUtf8Record>();
        await foreach (var item in genMixedBuilder.FromPipeReaderAsync(genMixedPipe.Reader, ct).WithCancellation(ct))
        {
            genMixedRecords.Add(item);
        }

        var singleGenMixed = Assert.Single(genMixedRecords);
        Assert.Equal("AB", singleGenMixed.ValidSlice);
        Assert.Equal("!", singleGenMixed.InvalidSlice);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_FixedLengthUtf16WithoutBom_PreservesByteFraming()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Unicode)
            .WithRecordLength(6)
            .Map(x => x.Name, f => f.Start(0).Length(3));

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.Unicode.GetBytes("ABCDEF"), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        Assert.Equal(["ABC", "DEF"], records.Select(r => r.Name).ToArray());
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_FixedLengthUtf16WithBom_StripsBomAndPreservesByteFraming()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(Encoding.Unicode)
            .WithRecordLength(6)
            .Map(x => x.Name, f => f.Start(0).Length(3));

        byte[] payload = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("ABCDEF")];
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(payload.AsMemory(0, 1), ct);
        await pipe.Writer.FlushAsync(ct);
        await pipe.Writer.WriteAsync(payload.AsMemory(1), ct);
        await pipe.Writer.CompleteAsync();

        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        Assert.Equal(["ABC", "DEF"], records.Select(r => r.Name).ToArray());
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_DecoderOnlyEncoding_RoutesToStreamAndCompletesPipe()
    {
        var ct = TestContext.Current.CancellationToken;
        var decoderOnly = new DecoderOnlyLatin1TestEncoding();
        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(decoderOnly)
            .Map(x => x.Name, f => f.Start(0).Length(2));

        var pipe = new TrackingAsyncCompletePipeReader("AB\n"u8.ToArray());
        var records = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe, ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        Assert.Equal("AB", Assert.Single(records).Name);
        Assert.Equal(1, pipe.CompleteAsyncCalls);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_MidMultibyteUtf8Slice_AppliesFallbackPerMappedField()
    {
        var ct = TestContext.Current.CancellationToken;
        var bangUtf8 = Encoding.GetEncoding(
            Encoding.UTF8.CodePage,
            EncoderFallback.ReplacementFallback,
            new DecoderReplacementFallback("!"));

        byte[] validMultibyteRow = [0xC3, 0xA9, (byte)'A', (byte)'\n'];

        var fluentBangBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(bangUtf8)
            .Map(x => x.Name, f => f.Start(0).Length(1));
        var fluentPipe = new Pipe();
        await fluentPipe.Writer.WriteAsync(validMultibyteRow, ct);
        await fluentPipe.Writer.CompleteAsync();
        var fluentRecords = new List<PipeHeaderRecord>();
        await foreach (var item in fluentBangBuilder.FromPipeReaderAsync(fluentPipe.Reader, ct).WithCancellation(ct))
        {
            fluentRecords.Add(item);
        }

        Assert.Equal("!", Assert.Single(fluentRecords).Name);

        var genBangBuilder = FixedWidth.Read<GeneratedSplitUtf8Record>().WithEncoding(bangUtf8);
        var genPipe = new Pipe();
        await genPipe.Writer.WriteAsync(validMultibyteRow, ct);
        await genPipe.Writer.CompleteAsync();
        var genRecords = new List<GeneratedSplitUtf8Record>();
        await foreach (var item in genBangBuilder.FromPipeReaderAsync(genPipe.Reader, ct).WithCancellation(ct))
        {
            genRecords.Add(item);
        }

        Assert.Equal("!", Assert.Single(genRecords).Name);

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var strictPipe = new Pipe();
        await strictPipe.Writer.WriteAsync(validMultibyteRow, ct);
        await strictPipe.Writer.CompleteAsync();
        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (var _ in FixedWidth.Read<GeneratedSplitUtf8Record>()
                .WithEncoding(strictUtf8)
                .FromPipeReaderAsync(strictPipe.Reader, ct)
                .WithCancellation(ct))
            {
            }
        });
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_SpaceReplacementFallback_TrimsDecodedPaddingAfterReplacement()
    {
        var ct = TestContext.Current.CancellationToken;
        var spaceFallbackUtf8 = Encoding.GetEncoding(
            Encoding.UTF8.CodePage,
            EncoderFallback.ReplacementFallback,
            new DecoderReplacementFallback(" "));

        byte[] payload = [(byte)'A', 0xFF, (byte)'\n'];

        var fluentBuilder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(spaceFallbackUtf8)
            .Map(x => x.Name, f => f.Start(0).Length(2));
        var fluentPipe = new Pipe();
        await fluentPipe.Writer.WriteAsync(payload, ct);
        await fluentPipe.Writer.CompleteAsync();
        var fluentRecords = new List<PipeHeaderRecord>();
        await foreach (var item in fluentBuilder.FromPipeReaderAsync(fluentPipe.Reader, ct).WithCancellation(ct))
        {
            fluentRecords.Add(item);
        }

        Assert.Equal("A", Assert.Single(fluentRecords).Name);

        var genBuilder = FixedWidth.Read<GeneratedPipeNameRecord>().WithEncoding(spaceFallbackUtf8);
        var genPipe = new Pipe();
        await genPipe.Writer.WriteAsync(payload, ct);
        await genPipe.Writer.CompleteAsync();
        var genRecords = new List<GeneratedPipeNameRecord>();
        await foreach (var item in genBuilder.FromPipeReaderAsync(genPipe.Reader, ct).WithCancellation(ct))
        {
            genRecords.Add(item);
        }

        Assert.Equal("A", Assert.Single(genRecords).Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8WithCustomNonUtf8Preamble_MatchesStreamBomBehavior()
    {
        var ct = TestContext.Current.CancellationToken;
        var customPreambleStrictUtf8 = new CustomPreambleStrictUtf8Encoding([0xAA, 0xBB]);
        byte[] bomMalformedPayload = [0xEF, 0xBB, 0xBF, 0xFF, (byte)'\n'];

        var builder = FixedWidth.Read<PipeHeaderRecord>()
            .WithEncoding(customPreambleStrictUtf8)
            .Map(x => x.Name, f => f.Start(0).Length(1));

        await using var stream = new MemoryStream(bomMalformedPayload);
        var streamRecords = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromStreamAsync(stream, ct).WithCancellation(ct))
        {
            streamRecords.Add(item);
        }

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(bomMalformedPayload, ct);
        await pipe.Writer.CompleteAsync();
        var pipeRecords = new List<PipeHeaderRecord>();
        await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
        {
            pipeRecords.Add(item);
        }

        Assert.Equal("\uFFFD", Assert.Single(streamRecords).Name);
        Assert.Equal("\uFFFD", Assert.Single(pipeRecords).Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_CustomUtf8PreambleWithNamedHeader_StripsPreambleBeforeHeaderValidation()
    {
        var ct = TestContext.Current.CancellationToken;

        await AssertCaseAsync("XX"u8.ToArray(), "XXID\nAB\n", "ID", "AB", ct);
        await AssertCaseAsync("MAGIC"u8.ToArray(), "MAGICName\nBill\n", "Name", "Bill", ct);

        static async Task AssertCaseAsync(
            byte[] preamble,
            string payloadText,
            string headerName,
            string expectedValue,
            CancellationToken token)
        {
            var encoding = new CustomPreambleStrictUtf8Encoding(preamble);
            byte[] payload = Encoding.UTF8.GetBytes(payloadText);

            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithEncoding(encoding)
                .WithHeader()
                .Map(x => x.Name, f => f.Start(0).Length(headerName.Length).WithHeaderName(headerName));

            var streamNames = new List<string?>();
            await using (var stream = new MemoryStream(payload, writable: false))
            {
                await foreach (var item in builder.FromStreamAsync(stream, token).WithCancellation(token))
                {
                    streamNames.Add(item.Name);
                }
            }

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, token);
            await pipe.Writer.CompleteAsync();

            var pipeNames = new List<string?>();
            await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, token).WithCancellation(token))
            {
                pipeNames.Add(item.Name);
            }

            Assert.Equal([expectedValue], streamNames);
            Assert.Equal(streamNames, pipeNames);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_DerivedUtf8EncodingWithBom_CachesEffectiveEncodingPerInput()
    {
        var ct = TestContext.Current.CancellationToken;
        var countingEncoding = new CountingPreambleUtf8Encoding();

        byte[] row = Encoding.UTF8.GetBytes("JOHN\n");
        var ms = new MemoryStream();
        await using (ms)
        {
            ms.Write([0xEF, 0xBB, 0xBF]);
            for (int i = 0; i < 100; i++)
            {
                ms.Write(row);
            }

            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithEncoding(countingEncoding)
                .Map(x => x.Name, f => f.Start(0).Length(4));

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(ms.ToArray(), ct);
            await pipe.Writer.CompleteAsync();

            int count = 0;
            await foreach (var item in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
                Assert.Equal("JOHN", item.Name);
                count++;
            }

            Assert.Equal(100, count);
            Assert.InRange(countingEncoding.GetPreambleCalls, 0, 1);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StaticDeserializeRecordsAsync_WithUtf16Bom_StripsPreamble()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] bom = Encoding.Unicode.GetPreamble();
        byte[] body = Encoding.Unicode.GetBytes("ABCD");
        byte[] payload = [.. bom, .. body];

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        var options = new FixedWidthReadOptions { RecordLength = 8 };
        var records = new List<GeneratedFourCharRecord>();
        await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
            pipe.Reader,
            options,
            Encoding.Unicode,
            cancellationToken: ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        Assert.Equal("ABCD", Assert.Single(records).Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_Latin1AndAsciiWithUtf8Bom_StripsBom()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] linePayload = [0xEF, 0xBB, 0xBF, .. "JOHN\n"u8];
        byte[] fixedPayload = [0xEF, 0xBB, 0xBF, .. "ABCD"u8];

        foreach (var encoding in new[] { Encoding.Latin1, Encoding.ASCII })
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithEncoding(encoding)
                .Map(x => x.Name, f => f.Start(0).Length(4));

            var linePipe = new Pipe();
            await linePipe.Writer.WriteAsync(linePayload, ct);
            await linePipe.Writer.CompleteAsync();

            var lineRecords = new List<PipeHeaderRecord>();
            await foreach (var item in builder.FromPipeReaderAsync(linePipe.Reader, ct).WithCancellation(ct))
            {
                lineRecords.Add(item);
            }

            Assert.Equal("JOHN", Assert.Single(lineRecords).Name);

            var fixedPipe = new Pipe();
            await fixedPipe.Writer.WriteAsync(fixedPayload, ct);
            await fixedPipe.Writer.CompleteAsync();

            var fixedRecords = new List<GeneratedFourCharRecord>();
            await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
                fixedPipe.Reader,
                new FixedWidthReadOptions { RecordLength = 4 },
                encoding,
                cancellationToken: ct).WithCancellation(ct))
            {
                fixedRecords.Add(item);
            }

            Assert.Equal("ABCD", Assert.Single(fixedRecords).Name);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8_ValidAsciiNumericFields_AvoidsPerFieldStringAllocations()
    {
        var ct = TestContext.Current.CancellationToken;
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        const int rowCount = 2_000;
        byte[] rowBytes = "0000100002\n"u8.ToArray();
        byte[] payload = new byte[rowBytes.Length * rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            rowBytes.CopyTo(payload, i * rowBytes.Length);
        }

        // Warm up both paths first.
        _ = await ReadAllTwoIntBytesAsync(Encoding.UTF8, rowBytes, 1, ct);
        _ = await ReadAllTwoIntBytesAsync(strictUtf8, rowBytes, 1, ct);

        long baselineBytes = await ReadAllTwoIntBytesAsync(Encoding.UTF8, payload, rowCount, ct);
        long strictBytes = await ReadAllTwoIntBytesAsync(strictUtf8, payload, rowCount, ct);

        // 4,000 per-field string allocations would add ~128+ KB; valid-UTF8 fast path should match default UTF-8.
        Assert.True(
            strictBytes <= baselineBytes + 16_384,
            $"Strict UTF-8 allocated {strictBytes} bytes vs baseline {baselineBytes} bytes across {rowCount} rows.");

        // Invalid UTF-8 bytes must still raise DecoderFallbackException.
        var badPipe = new Pipe();
        byte[] badPayload = [.. "00001"u8, 0xFF, .. "0002\n"u8];
        await badPipe.Writer.WriteAsync(badPayload, ct);
        await badPipe.Writer.CompleteAsync();

        await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
        {
            await foreach (var _ in FixedWidth.Read<GeneratedTwoIntRecord>()
                .WithEncoding(strictUtf8)
                .FromPipeReaderAsync(badPipe.Reader, ct)
                .WithCancellation(ct))
            {
            }
        });

        static async Task<long> ReadAllTwoIntBytesAsync(Encoding enc, byte[] data, int expectedRows, CancellationToken token)
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(data, token);
            await pipe.Writer.CompleteAsync();

            var builder = FixedWidth.Read<GeneratedTwoIntRecord>().WithEncoding(enc);
            int count = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            await foreach (var record in builder.FromPipeReaderAsync(pipe.Reader, token).WithCancellation(token))
            {
                if (record.First != 1 || record.Second != 2)
                {
                    throw new InvalidOperationException("Unexpected parsed values.");
                }

                count++;
            }

            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(expectedRows, count);
            return after - before;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_LongFragmentedCustomPreamble_CompletesLinearly()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] preamble = new byte[16 * 1024];
        Array.Fill(preamble, (byte)'P');
        var customEncoding = new LongPreambleNonUtf8Encoding(preamble);

        byte[] body = customEncoding.GetBytes("ABCD");
        byte[] payload = [.. preamble, .. body];
        var fragmentedPipe = new FragmentedSingleBytePipeReader(payload);

        var options = new FixedWidthReadOptions { RecordLength = 4 };
        var records = new List<GeneratedFourCharRecord>();
        await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
            fragmentedPipe,
            options,
            customEncoding,
            cancellationToken: ct).WithCancellation(ct))
        {
            records.Add(item);
        }

        Assert.Equal("ABCD", Assert.Single(records).Name);
        Assert.Equal(payload.Length, fragmentedPipe.ReadCalls);

        // Also verify a genuinely multi-segment ReadOnlySequenceSegment chain delivering 1 byte per refill completes linearly.
        var multiSegmentPipe = new MultiSegmentFragmentedPipeReader(payload);
        var multiRecords = new List<GeneratedFourCharRecord>();
        await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
            multiSegmentPipe,
            options,
            customEncoding,
            cancellationToken: ct).WithCancellation(ct))
        {
            multiRecords.Add(item);
        }

        Assert.Equal("ABCD", Assert.Single(multiRecords).Name);
        Assert.Equal(payload.Length, multiSegmentPipe.ReadCalls);

        // Verify segment traversal itself is O(N) rather than rescanning prior segments on each 1-byte refill.
        var directPipe = new MultiSegmentFragmentedPipeReader(payload);
        await using var directSeq = new FixedWidthPipeSequenceReader(directPipe, options, customEncoding);
        Assert.True(await directSeq.MoveNextAsync(ct));
        Assert.Equal("ABCD", Encoding.ASCII.GetString(directSeq.Current.ToOwnedRow().RawRecord));
        Assert.False(await directSeq.MoveNextAsync(ct));
        Assert.InRange(directSeq.NonUtf8BomSegmentsVisited, 1, payload.Length * 4L);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_Latin1WithUtf8BomAndMultibyteHeader_MatchesStreamCharOffsets()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("éName\néJOHN!\n")];

        var matchingBuilder = FixedWidth.Read<GeneratedFourCharRecord>()
            .WithEncoding(Encoding.Latin1)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(1).Length(4).WithHeaderName("Name"));

        var streamRows = new List<string?>();
        await using (var ms = new MemoryStream(payload, writable: false))
        {
            await foreach (var item in matchingBuilder.FromStreamAsync(ms, ct).WithCancellation(ct))
            {
                streamRows.Add(item.Name);
            }
        }

        var pipeRows = new List<string?>();
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct);
            await pipe.Writer.CompleteAsync();

            await foreach (var item in matchingBuilder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
                pipeRows.Add(item.Name);
            }
        }

        Assert.Equal(["JOHN"], streamRows);
        Assert.Equal(streamRows, pipeRows);

        var mismatchedBuilder = FixedWidth.Read<GeneratedFourCharRecord>()
            .WithEncoding(Encoding.Latin1)
            .WithHeader()
            .Map(x => x.Name, f => f.Start(2).Length(4).WithHeaderName("Name"));

        await using (var mismatchStream = new MemoryStream(payload, writable: false))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in mismatchedBuilder.FromStreamAsync(mismatchStream, ct).WithCancellation(ct))
                {
                }
            });
        }

        {
            var mismatchPipe = new Pipe();
            await mismatchPipe.Writer.WriteAsync(payload, ct);
            await mismatchPipe.Writer.CompleteAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in mismatchedBuilder.FromPipeReaderAsync(mismatchPipe.Reader, ct).WithCancellation(ct))
                {
                }
            });
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_Utf16AndCustomPreambleWithUtf8Bom_StripsUtf8BomAndDecodesUtf8()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [0xEF, 0xBB, 0xBF, .. "ABCD"u8];
        var options = new FixedWidthReadOptions { RecordLength = 4 };

        var streamRecords = new List<string?>();
        await using (var ms = new MemoryStream(payload, writable: false))
        {
            await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
                ms,
                options,
                Encoding.Unicode,
                cancellationToken: ct).WithCancellation(ct))
            {
                streamRecords.Add(item.Name);
            }
        }

        var unicodePipeRecords = new List<string?>();
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct);
            await pipe.Writer.CompleteAsync();

            await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
                pipe.Reader,
                options,
                Encoding.Unicode,
                cancellationToken: ct).WithCancellation(ct))
            {
                unicodePipeRecords.Add(item.Name);
            }
        }

        Assert.Equal(["ABCD"], streamRecords);
        Assert.Equal(streamRecords, unicodePipeRecords);

        var customPreambleRecords = new List<string?>();
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct);
            await pipe.Writer.CompleteAsync();

            await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
                pipe.Reader,
                options,
                new LongPreambleNonUtf8Encoding([0xAA, 0xBB]),
                cancellationToken: ct).WithCancellation(ct))
            {
                customPreambleRecords.Add(item.Name);
            }
        }

        Assert.Equal(["ABCD"], customPreambleRecords);

        // Also confirm >16-byte custom preamble still ignores rebuilt tail segments cleanly.
        var rebuiltPipe = new RebuiltTailSplitUtf32BomPipeReader([0xFF], [0xFE], [0xFE, 0x00, 0x00, (byte)'A', 0x00, 0x00, 0x00]);
        var utf32Records = new List<string?>();
        await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedSplitUtf8Record>(
            rebuiltPipe,
            options,
            Encoding.UTF32,
            cancellationToken: ct).WithCancellation(ct))
        {
            utf32Records.Add(item.Name);
        }

        Assert.Equal(["A"], utf32Records);

        byte[] longPreamble = new byte[32];
        Array.Fill(longPreamble, (byte)'P');
        byte[] longSeg2 = new byte[10];
        Array.Fill(longSeg2, (byte)'P');
        byte[] longTail = new byte[35];
        Array.Fill(longTail, (byte)'P');
        "ABCD"u8.CopyTo(longTail.AsSpan(31));
        var rebuiltLongPipe = new RebuiltTailSplitUtf32BomPipeReader([.. longPreamble[..1]], longSeg2, longTail);
        var longPreambleRecords = new List<string?>();
        await foreach (var item in FixedWidth.DeserializeRecordsAsync<GeneratedFourCharRecord>(
            rebuiltLongPipe,
            options,
            new LongPreambleNonUtf8Encoding(longPreamble),
            cancellationToken: ct).WithCancellation(ct))
        {
            longPreambleRecords.Add(item.Name);
        }

        Assert.Equal(["ABCD"], longPreambleRecords);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_Latin1WithNonAsciiComment_MatchesDecodingWithoutComment()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] latin1Payload = [0xE9, (byte)'\n'];

        var withoutComment = await ReadNamesAsync(latin1Payload, commentChar: null, ct);
        var withNonAsciiComment = await ReadNamesAsync(latin1Payload, commentChar: 'ø', ct);

        Assert.Equal(["é"], withoutComment);
        Assert.Equal(withoutComment, withNonAsciiComment);

        // UTF-8 BOM-prefixed input with Encoding.Latin1 must switch to UTF-8 for named-header validation and rows,
        // matching FromStreamAsync both with and without non-ASCII comment filtering.
        byte[] bomNamedHeaderPayload = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("é\nødrop\nAB\n")];
        var headerBuilder = FixedWidth.Read<GeneratedPipeNameRecord>()
            .WithEncoding(Encoding.Latin1)
            .WithCommentCharacter('ø')
            .WithHeader()
            .Map(x => x.Name, f => f.Start(0).Length(2).WithHeaderName("é"));

        var streamHeaderRows = new List<string?>();
        await using (var ms = new MemoryStream(bomNamedHeaderPayload, writable: false))
        {
            await foreach (var record in headerBuilder.FromStreamAsync(ms, ct).WithCancellation(ct))
            {
                streamHeaderRows.Add(record.Name);
            }
        }

        var pipeHeaderRows = new List<string?>();
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(bomNamedHeaderPayload, ct);
            await pipe.Writer.CompleteAsync();

            await foreach (var record in headerBuilder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
            {
                pipeHeaderRows.Add(record.Name);
            }
        }

        Assert.Equal(["AB"], streamHeaderRows);
        Assert.Equal(streamHeaderRows, pipeHeaderRows);

        // Encoded Latin-1 comment lines ('ø' = 0xF8) must be skipped cleanly without corrupting data rows.
        byte[] commentedPayload = [0xF8, (byte)'A', (byte)'\n', 0xE9, (byte)'\n'];
        Assert.Equal(["é"], await ReadNamesAsync(commentedPayload, commentChar: 'ø', ct));

        // An unencodable comment marker ('中') must not falsely match Latin-1 replacement byte '?'.
        byte[] questionPayload = [(byte)'?', (byte)'\n', 0xE9, (byte)'\n'];
        Assert.Equal(["?", "é"], await ReadNamesAsync(questionPayload, commentChar: '中', ct));

        static async Task<List<string?>> ReadNamesAsync(byte[] data, char? commentChar, CancellationToken token)
        {
            var builder = FixedWidth.Read<GeneratedSplitUtf8Record>().WithEncoding(Encoding.Latin1);
            if (commentChar.HasValue)
            {
                builder = builder.WithCommentCharacter(commentChar.Value);
            }

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(data, token);
            await pipe.Writer.CompleteAsync();

            var rows = new List<string?>();
            await foreach (var record in builder.FromPipeReaderAsync(pipe.Reader, token).WithCancellation(token))
            {
                rows.Add(record.Name);
            }

            return rows;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_RebuiltTailSegmentsAcrossSplitUtf32Bom_StripsBomOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new RebuiltTailSplitUtf32BomPipeReader();
        var options = new FixedWidthReadOptions { RecordLength = 4 };

        var records = new List<GeneratedSplitUtf8Record>();
        await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedSplitUtf8Record>(
            pipe,
            options,
            Encoding.UTF32,
            cancellationToken: ct).WithCancellation(ct))
        {
            records.Add(record);
        }

        Assert.Equal("A", Assert.Single(records).Name);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_BufferedCommentDecoderThrowsOperationCanceled_SurfacesCancellationNotArgumentOutOfRange()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [(byte)'A', (byte)'B', (byte)'\n', 0x80, (byte)'X', (byte)'\n'];
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        await using var enumerator = FixedWidth.Read<GeneratedPipeNameRecord>()
            .WithEncoding(new ThrowingCommentDecoderEncoding())
            .WithCommentCharacter('中')
            .FromPipeReaderAsync(pipe.Reader, ct)
            .GetAsyncEnumerator(ct);

        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal("AB", enumerator.Current.Name);

        // Second row stays on the buffered fast path; uncanceled OCE from comment decoding must surface directly.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_EncodingUnicodeSplitUtf8Bom_StripsBomAndDecodesUtf8()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(new byte[] { 0xEF }, ct);
        await pipe.Writer.FlushAsync(ct);
        await pipe.Writer.WriteAsync(new byte[] { 0xBB }, ct);
        await pipe.Writer.FlushAsync(ct);
        await pipe.Writer.WriteAsync(new byte[] { 0xBF }, ct);
        await pipe.Writer.FlushAsync(ct);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("éA\nAB\n"), ct);
        await pipe.Writer.CompleteAsync();

        var names = new List<string?>();
        await foreach (var record in FixedWidth.Read<GeneratedPipeNameRecord>()
            .WithEncoding(Encoding.Unicode)
            .FromPipeReaderAsync(pipe.Reader, ct)
            .WithCancellation(ct))
        {
            names.Add(record.Name);
        }

        Assert.Equal(["éA", "AB"], names);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_FixedLengthWithDecoderOnlyEncodingAndNonAsciiComment_ReadsRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] payload = [(byte)'A', 0xE9];
        var encoding = new DecoderOnlyLatin1TestEncoding();

        var options = new FixedWidthReadOptions
        {
            RecordLength = 2,
            CommentCharacter = 'ø'
        };

        var staticRows = new List<string?>();
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct);
            await pipe.Writer.CompleteAsync();

            await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                pipe.Reader,
                options,
                encoding,
                cancellationToken: ct).WithCancellation(ct))
            {
                staticRows.Add(record.Name);
            }
        }

        Assert.Equal(["Aé"], staticRows);

        var builderRows = new List<string?>();
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(payload, ct);
            await pipe.Writer.CompleteAsync();

            await foreach (var record in FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithRecordLength(2)
                .WithCommentCharacter('ø')
                .WithEncoding(encoding)
                .FromPipeReaderAsync(pipe.Reader, ct)
                .WithCancellation(ct))
            {
                builderRows.Add(record.Name);
            }
        }

        Assert.Equal(["Aé"], builderRows);
    }

    private sealed class PreambleSegment : ReadOnlySequenceSegment<byte>
    {
        public PreambleSegment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public PreambleSegment Append(ReadOnlyMemory<byte> nextMemory)
        {
            var next = new PreambleSegment(nextMemory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    private sealed class MultiSegmentFragmentedPipeReader(byte[] payload) : PipeReader
    {
        private PreambleSegment? head;
        private PreambleSegment? tail;
        private int count;
        public int ReadCalls { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            if (count < payload.Length)
            {
                ReadOnlyMemory<byte> nextByte = payload.AsMemory(count, 1);
                if (head is null)
                {
                    head = new PreambleSegment(nextByte, 0);
                    tail = head;
                }
                else
                {
                    tail = tail!.Append(nextByte);
                }

                count++;
            }

            bool completed = count >= payload.Length;
            ReadOnlySequence<byte> seq = head is null
                ? ReadOnlySequence<byte>.Empty
                : new ReadOnlySequence<byte>(head, 0, tail!, tail!.Memory.Length);
            return ValueTask.FromResult(new ReadResult(seq, isCanceled: false, isCompleted: completed));
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (consumed.GetObject() is PreambleSegment seg)
            {
                int idx = consumed.GetInteger();
                if (idx >= seg.Memory.Length && seg.Next is PreambleSegment nextSeg)
                {
                    head = nextSeg;
                }
                else if (idx >= seg.Memory.Length && ReferenceEquals(seg, tail))
                {
                    head = null;
                    tail = null;
                }
            }
        }

        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class LongPreambleNonUtf8Encoding(byte[] preamble) : Encoding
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

    private sealed class FragmentedSingleBytePipeReader(byte[] payload) : PipeReader
    {
        private int start;
        private int length;
        public int ReadCalls { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            if (length < payload.Length)
            {
                length++;
            }

            bool completed = length >= payload.Length;
            return ValueTask.FromResult(new ReadResult(
                new ReadOnlySequence<byte>(payload.AsMemory(start, length - start)),
                isCanceled: false,
                isCompleted: completed));
        }

        public override void AdvanceTo(SequencePosition consumed) => start = consumed.GetInteger();
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => AdvanceTo(consumed);
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    [GenerateBinder]
    public sealed class GeneratedFourCharRecord
    {
        [PositionalMap(Start = 0, Length = 4)]
        public string? Name { get; set; }
    }

    [GenerateBinder]
    public sealed class GeneratedTwoIntRecord
    {
        [PositionalMap(Start = 0, Length = 5)]
        public int First { get; set; }

        [PositionalMap(Start = 5, Length = 5)]
        public int Second { get; set; }
    }

    [GenerateBinder]
    public sealed class GeneratedPipeNameRecord
    {
        [PositionalMap(Start = 0, Length = 2)]
        public string? Name { get; set; }
    }

    [GenerateBinder]
    public sealed class GeneratedSplitUtf8Record
    {
        [PositionalMap(Start = 0, Length = 1)]
        public string? Name { get; set; }
    }

    private sealed class DecoderOnlyLatin1TestEncoding : Encoding
    {
        public override int GetByteCount(char[] chars, int index, int count) => throw new NotSupportedException();
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => throw new NotSupportedException();
        public override int GetCharCount(byte[] bytes, int index, int count) => count;

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            for (int i = 0; i < byteCount; i++)
            {
                chars[charIndex + i] = (char)bytes[byteIndex + i];
            }

            return byteCount;
        }

        public override int GetMaxByteCount(int charCount) => throw new NotSupportedException();
        public override int GetMaxCharCount(int byteCount) => byteCount;
    }

    [GenerateBinder]
    public sealed class GeneratedMixedUtf8Record
    {
        [PositionalMap(Start = 2, Length = 2)]
        public string? ValidSlice { get; set; }

        [PositionalMap(Start = 4, Length = 1)]
        public string? InvalidSlice { get; set; }
    }

    private sealed class MultiFieldMixedUtf8Record
    {
        public string? ValidSlice { get; set; }
        public string? InvalidSlice { get; set; }
    }

    private sealed class CustomPreambleStrictUtf8Encoding(byte[] preamble)
        : UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
    {
        public override byte[] GetPreamble() => preamble;
    }

    private sealed class CountingPreambleUtf8Encoding()
        : UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: false)
    {
        private int preambleCalls;
        public int GetPreambleCalls => Volatile.Read(ref preambleCalls);

        public override byte[] GetPreamble()
        {
            Interlocked.Increment(ref preambleCalls);
            return base.GetPreamble();
        }
    }

    private sealed class PipeHeaderRecord
    {
        public string? Name { get; set; }
    }

    private sealed class MultiFieldHeaderRecord
    {
        public string? CenterField { get; set; }
        public string? NoneField { get; set; }
        public string? TailField { get; set; }
    }

    private sealed class SingleEofPipeReader(byte[] payload) : PipeReader
    {
        public int ReadCalls { get; private set; }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++ReadCalls > 1)
            {
                throw new InvalidOperationException("PipeReader read after EOF.");
            }

            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class TrackingAsyncCompletePipeReader(byte[] payload) : PipeReader
    {
        private bool served;
        private int completeSyncCalls;
        private int completeAsyncCalls;

        public int CompleteSyncCalls => Volatile.Read(ref completeSyncCalls);
        public int CompleteAsyncCalls => Volatile.Read(ref completeAsyncCalls);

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
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(payload), isCanceled: false, isCompleted: true));
            }

            return ValueTask.FromResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) => Interlocked.Increment(ref completeSyncCalls);

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Interlocked.Increment(ref completeAsyncCalls);
            return default;
        }
    }

    /// <summary>
    /// Minimal ASCII-newline-compatible multibyte encoding mapping 'あ' to 2 bytes [0x82, 0xA0]
    /// and ASCII characters 1:1 to verify fixed-length byte framing without external code-page registration.
    /// </summary>
    private sealed class TwoByteNonAsciiTestEncoding : Encoding
    {
        public override int GetByteCount(char[] chars, int index, int count)
        {
            int bytes = 0;
            for (int i = 0; i < count; i++)
            {
                bytes += chars[index + i] == 'あ' ? 2 : 1;
            }

            return bytes;
        }

        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
        {
            int written = 0;
            for (int i = 0; i < charCount; i++)
            {
                char ch = chars[charIndex + i];
                if (ch == 'あ')
                {
                    bytes[byteIndex + written++] = 0x82;
                    bytes[byteIndex + written++] = 0xA0;
                }
                else
                {
                    bytes[byteIndex + written++] = checked((byte)ch);
                }
            }

            return written;
        }

        public override int GetCharCount(byte[] bytes, int index, int count)
        {
            int chars = 0;
            for (int i = 0; i < count; i++)
            {
                if (bytes[index + i] == 0x82 && i + 1 < count && bytes[index + i + 1] == 0xA0)
                {
                    i++;
                }

                chars++;
            }

            return chars;
        }

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            int written = 0;
            for (int i = 0; i < byteCount; i++)
            {
                byte b = bytes[byteIndex + i];
                if (b == 0x82 && i + 1 < byteCount && bytes[byteIndex + i + 1] == 0xA0)
                {
                    chars[charIndex + written++] = 'あ';
                    i++;
                }
                else
                {
                    chars[charIndex + written++] = (char)b;
                }
            }

            return written;
        }

        public override int GetMaxByteCount(int charCount) => charCount * 2;
        public override int GetMaxCharCount(int byteCount) => byteCount;
    }

    private sealed class RebuiltTailSplitUtf32BomPipeReader(byte[] firstSeg, byte[] secondSeg, byte[] rebuiltTail) : PipeReader
    {
        private readonly MutableSegment head = new(firstSeg, 0);
        private int readCount;

        public RebuiltTailSplitUtf32BomPipeReader()
            : this([0xFF], [0xFE], [0xFE, 0x00, 0x00, (byte)'A', 0x00, 0x00, 0x00])
        {
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            readCount++;
            if (readCount == 1)
            {
                var seg2 = new MutableSegment(secondSeg, firstSeg.Length);
                head.SetNext(seg2);
                return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(head, 0, seg2, secondSeg.Length), isCanceled: false, isCompleted: false));
            }

            var tail = new MutableSegment(rebuiltTail, firstSeg.Length);
            head.SetNext(tail);
            return ValueTask.FromResult(new ReadResult(new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length), isCanceled: false, isCompleted: true));
        }

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }

        private sealed class MutableSegment : ReadOnlySequenceSegment<byte>
        {
            public MutableSegment(byte[] memory, long runningIndex)
            {
                Memory = memory;
                RunningIndex = runningIndex;
            }

            public void SetNext(ReadOnlySequenceSegment<byte> next) => Next = next;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_StrictUtf8_DiscardedHeaderAndSkipRows_ThrowDecoderFallbackException()
    {
        var ct = TestContext.Current.CancellationToken;
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        byte[] invalidHeaderLinePayload = [0xFF, (byte)'\n', (byte)'A', (byte)'\n'];
        byte[] invalidHeaderFixedPayload = [0xFF, (byte)'A'];

        // Discarded header in positional line-based mode
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithHeader()
                .WithEncoding(strictUtf8)
                .Map(x => x.Name, f => f.Start(0).Length(1));

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(invalidHeaderLinePayload, ct);
            await pipe.Writer.CompleteAsync();

            await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
            {
                await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
                {
                }
            });
        }

        // SkipRows in positional line-based mode
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .SkipRows(1)
                .WithEncoding(strictUtf8)
                .Map(x => x.Name, f => f.Start(0).Length(1));

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(invalidHeaderLinePayload, ct);
            await pipe.Writer.CompleteAsync();

            await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
            {
                await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
                {
                }
            });
        }

        // Discarded header in fixed-length mode
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithRecordLength(1)
                .WithHeader()
                .WithEncoding(strictUtf8)
                .Map(x => x.Name, f => f.Start(0).Length(1));

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(invalidHeaderFixedPayload, ct);
            await pipe.Writer.CompleteAsync();

            await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
            {
                await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
                {
                }
            });
        }

        // SkipRows in fixed-length mode
        {
            var builder = FixedWidth.Read<PipeHeaderRecord>()
                .WithRecordLength(1)
                .SkipRows(1)
                .WithEncoding(strictUtf8)
                .Map(x => x.Name, f => f.Start(0).Length(1));

            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(invalidHeaderFixedPayload, ct);
            await pipe.Writer.CompleteAsync();

            await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
            {
                await foreach (var _ in builder.FromPipeReaderAsync(pipe.Reader, ct).WithCancellation(ct))
                {
                }
            });
        }
    }

    private sealed class ThrowingCommentDecoderEncoding : Encoding
    {
        public override int GetByteCount(char[] chars, int index, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (chars[index + i] > 0x7F)
                {
                    throw new NotSupportedException();
                }
            }

            return count;
        }

        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
        {
            for (int i = 0; i < charCount; i++)
            {
                char ch = chars[charIndex + i];
                if (ch > 0x7F)
                {
                    throw new NotSupportedException();
                }

                bytes[byteIndex + i] = (byte)ch;
            }

            return charCount;
        }

        public override int GetCharCount(byte[] bytes, int index, int count) => count;

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            for (int i = 0; i < byteCount; i++)
            {
                byte b = bytes[byteIndex + i];
                if (b >= 0x80)
                {
                    throw new OperationCanceledException("decoder-canceled");
                }

                chars[charIndex + i] = (char)b;
            }

            return byteCount;
        }

        public override int GetMaxByteCount(int charCount) => charCount;
        public override int GetMaxCharCount(int byteCount) => byteCount;
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_CommentMarkerProducedByDecoderFallback_SkipsCommentLine()
    {
        var ct = TestContext.Current.CancellationToken;
        var encoding = Encoding.GetEncoding(
            Encoding.ASCII.CodePage,
            EncoderFallback.ExceptionFallback,
            new DecoderReplacementFallback("中"));
        var options = new FixedWidthReadOptions
        {
            HasHeaderRow = false,
            CommentCharacter = '中'
        };

        // First byte 0x80 decodes via replacement fallback to '中' (comment marker); ASCII encoding cannot encode '中' as a raw byte prefix.
        byte[] payload =
        [
            0x80, (byte)'c', (byte)'o', (byte)'m', (byte)'m', (byte)'e', (byte)'n', (byte)'t', (byte)'\n',
            (byte)'D', (byte)'A', (byte)'\n'
        ];

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(payload, ct);
        await pipe.Writer.CompleteAsync();

        var rows = new List<string?>();
        await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
            pipe.Reader,
            options,
            encoding,
            cancellationToken: ct).WithCancellation(ct))
        {
            rows.Add(record.Name);
        }

        Assert.Single(rows);
        Assert.Equal("DA", rows[0]);
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthPipeReader_CustomDecoderFallbackCommentCheck_ReusesSingleDecoderAcrossRows()
    {
        var ct = TestContext.Current.CancellationToken;
        var encoding = new CountingCustomFallbackEncoding();
        var options = new FixedWidthReadOptions
        {
            HasHeaderRow = false,
            CommentCharacter = '§'
        };

        const int dataRowCount = 200;
        var ms = new MemoryStream();
        await using (ms)
        {
            // Comment row starting with 0x80 (fallback decodes to '§') followed by 200 ordinary rows.
            byte[] commentRow = [0x80, (byte)'c', (byte)'m', (byte)'\n'];
            ms.Write(commentRow);
            byte[] dataRow = [(byte)'A', (byte)'B', (byte)'\n'];
            for (int i = 0; i < dataRowCount; i++)
            {
                ms.Write(dataRow);
            }

            ms.Position = 0;
            var pipe = PipeReader.Create(ms);
            int count = 0;
            await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                pipe,
                options,
                encoding,
                cancellationToken: ct).WithCancellation(ct))
            {
                Assert.Equal("AB", record.Name);
                count++;
            }

            Assert.Equal(dataRowCount, count);
            Assert.Equal(1, encoding.GetDecoderCalls);
        }
    }

    private sealed class CountingCustomFallbackEncoding()
        : Encoding(codePage: 0, EncoderFallback.ExceptionFallback, new CustomCommentFallback())
    {
        private int getDecoderCalls;

        public int GetDecoderCalls => Volatile.Read(ref getDecoderCalls);
        public override int GetByteCount(char[] chars, int index, int count) => throw new EncoderFallbackException();
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => throw new EncoderFallbackException();
        public override int GetCharCount(byte[] bytes, int index, int count) => count;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) => DecodeBytes(bytes, byteIndex, byteCount, chars, charIndex);
        public override int GetMaxByteCount(int charCount) => charCount;
        public override int GetMaxCharCount(int byteCount) => byteCount;

        public override Decoder GetDecoder()
        {
            Interlocked.Increment(ref getDecoderCalls);
            return new CountingDecoder();
        }

        private static int DecodeBytes(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            for (int i = 0; i < byteCount; i++)
            {
                byte b = bytes[byteIndex + i];
                chars[charIndex + i] = b == 0x80 ? '§' : (char)b;
            }

            return byteCount;
        }

        private sealed class CountingDecoder : Decoder
        {
            public override int GetCharCount(byte[] bytes, int index, int count) => count;
            public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
                => DecodeBytes(bytes, byteIndex, byteCount, chars, charIndex);
        }

        private sealed class CustomCommentFallback : DecoderFallback
        {
            public override int MaxCharCount => 1;
            public override DecoderFallbackBuffer CreateFallbackBuffer() => throw new NotSupportedException();
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthTypedPipeReaders_DecoderOnlyOrThrowingPreamble_HandlesOrCompletesPipeUnblockingWriter()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Decoder-only UTF-8 whose Preamble throws NotSupportedException still deserializes cleanly.
        {
            var pipe1 = new Pipe();
            await pipe1.Writer.WriteAsync("Al\n"u8.ToArray(), ct);
            await pipe1.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var staticRecords = new List<string?>();
            await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                pipe1.Reader,
                encoding: new DecoderOnlyUtf8Encoding(),
                cancellationToken: ct).WithCancellation(ct))
            {
                staticRecords.Add(record.Name);
            }

            Assert.Equal(["Al"], staticRecords);

            var pipe2 = new Pipe();
            await pipe2.Writer.WriteAsync("Bo\n"u8.ToArray(), ct);
            await pipe2.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var fluentRecords = new List<string?>();
            await foreach (var record in FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(new DecoderOnlyUtf8Encoding())
                .FromPipeReaderAsync(pipe2.Reader, ct)
                .WithCancellation(ct))
            {
                fluentRecords.Add(record.Name);
            }

            Assert.Equal(["Bo"], fluentRecords);
        }

        // 2. Arbitrary setup error (e.g. InvalidOperationException from Preamble) completes PipeReader on dispose and unblocks writer.
        foreach (bool useFluent in new[] { false, true })
        {
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 4, resumeWriterThreshold: 2));
            ValueTask<FlushResult> writeTask = pipe.Writer.WriteAsync("DATA\n"u8.ToArray(), ct);
            Assert.False(writeTask.IsCompleted);

            await using var enumerator = (useFluent
                ? FixedWidth.Read<GeneratedPipeNameRecord>()
                    .WithEncoding(new ThrowingPreambleEncoding())
                    .FromPipeReaderAsync(pipe.Reader, ct)
                : FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                    pipe.Reader,
                    encoding: new ThrowingPreambleEncoding(),
                    cancellationToken: ct)).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("preamble-unavailable", ex.Message);

            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await writeTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await pipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // 3. Non-ASCII-newline fallback when PipeReader.AsStream throws still completes the PipeReader.
        {
            var failingPipe = new ThrowingAsStreamPipeReader(failAsStream: true, failComplete: false);
            await using var enumerator = FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(Encoding.Unicode)
                .FromPipeReaderAsync(failingPipe, ct)
                .GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("as-stream-failed", ex.Message);
            Assert.Equal(1, failingPipe.CompleteCalls);
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task FixedWidthTypedPipeReaders_DecoderReplacementCommentAndDualFailureCleanup_MatchExpectedContracts()
    {
        var ct = TestContext.Current.CancellationToken;

        // Part A: DecoderReplacementFallback producing '#'/ '§' skips decoded comment lines across static & fluent pipe readers.
        byte[] payload = [0x80, (byte)'x', (byte)'\n', (byte)'O', (byte)'K', (byte)'\n'];
        byte[] bomPayload = [0xEF, 0xBB, 0xBF, .. payload];

        var asciiHashFallback = Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, new DecoderReplacementFallback("#"));
        var utf8NoBomSectionFallback = (Encoding)new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).Clone();
        utf8NoBomSectionFallback.DecoderFallback = new DecoderReplacementFallback("§");
        var utf8BomSectionFallback = (Encoding)new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).Clone();
        utf8BomSectionFallback.DecoderFallback = new DecoderReplacementFallback("§");

        (Encoding Encoding, char Comment, byte[] Input)[] commentCases =
        [
            (asciiHashFallback, '#', payload),
            (utf8NoBomSectionFallback, '§', payload),
            (utf8BomSectionFallback, '§', bomPayload)
        ];

        foreach (var (encoding, commentChar, input) in commentCases)
        {
            var expected = new List<string?>();
            using (var ms = new MemoryStream(input, writable: false))
            {
                await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                    ms,
                    new FixedWidthReadOptions { CommentCharacter = commentChar },
                    encoding,
                    cancellationToken: ct).WithCancellation(ct))
                {
                    expected.Add(record.Name);
                }
            }

            Assert.Equal(["OK"], expected);

            var pipe1 = new Pipe();
            await pipe1.Writer.WriteAsync(input, ct);
            await pipe1.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var actualStatic = new List<string?>();
            await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                pipe1.Reader,
                new FixedWidthReadOptions { CommentCharacter = commentChar },
                encoding,
                cancellationToken: ct).WithCancellation(ct))
            {
                actualStatic.Add(record.Name);
            }

            Assert.Equal(expected, actualStatic);

            var pipe2 = new Pipe();
            await pipe2.Writer.WriteAsync(input, ct);
            await pipe2.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var actualFluent = new List<string?>();
            await foreach (var record in FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(encoding)
                .WithCommentCharacter(commentChar)
                .FromPipeReaderAsync(pipe2.Reader, ct)
                .WithCancellation(ct))
            {
                actualFluent.Add(record.Name);
            }

            Assert.Equal(expected, actualFluent);
        }

        // Part B1: Adapter setup failure preserves primary exception when CompleteAsync also fails.
        {
            var dualFailPipe = new ThrowingAsStreamPipeReader(failAsStream: true, failComplete: true);
            await using var enumerator = FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(Encoding.Unicode)
                .FromPipeReaderAsync(dualFailPipe, ct)
                .GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("as-stream-failed", ex.Message);
            Assert.Equal(1, dualFailPipe.CompleteCalls);
        }

        // Part B2: Parsing failure through stream adapter preserves DecoderFallbackException when CompleteAsync also fails.
        {
            var strictUtf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
            byte[] invalidUtf16 = [0x00, 0xD8, (byte)'\n', 0x00];
            var innerPipe = new Pipe();
            await innerPipe.Writer.WriteAsync(invalidUtf16, ct);
            await innerPipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var dualFailPipe = new ThrowingAsStreamPipeReader(failAsStream: false, failComplete: true, inner: innerPipe.Reader);
            await using var enumerator = FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(strictUtf16)
                .FromPipeReaderAsync(dualFailPipe, ct)
                .GetAsyncEnumerator(ct);

            _ = await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(1, dualFailPipe.CompleteCalls);
        }

        // Part B3: When parsing succeeds and only CompleteAsync fails, completion error still surfaces.
        {
            var strictUtf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);
            byte[] validUtf16 = strictUtf16.GetBytes("Al\n");
            var innerPipe = new Pipe();
            await innerPipe.Writer.WriteAsync(validUtf16, ct);
            await innerPipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var cleanupFailPipe = new ThrowingAsStreamPipeReader(failAsStream: false, failComplete: true, inner: innerPipe.Reader);
            await using var enumerator = FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(strictUtf16)
                .FromPipeReaderAsync(cleanupFailPipe, ct)
                .GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("Al", enumerator.Current.Name);

            var completeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("complete-failed", completeEx.Message);
            Assert.Equal(1, cleanupFailPipe.CompleteCalls);
        }

        // Part B4: Static FixedWidth.DeserializeRecordsAsync preserves preamble setup error when CompleteAsync also fails.
        {
            var dualFailPipe = new ThrowingAsStreamPipeReader(failAsStream: false, failComplete: true);
            await using var enumerator = FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                dualFailPipe,
                encoding: new ThrowingPreambleEncoding(),
                cancellationToken: ct).GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("preamble-unavailable", ex.Message);
            Assert.Equal(1, dualFailPipe.CompleteCalls);
        }

        // Part C: Raw ReadFromPipeReaderAsync matches literal UTF-8 comment bytes, while typed readers with UTF-8/UTF-8-BOM skip invalid UTF-8 '\uFFFD' comment rows without per-row Decoder allocation.
        {
            byte[] commentAndRows = [0xEF, 0xBB, 0xBF, 0x80, (byte)'x', (byte)'\n', (byte)'A', (byte)'B', (byte)'\n'];
            var bomLatinPipe = new Pipe();
            await bomLatinPipe.Writer.WriteAsync(commentAndRows, ct);
            await bomLatinPipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var fffdRows = new List<string>();
            await foreach (var row in FixedWidth.ReadFromPipeReaderAsync(
                bomLatinPipe.Reader,
                new FixedWidthReadOptions { HasHeaderRow = false, CommentCharacter = '\uFFFD' },
                ct).WithCancellation(ct))
            {
                fffdRows.Add(Encoding.Latin1.GetString(row.RawRecord));
            }

            Assert.Equal(["\u0080x", "AB"], fffdRows);

            var bomLatinTypedPipe = new Pipe();
            await bomLatinTypedPipe.Writer.WriteAsync(commentAndRows, ct);
            await bomLatinTypedPipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var fffdTypedRows = new List<string?>();
            await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                bomLatinTypedPipe.Reader,
                new FixedWidthReadOptions { CommentCharacter = '\uFFFD' },
                Encoding.Latin1,
                cancellationToken: ct).WithCancellation(ct))
            {
                fffdTypedRows.Add(record.Name);
            }

            Assert.Equal(["AB"], fffdTypedRows);

            byte[] asciiBatch = CreateBomAsciiRowsPayload(5_000);
            _ = await MeasureBomCommentAllocAsync(asciiBatch[..303], '!', ct);
            _ = await MeasureBomCommentAllocAsync(asciiBatch[..303], '\uFFFD', ct);

            long baselineAlloc = await MeasureBomCommentAllocAsync(asciiBatch, '!', ct);
            long fffdAlloc = await MeasureBomCommentAllocAsync(asciiBatch, '\uFFFD', ct);
            Assert.InRange(fffdAlloc - baselineAlloc, -16_384, 16_384);
        }

        // Part D: Early break in UTF-16 stream fallback disposes AsStream adapter before calling PipeReader.CompleteAsync.
        {
            var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
            byte[] twoRows = utf16.GetBytes("Al\nBo\n");
            var innerPipe = new Pipe();
            await innerPipe.Writer.WriteAsync(twoRows, ct);
            await innerPipe.Writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            var events = new List<string>();
            var orderedPipe = new OrderTrackingAsStreamPipeReader(innerPipe.Reader, events);
            await foreach (var record in FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(utf16)
                .FromPipeReaderAsync(orderedPipe, ct)
                .WithCancellation(ct))
            {
                Assert.Equal("Al", record.Name);
                break;
            }

            Assert.Equal(["stream-dispose-async", "pipe-complete-async"], events);
        }

        static byte[] CreateBomAsciiRowsPayload(int rowCount)
        {
            byte[] row = "AB\n"u8.ToArray();
            byte[] buffer = new byte[3 + rowCount * row.Length];
            buffer[0] = 0xEF;
            buffer[1] = 0xBB;
            buffer[2] = 0xBF;
            for (int i = 0; i < rowCount; i++)
            {
                row.CopyTo(buffer, 3 + i * row.Length);
            }

            return buffer;
        }

        static async Task<long> MeasureBomCommentAllocAsync(byte[] bomPayload, char commentChar, CancellationToken token)
        {
            using var ms = new MemoryStream(bomPayload, writable: false);
            var options = new FixedWidthReadOptions { CommentCharacter = commentChar };
            long before = GC.GetAllocatedBytesForCurrentThread();
            int count = 0;
            await foreach (var record in FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                PipeReader.Create(ms),
                options,
                Encoding.Latin1,
                cancellationToken: token).WithCancellation(token))
            {
                Assert.NotNull(record);
                count++;
            }

            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(count > 0);
            return after - before;
        }
    }

    private sealed class OrderTrackingAsStreamPipeReader(PipeReader inner, List<string> events) : PipeReader
    {
        public override Stream AsStream(bool leaveOpen = false)
            => new OrderTrackingStream(inner.AsStream(leaveOpen), events);

        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => inner.AdvanceTo(consumed, examined);
        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            events.Add("pipe-complete");
            inner.Complete(exception);
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            events.Add("pipe-complete-async");
            return inner.CompleteAsync(exception);
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => inner.ReadAsync(cancellationToken);

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);

        private sealed class OrderTrackingStream(Stream inner, List<string> events) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => inner.Length;
            public override long Position
            {
                get => inner.Position;
                set => inner.Position = value;
            }

            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
            public override void SetLength(long value) => inner.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => inner.ReadAsync(buffer, cancellationToken);

            protected override void Dispose(bool disposing)
            {
                events.Add("stream-dispose");
                inner.Dispose();
                base.Dispose(disposing);
            }

            public override ValueTask DisposeAsync()
            {
                events.Add("stream-dispose-async");
                return inner.DisposeAsync();
            }
        }
    }

    private sealed class ThrowingAsStreamPipeReader(bool failAsStream, bool failComplete, PipeReader? inner = null) : PipeReader
    {
        private int completeCalls;

        public int CompleteCalls => Volatile.Read(ref completeCalls);

        public override Stream AsStream(bool leaveOpen = false)
            => failAsStream
                ? throw new InvalidOperationException("as-stream-failed")
                : (inner ?? throw new NotSupportedException()).AsStream(leaveOpen);

        public override void AdvanceTo(SequencePosition consumed) => inner?.AdvanceTo(consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => inner?.AdvanceTo(consumed, examined);
        public override void CancelPendingRead() => inner?.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            Interlocked.Increment(ref completeCalls);
            if (failComplete)
            {
                throw new InvalidOperationException("complete-failed");
            }
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Interlocked.Increment(ref completeCalls);
            return failComplete
                ? ValueTask.FromException(new InvalidOperationException("complete-failed"))
                : ValueTask.CompletedTask;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => inner is not null ? inner.ReadAsync(cancellationToken) : throw new NotSupportedException();

        public override bool TryRead(out ReadResult result)
        {
            if (inner is not null)
            {
                return inner.TryRead(out result);
            }

            result = default;
            return false;
        }
    }

    [Fact(Timeout = 15_000)]
    [Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
    public async Task TypedPipeReaders_AdapterDisposeAndSequenceDualFailures_PreservePrimaryFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

        // 1. UTF-16 stream adapter throws IOException on read AND throws InvalidOperationException on DisposeAsync (with or without CompleteAsync failing): IOException must win.
        foreach (bool failComplete in new[] { false, true })
        {
            var failingPipe = new FaultInjectingAdapterPipeReader(
                payload: null,
                failRead: true,
                failAdapterDispose: true,
                failComplete: failComplete);

            await using var enumerator = FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(utf16)
                .FromPipeReaderAsync(failingPipe, ct)
                .GetAsyncEnumerator(ct);

            var ex = await Assert.ThrowsAsync<IOException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("read-failed", ex.Message);
            Assert.Equal(1, failingPipe.CompleteCalls);
        }

        // 2. UTF-16 adapter read succeeds and only adapter DisposeAsync throws (with or without CompleteAsync failing): adapter-dispose-failed must surface.
        foreach (bool failComplete in new[] { false, true })
        {
            var cleanupFailPipe = new FaultInjectingAdapterPipeReader(
                payload: utf16.GetBytes("Al\n"),
                failRead: false,
                failAdapterDispose: true,
                failComplete: failComplete);

            await using var enumerator = FixedWidth.Read<GeneratedPipeNameRecord>()
                .WithEncoding(utf16)
                .FromPipeReaderAsync(cleanupFailPipe, ct)
                .GetAsyncEnumerator(ct);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("Al", enumerator.Current.Name);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("adapter-dispose-failed", ex.Message);
            Assert.Equal(1, cleanupFailPipe.CompleteCalls);
        }

        // 3. UTF-8 sequence dual failure: ReadAsync throws IOException AND CompleteAsync throws InvalidOperationException -> IOException must surface once.
        {
            var fwStaticPipe = new SequenceDualFailurePipeReader();
            await using var fwStaticEnum = FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(fwStaticPipe, cancellationToken: ct)
                .GetAsyncEnumerator(ct);
            var fwStaticEx = await Assert.ThrowsAsync<IOException>(async () =>
                await fwStaticEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("pipe-read-failed", fwStaticEx.Message);
            await fwStaticEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, fwStaticPipe.CompleteCalls);

            var fwFluentPipe = new SequenceDualFailurePipeReader();
            await using var fwFluentEnum = FixedWidth.Read<GeneratedPipeNameRecord>()
                .FromPipeReaderAsync(fwFluentPipe, ct)
                .GetAsyncEnumerator(ct);
            var fwFluentEx = await Assert.ThrowsAsync<IOException>(async () =>
                await fwFluentEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("pipe-read-failed", fwFluentEx.Message);
            await fwFluentEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, fwFluentPipe.CompleteCalls);

            var csvPipe = new SequenceDualFailurePipeReader();
            await using var csvEnum = Csv.DeserializeRecordsAsync<CoveragePerson>(csvPipe, cancellationToken: ct)
                .GetAsyncEnumerator(ct);
            var csvEx = await Assert.ThrowsAsync<IOException>(async () =>
                await csvEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("pipe-read-failed", csvEx.Message);
            await csvEnum.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, csvPipe.CompleteCalls);
        }

        // 4. Stream-backed typed enumerators preserve primary read failures when stream cleanup also faults, while surfacing cleanup-only errors.
        {
            using var fwDualFailStream = new FaultInjectingCleanupStream(failRead: true, payload: null);
            await using var fwDualEnum = FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                fwDualFailStream,
                leaveOpen: false,
                cancellationToken: ct).GetAsyncEnumerator(ct);
            var fwDualEx = await Assert.ThrowsAsync<IOException>(async () =>
                await fwDualEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-read-failed", fwDualEx.Message);

            using var fwCleanupFailStream = new FaultInjectingCleanupStream(failRead: false, payload: "Al\n"u8.ToArray());
            await using var fwCleanupEnum = FixedWidth.DeserializeRecordsAsync<GeneratedPipeNameRecord>(
                fwCleanupFailStream,
                leaveOpen: false,
                cancellationToken: ct).GetAsyncEnumerator(ct);
            Assert.True(await fwCleanupEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("Al", fwCleanupEnum.Current.Name);
            var fwCleanupEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await fwCleanupEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-dispose-failed", fwCleanupEx.Message);

            using var csvDualFailStream = new FaultInjectingCleanupStream(failRead: true, payload: null);
            await using var csvDualEnum = Csv.Read<CoveragePerson>()
                .FromStreamAsync(csvDualFailStream, leaveOpen: false, cancellationToken: ct)
                .GetAsyncEnumerator(ct);
            var csvDualEx = await Assert.ThrowsAsync<IOException>(async () =>
                await csvDualEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-read-failed", csvDualEx.Message);

            using var csvCleanupFailStream = new FaultInjectingCleanupStream(failRead: false, payload: "Name,Age\nAl,30\n"u8.ToArray());
            await using var csvCleanupEnum = Csv.Read<CoveragePerson>()
                .FromStreamAsync(csvCleanupFailStream, leaveOpen: false, cancellationToken: ct)
                .GetAsyncEnumerator(ct);
            Assert.True(await csvCleanupEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("Al", csvCleanupEnum.Current.Name);
            var csvCleanupEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await csvCleanupEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-dispose-failed", csvCleanupEx.Message);

            using var jsonlDualFailStream = new FaultInjectingCleanupStream(failRead: true, payload: null);
            await using var jsonlDualEnum = Jsonl.Read<CoveragePerson>()
                .FromStreamAsync(jsonlDualFailStream, leaveOpen: false, cancellationToken: ct)
                .GetAsyncEnumerator(ct);
            var jsonlDualEx = await Assert.ThrowsAsync<IOException>(async () =>
                await jsonlDualEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-read-failed", jsonlDualEx.Message);

            using var jsonlCleanupFailStream = new FaultInjectingCleanupStream(failRead: false, payload: "{\"Name\":\"Al\",\"Age\":30}\n"u8.ToArray());
            await using var jsonlCleanupEnum = Jsonl.Read<CoveragePerson>()
                .FromStreamAsync(jsonlCleanupFailStream, leaveOpen: false, cancellationToken: ct)
                .GetAsyncEnumerator(ct);
            Assert.True(await jsonlCleanupEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("Al", jsonlCleanupEnum.Current.Name);
            var jsonlCleanupEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await jsonlCleanupEnum.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("stream-dispose-failed", jsonlCleanupEx.Message);
        }
    }

    private sealed class FaultInjectingCleanupStream(bool failRead, byte[]? payload) : Stream
    {
        private int offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => offset;
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (failRead)
            {
                return ValueTask.FromException<int>(new IOException("stream-read-failed"));
            }

            if (payload is null || offset >= payload.Length)
            {
                return ValueTask.FromResult(0);
            }

            int toCopy = Math.Min(buffer.Length, payload.Length - offset);
            payload.AsSpan(offset, toCopy).CopyTo(buffer.Span);
            offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask DisposeAsync()
            => ValueTask.FromException(new InvalidOperationException("stream-dispose-failed"));
    }

    private sealed class FaultInjectingAdapterPipeReader(
        byte[]? payload,
        bool failRead,
        bool failAdapterDispose,
        bool failComplete) : PipeReader
    {
        private int completeCalls;

        public int CompleteCalls => Volatile.Read(ref completeCalls);

        public override Stream AsStream(bool leaveOpen = false)
            => new FaultInjectingStream(payload ?? [], failRead, failAdapterDispose);

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null)
        {
            Interlocked.Increment(ref completeCalls);
            if (failComplete)
            {
                throw new InvalidOperationException("complete-failed");
            }
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Interlocked.Increment(ref completeCalls);
            return failComplete
                ? ValueTask.FromException(new InvalidOperationException("complete-failed"))
                : ValueTask.CompletedTask;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        private sealed class FaultInjectingStream(byte[] payload, bool failRead, bool failAdapterDispose) : Stream
        {
            private int offset;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => offset;
                set => throw new NotSupportedException();
            }

            public override void Flush() => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
                => throw new NotSupportedException();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (failRead)
                {
                    return ValueTask.FromException<int>(new IOException("read-failed"));
                }

                int remaining = payload.Length - offset;
                if (remaining <= 0)
                {
                    return ValueTask.FromResult(0);
                }

                int toCopy = Math.Min(remaining, buffer.Length);
                payload.AsSpan(offset, toCopy).CopyTo(buffer.Span);
                offset += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override ValueTask DisposeAsync()
                => failAdapterDispose
                    ? ValueTask.FromException(new InvalidOperationException("adapter-dispose-failed"))
                    : ValueTask.CompletedTask;
        }
    }

    private sealed class SequenceDualFailurePipeReader : PipeReader
    {
        private int completeCalls;

        public int CompleteCalls => Volatile.Read(ref completeCalls);

        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null)
        {
            Interlocked.Increment(ref completeCalls);
            throw new InvalidOperationException("complete-failed");
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Interlocked.Increment(ref completeCalls);
            return ValueTask.FromException(new InvalidOperationException("complete-failed"));
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ReadResult>(new IOException("pipe-read-failed"));

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }

    private sealed class DecoderOnlyUtf8Encoding : UTF8Encoding
    {
        public override ReadOnlySpan<byte> Preamble => throw new NotSupportedException("decoder-only");
        public override byte[] GetPreamble() => throw new NotSupportedException("decoder-only");
    }

    private sealed class ThrowingPreambleEncoding : UTF8Encoding
    {
        public override ReadOnlySpan<byte> Preamble => throw new InvalidOperationException("preamble-unavailable");
        public override byte[] GetPreamble() => throw new InvalidOperationException("preamble-unavailable");
    }
}
