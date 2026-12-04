using System.Data;
using System.IO.Compression;
using System.Text;
using HeroParser.Conversion;
using HeroParser.FixedWidths;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.SeparatedValues.Writing;
using Xunit;
using HtbApi = HeroParser.Htb;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class V3Phase4Tests
{
    private sealed class NonSeekableReadStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) => base.Dispose(disposing);
    }

    private sealed class TrackCloseMemoryStream : MemoryStream
    {
        public bool WasDisposed { get; private set; }

        public TrackCloseMemoryStream()
        {
        }

        public TrackCloseMemoryStream(byte[] buffer)
            : base(buffer)
        {
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void CsvToHtbConverter_InferSchema_HeaderedTypedColumns_RoundTrips()
    {
        const string csv =
            "Id,Amount,Active,CreatedDate,Note\r\n" +
            "1,12.50,true,2026-01-15,alpha\r\n" +
            "2,,false,2026-01-16,beta\r\n";

        using var htbStream = new TrackCloseMemoryStream();
        CsvToHtbConverter.Convert(csv, htbStream);

        Assert.False(htbStream.WasDisposed);
        Assert.True(htbStream.CanWrite);

        htbStream.Position = 0;
        using var dataReader = HtbApi.CreateDataReader(htbStream, leaveOpen: true);
        Assert.Equal(5, dataReader.FieldCount);
        Assert.Equal(typeof(int), dataReader.GetFieldType(0));
        Assert.Equal(typeof(decimal), dataReader.GetFieldType(1));
        Assert.Equal(typeof(bool), dataReader.GetFieldType(2));
        Assert.Equal(typeof(DateOnly), dataReader.GetFieldType(3));
        Assert.Equal(typeof(string), dataReader.GetFieldType(4));

        Assert.True(dataReader.Read());
        Assert.Equal(1, dataReader.GetInt32(0));
        Assert.Equal(12.50m, dataReader.GetDecimal(1));
        Assert.True(dataReader.GetBoolean(2));
        Assert.Equal(new DateOnly(2026, 1, 15), dataReader.GetValue(3));
        Assert.Equal("alpha", dataReader.GetString(4));

        Assert.True(dataReader.Read());
        Assert.Equal(2, dataReader.GetInt32(0));
        Assert.True(dataReader.IsDBNull(1));
        Assert.False(dataReader.GetBoolean(2));
        Assert.Equal(new DateOnly(2026, 1, 16), dataReader.GetValue(3));
        Assert.Equal("beta", dataReader.GetString(4));

        Assert.False(dataReader.Read());

        htbStream.Position = 0;
        using var csvOut = new StringWriter();
        HtbToCsvConverter.Convert(htbStream, csvOut, new HtbToCsvOptions { NewLine = "\n" });
        Assert.Equal("Id,Amount,Active,CreatedDate,Note\n1,12.50,True,2026-01-15,alpha\n2,,False,2026-01-16,beta\n", csvOut.ToString());
    }

    [Fact]
    public void CsvToHtbConverter_InferSchema_HeaderlessAndDuplicateBlankHeaders_UseOrdinalMapping()
    {
        const string headerlessCsv = "10,hello\n20,world\n";
        using (var htbStream = new MemoryStream())
        {
            CsvToHtbConverter.Convert(headerlessCsv, htbStream, new CsvToHtbOptions { HasHeaderRow = false });
            htbStream.Position = 0;
            using var reader = HtbApi.CreateDataReader(htbStream);
            Assert.Equal("Col1", reader.GetName(0));
            Assert.Equal("Col2", reader.GetName(1));
            Assert.Equal(typeof(string), reader.GetFieldType(0));
            Assert.True(reader.Read());
            Assert.Equal("10", reader.GetString(0));
            Assert.Equal("hello", reader.GetString(1));
            Assert.True(reader.Read());
            Assert.Equal("20", reader.GetString(0));
            Assert.Equal("world", reader.GetString(1));
            Assert.False(reader.Read());
        }

        const string dupBlankCsv = "Dup,Dup,\n1,2,x\n3,4,y\n";
        using (var htbStream = new MemoryStream())
        {
            CsvToHtbConverter.Convert(dupBlankCsv, htbStream);
            htbStream.Position = 0;
            using var reader = HtbApi.CreateDataReader(htbStream);
            Assert.Equal("Dup", reader.GetName(0));
            Assert.Equal("Dup", reader.GetName(1));
            Assert.Equal("Col3", reader.GetName(2));
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(2, reader.GetInt32(1));
            Assert.Equal("x", reader.GetString(2));
        }
    }

    [Fact]
    public void CsvToHtbConverter_InferSchema_EmptyCsv_ThrowsHtbSerializationError()
    {
        using var outStream = new MemoryStream();
        var ex = Assert.Throws<HtbException>(() => CsvToHtbConverter.Convert("", outStream));
        Assert.Equal(HtbErrorCode.SerializationError, ex.ErrorCode);

        var headerlessEx = Assert.Throws<HtbException>(() =>
            CsvToHtbConverter.Convert("", outStream, new CsvToHtbOptions { HasHeaderRow = false }));
        Assert.Equal(HtbErrorCode.SerializationError, headerlessEx.ErrorCode);
    }

    [Fact]
    public void CsvToHtbConverter_InferSchema_ConvertFileAndFacade_SupportsPlainAndCompressedFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"hp-v3p4-htb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string csvPath = Path.Combine(dir, "plain.csv");
            string htbPath = Path.Combine(dir, "plain.htb");
            File.WriteAllText(csvPath, "Id,Score\n1,9.5\n2,8.25\n", Encoding.UTF8);

            HtbApi.ConvertFromCsv(csvPath, htbPath);
            using (var dr = HtbApi.CreateDataReader(htbPath))
            {
                Assert.True(dr.Read());
                Assert.Equal(1, dr.GetInt32(0));
                Assert.Equal(9.5m, dr.GetDecimal(1));
                Assert.True(dr.Read());
                Assert.Equal(2, dr.GetInt32(0));
                Assert.Equal(8.25m, dr.GetDecimal(1));
                Assert.False(dr.Read());
            }

            foreach (string ext in (string[])[".gz", ".br"])
            {
                string compressedCsv = Path.Combine(dir, $"input.csv{ext}");
                string compressedHtb = Path.Combine(dir, $"output.htb{ext}");
                string roundTripCsv = Path.Combine(dir, $"roundtrip.csv{ext}");

                using (var fs = File.Create(compressedCsv))
                using (Stream compressor = ext == ".gz"
                    ? new GZipStream(fs, CompressionMode.Compress)
                    : new BrotliStream(fs, CompressionMode.Compress))
                {
                    compressor.Write(Encoding.UTF8.GetBytes("Name,Count\nAlice,3\nBob,7\n"));
                }

                CsvToHtbConverter.ConvertFile(compressedCsv, compressedHtb);
                HtbApi.ConvertToCsv(compressedHtb, roundTripCsv, new HtbToCsvOptions { NewLine = "\n" });

                using var fsRead = File.OpenRead(roundTripCsv);
                using Stream decompressor = ext == ".gz"
                    ? new GZipStream(fsRead, CompressionMode.Decompress)
                    : new BrotliStream(fsRead, CompressionMode.Decompress);
                using var sr = new StreamReader(decompressor, Encoding.UTF8);
                Assert.Equal("Name,Count\nAlice,3\nBob,7\n", sr.ReadToEnd());
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvToHtbAndHtbToCsv_ConvertAsync_ValueTask_SeekableNonSeekableAndHeaderless()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] csvBytes = Encoding.UTF8.GetBytes("Code,Active\n100,true\n200,false\n");

        // 1. Seekable stream via Htb.ConvertFromCsvAsync (returns ValueTask)
        using var seekableIn = new TrackCloseMemoryStream(csvBytes);
        using var htbOut = new TrackCloseMemoryStream();
        ValueTask convertTask = HtbApi.ConvertFromCsvAsync(seekableIn, htbOut, cancellationToken: ct);
        await convertTask;
        Assert.False(seekableIn.WasDisposed);
        Assert.False(htbOut.WasDisposed);

        // 2. Non-seekable stream via CsvToHtbConverter.ConvertAsync (buffers prefix for inference safely)
        using var rawBacking = new MemoryStream(csvBytes);
        using var nonSeekableIn = new NonSeekableReadStream(rawBacking);
        using var nonSeekableHtbOut = new TrackCloseMemoryStream();
        await CsvToHtbConverter.ConvertAsync(nonSeekableIn, nonSeekableHtbOut, cancellationToken: ct);
        Assert.False(nonSeekableHtbOut.WasDisposed);

        nonSeekableHtbOut.Position = 0;
        using var csvBack = new StringWriter();
        ValueTask toCsvTask = HtbApi.ConvertToCsvAsync(
            nonSeekableHtbOut,
            csvBack,
            new HtbToCsvOptions { NewLine = "\n" },
            ct);
        await toCsvTask;
        Assert.False(nonSeekableHtbOut.WasDisposed);
        Assert.Equal("Code,Active\n100,True\n200,False\n", csvBack.ToString());

        // 3. Headerless non-seekable stream
        byte[] headerlessBytes = Encoding.UTF8.GetBytes("x,1\ny,2\n");
        using var headerlessBacking = new MemoryStream(headerlessBytes);
        using var headerlessStream = new NonSeekableReadStream(headerlessBacking);
        using var headerlessHtb = new MemoryStream();
        await CsvToHtbConverter.ConvertAsync(
            headerlessStream,
            headerlessHtb,
            new CsvToHtbOptions { HasHeaderRow = false },
            ct);

        headerlessHtb.Position = 0;
        using var headerlessReader = HtbApi.CreateDataReader(headerlessHtb);
        Assert.Equal("Col1", headerlessReader.GetName(0));
        Assert.Equal("Col2", headerlessReader.GetName(1));
        Assert.True(await headerlessReader.ReadAsync(ct));
        Assert.Equal("x", headerlessReader.GetString(0));
        Assert.Equal("1", headerlessReader.GetString(1));
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvToFixedWidthConverter_ConvertAsync_MatchesSyncAndLeavesStreamsOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        FixedWidthFieldDefinition[] columns =
        [
            new("Name", 8, FieldAlignment.Left, ' '),
            new("Score", 5, FieldAlignment.Right, '0'),
            new("Tag", 6, FieldAlignment.Center, '.')
        ];

        const string csv = "tag,score,name\nOK,42,Alice\nLONGERTAG,7,Bob\n";
        foreach (bool includeHeader in (bool[])[false, true])
        {
            var opts = new CsvToFixedWidthOptions
            {
                IncludeHeader = includeHeader,
                NewLine = "\n",
                CaseSensitiveHeaders = false
            };

            string expected = CsvToFixedWidthConverter.Convert(csv, columns, opts);

            using var inStream = new TrackCloseMemoryStream(Encoding.UTF8.GetBytes(csv));
            using var outStream = new TrackCloseMemoryStream();
            ValueTask task = CsvToFixedWidthConverter.ConvertAsync(inStream, outStream, columns, opts, ct);
            await task;

            Assert.False(inStream.WasDisposed);
            Assert.False(outStream.WasDisposed);
            string actual = Encoding.UTF8.GetString(outStream.ToArray());
            Assert.Equal(expected, actual);
        }

        // Empty CSV parity with IncludeHeader = true and false
        foreach (bool includeHeader in (bool[])[false, true])
        {
            var opts = new CsvToFixedWidthOptions { IncludeHeader = includeHeader, NewLine = "\n" };
            string expected = CsvToFixedWidthConverter.Convert("", columns, opts);
            using var inStream = new MemoryStream();
            using var outStream = new MemoryStream();
            await CsvToFixedWidthConverter.ConvertAsync(inStream, outStream, columns, opts, ct);
            Assert.Equal(expected, Encoding.UTF8.GetString(outStream.ToArray()));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidthToCsvConverter_ConvertAsync_MatchesSyncAndLeavesStreamsOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        FixedWidthFieldDefinition[] columns =
        [
            new("Id", 5, FieldAlignment.Right, '0'),
            new("Name", 10, FieldAlignment.Left, ' '),
            new("Note", 8, FieldAlignment.Left, ' ')
        ];

        const string fixedWidth =
            "00001Alice     =1+1    \r\n" +
            "\r\n" +
            "00002\"Bob,Jr\"  ok      \n" +
            "00003Short\n";

        foreach (bool includeHeader in (bool[])[false, true])
        {
            var opts = new FixedWidthToCsvOptions
            {
                IncludeHeader = includeHeader,
                NewLine = "\n",
                InjectionProtection = CsvInjectionProtection.EscapeWithQuote
            };

            string expected = FixedWidthToCsvConverter.Convert(fixedWidth, columns, opts);

            using var inStream = new TrackCloseMemoryStream(Encoding.UTF8.GetBytes(fixedWidth));
            using var outStream = new TrackCloseMemoryStream();
            ValueTask task = FixedWidthToCsvConverter.ConvertAsync(inStream, outStream, columns, opts, ct);
            await task;

            Assert.False(inStream.WasDisposed);
            Assert.False(outStream.WasDisposed);
            string actual = Encoding.UTF8.GetString(outStream.ToArray());
            Assert.Equal(expected, actual);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task FixedWidthConverters_ConvertFileAndConvertFileAsync_PlainAndCompressedRoundTrip()
    {
        var ct = TestContext.Current.CancellationToken;
        FixedWidthFieldDefinition[] columns =
        [
            new("Id", 4, FieldAlignment.Right, '0'),
            new("Name", 10, FieldAlignment.Left, ' ')
        ];

        string[] extensions =
        [
            "",
            ".gz",
            ".br",
#if NET11_0_OR_GREATER
            ".zst"
#endif
        ];

        string dir = Path.Combine(Path.GetTempPath(), $"hp-v3p4-fw-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            const string csvInput = "Id,Name\n1,Alice\n22,Bob\n";
            foreach (string ext in extensions)
            {
                string csvPath = Path.Combine(dir, $"source{ext}");
                string syncFwPath = Path.Combine(dir, $"sync.dat{ext}");
                string syncBackCsvPath = Path.Combine(dir, $"sync-back.csv{ext}");
                string asyncFwPath = Path.Combine(dir, $"async.dat{ext}");
                string asyncBackCsvPath = Path.Combine(dir, $"async-back.csv{ext}");

                WritePossiblyCompressedText(csvPath, csvInput, ext);

                var toFwOpts = new CsvToFixedWidthOptions { IncludeHeader = false, NewLine = "\n" };
                var toCsvOpts = new FixedWidthToCsvOptions { IncludeHeader = true, NewLine = "\n" };

                CsvToFixedWidthConverter.ConvertFile(csvPath, syncFwPath, columns, toFwOpts);
                FixedWidthToCsvConverter.ConvertFile(syncFwPath, syncBackCsvPath, columns, toCsvOpts);
                Assert.Equal("Id,Name\n1,Alice\n22,Bob\n", ReadPossiblyCompressedText(syncBackCsvPath, ext));

                await CsvToFixedWidthConverter.ConvertFileAsync(csvPath, asyncFwPath, columns, toFwOpts, ct);
                await FixedWidthToCsvConverter.ConvertFileAsync(asyncFwPath, asyncBackCsvPath, columns, toCsvOpts, ct);
                Assert.Equal("Id,Name\n1,Alice\n22,Bob\n", ReadPossiblyCompressedText(asyncBackCsvPath, ext));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvToHtbConverter_InferSchema_CustomQuoteAndEscape_MatchesSyncAndAsyncAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Custom single-quote without escape (example from Codex review: 'First,Last',Age\nAlice,42\n)
        const string quotedHeaderCsv = "'First,Last',Age\nAlice,42\n'Bob, Jr.',7\n";
        var quoteOptions = new CsvToHtbOptions { Quote = '\'' };

        using var syncQuoteHtb = new MemoryStream();
        CsvToHtbConverter.Convert(quotedHeaderCsv, syncQuoteHtb, quoteOptions);

        using var asyncQuoteCsv = new MemoryStream(Encoding.UTF8.GetBytes(quotedHeaderCsv));
        using var asyncQuoteHtb = new MemoryStream();
        await CsvToHtbConverter.ConvertAsync(asyncQuoteCsv, asyncQuoteHtb, quoteOptions, ct);

        foreach (MemoryStream htb in new[] { syncQuoteHtb, asyncQuoteHtb })
        {
            htb.Position = 0;
            using var reader = HtbApi.CreateDataReader(htb);
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal("First,Last", reader.GetName(0));
            Assert.Equal("Age", reader.GetName(1));
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal("Alice", reader.GetString(0));
            Assert.Equal(42, reader.GetInt32(1));
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal("Bob, Jr.", reader.GetString(0));
            Assert.Equal(7, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync(ct));
        }

        // 2. Custom single-quote AND backslash escape
        const string escapedCsv = "'First,Last',Age\n'O\\'Brien, Alice',42\n";
        var escapeOptions = new CsvToHtbOptions { Quote = '\'', EscapeCharacter = '\\' };

        using var syncEscapeHtb = new MemoryStream();
        CsvToHtbConverter.Convert(escapedCsv, syncEscapeHtb, escapeOptions);

        using var asyncEscapeCsv = new MemoryStream(Encoding.UTF8.GetBytes(escapedCsv));
        using var asyncEscapeHtb = new MemoryStream();
        await CsvToHtbConverter.ConvertAsync(asyncEscapeCsv, asyncEscapeHtb, escapeOptions, ct);

        foreach (MemoryStream htb in new[] { syncEscapeHtb, asyncEscapeHtb })
        {
            htb.Position = 0;
            using var reader = HtbApi.CreateDataReader(htb);
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal("First,Last", reader.GetName(0));
            Assert.Equal("Age", reader.GetName(1));
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal("O'Brien, Alice", reader.GetString(0));
            Assert.Equal(42, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync(ct));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CsvSchemaInference_AutoDelimiterDetection_HonorsCustomQuoteAndEscapeAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Custom single-quote with semicolons inside quotes must detect comma, not semicolon
        const string quotedCsv = "'a;b;c',Age\n'x;y;z',42\n";
        var quoteOpts = new HeroParser.SeparatedValues.Detection.CsvSchemaInferenceOptions { Quote = '\'' };

        var syncResult = HeroParser.SeparatedValues.Detection.CsvSchemaInference.Infer(quotedCsv, quoteOpts);
        using var quoteStream = new MemoryStream(Encoding.UTF8.GetBytes(quotedCsv));
        var asyncResult = await HeroParser.SeparatedValues.Detection.CsvSchemaInference.InferAsync(quoteStream, quoteOpts, ct);

        foreach (var result in new[] { syncResult, asyncResult })
        {
            Assert.Equal(2, result.Columns.Count);
            Assert.Equal("a;b;c", result.Columns[0].Name);
            Assert.Equal(HeroParser.SeparatedValues.Detection.CsvInferredType.String, result.Columns[0].InferredType);
            Assert.Equal("Age", result.Columns[1].Name);
            Assert.Equal(HeroParser.SeparatedValues.Detection.CsvInferredType.Integer, result.Columns[1].InferredType);
        }

        // 2. Custom single-quote + backslash escape must skip escaped quotes before counting delimiters
        const string escapedCsv = "'a\\';b;c',Age\n'x\\';y;z',42\n";
        var escapeOpts = new HeroParser.SeparatedValues.Detection.CsvSchemaInferenceOptions
        {
            Quote = '\'',
            EscapeCharacter = '\\'
        };

        var syncEscaped = HeroParser.SeparatedValues.Detection.CsvSchemaInference.Infer(escapedCsv, escapeOpts);
        using var escapeStream = new MemoryStream(Encoding.UTF8.GetBytes(escapedCsv));
        var asyncEscaped = await HeroParser.SeparatedValues.Detection.CsvSchemaInference.InferAsync(escapeStream, escapeOpts, ct);

        foreach (var result in new[] { syncEscaped, asyncEscaped })
        {
            Assert.Equal(2, result.Columns.Count);
            Assert.Equal("a';b;c", result.Columns[0].Name);
            Assert.Equal(HeroParser.SeparatedValues.Detection.CsvInferredType.String, result.Columns[0].InferredType);
            Assert.Equal("Age", result.Columns[1].Name);
            Assert.Equal(HeroParser.SeparatedValues.Detection.CsvInferredType.Integer, result.Columns[1].InferredType);
        }
    }

    private static void WritePossiblyCompressedText(string path, string content, string ext)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        if (string.IsNullOrEmpty(ext))
        {
            File.WriteAllBytes(path, bytes);
            return;
        }

        using var fs = File.Create(path);
        using Stream compressor = ext switch
        {
            ".gz" => new GZipStream(fs, CompressionMode.Compress),
            ".br" => new BrotliStream(fs, CompressionMode.Compress),
#if NET11_0_OR_GREATER
            ".zst" => new ZstandardStream(fs, CompressionMode.Compress),
#endif
            _ => throw new NotSupportedException(ext)
        };
        compressor.Write(bytes);
    }

    private static string ReadPossiblyCompressedText(string path, string ext)
    {
        if (string.IsNullOrEmpty(ext))
            return File.ReadAllText(path, Encoding.UTF8);

        using var fs = File.OpenRead(path);
        using Stream decompressor = ext switch
        {
            ".gz" => new GZipStream(fs, CompressionMode.Decompress),
            ".br" => new BrotliStream(fs, CompressionMode.Decompress),
#if NET11_0_OR_GREATER
            ".zst" => new ZstandardStream(fs, CompressionMode.Decompress),
#endif
            _ => throw new NotSupportedException(ext)
        };
        using var sr = new StreamReader(decompressor, Encoding.UTF8);
        return sr.ReadToEnd();
    }
}
