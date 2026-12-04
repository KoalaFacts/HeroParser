using System.Data;
using System.Globalization;
using System.Text;
using HeroParser.Conversion;
using HeroParser.Excels.Core;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Writing;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Writing;
using HeroParser.Mapping;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Mapping;
using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class V3Phase2Tests
{
    public sealed class Phase2Record
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Amount { get; set; }
    }

    private sealed class CustomTabularMapSource : ITabularReadMapSource<Phase2Record>, ITabularWriteMapSource<Phase2Record>
    {
        public TabularRecordDescriptor<Phase2Record> BuildReadDescriptor()
        {
            static void SetId(ref Phase2Record r, ReadOnlySpan<char> value, CultureInfo culture)
                => r.Id = int.Parse(value, culture);

            static void SetName(ref Phase2Record r, ReadOnlySpan<char> value, CultureInfo culture)
                => r.Name = value.ToString();

            static void SetAmount(ref Phase2Record r, ReadOnlySpan<char> value, CultureInfo culture)
                => r.Amount = decimal.Parse(value, culture);

            TabularPropertyDescriptor<Phase2Record>[] props =
            [
                new("Code", -1, SetId),
                new("Title", -1, SetName),
                new("Total", -1, SetAmount)
            ];
            return new TabularRecordDescriptor<Phase2Record>(props, static () => new Phase2Record());
        }

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Test custom map source")]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Test custom map source")]
        public TabularWriteColumn<Phase2Record>[] BuildWriteColumns() =>
        [
            new("Id", typeof(int), "Code", null, null, static r => r.Id),
            new("Name", typeof(string), "Title", null, null, static r => r.Name),
            new("Amount", typeof(decimal), "Total", null, "F2", static r => r.Amount)
        ];
    }

    private static DataTable CreateSampleTable()
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("Name", typeof(string));
        table.Rows.Add(1, "Alice");
        table.Rows.Add(2, "Bob");
        return table;
    }

    private static async IAsyncEnumerable<Phase2Record> CreateRecordsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return new Phase2Record { Id = 1, Name = "Alpha", Amount = 12.50m };
        cancellationToken.ThrowIfCancellationRequested();
        yield return new Phase2Record { Id = 2, Name = "Beta", Amount = 34.75m };
    }

    [Fact]
    public async Task CsvAsyncStreamWriter_EmitsEncodingPreamble_AndRoundTripsUtf16Async()
    {
        var ct = TestContext.Current.CancellationToken;
        Phase2Record[] records =
        [
            new() { Id = 1, Name = "Alpha", Amount = 12.50m },
            new() { Id = 2, Name = "Beta", Amount = 34.75m }
        ];

        // 1. IEnumerable -> ToStreamAsync with Encoding.Unicode emits UTF-16 LE BOM [0xFF, 0xFE]
        using var msSync = new MemoryStream();
        await Csv.Write<Phase2Record>().WithEncoding(Encoding.Unicode).ToStreamAsync(msSync, records, cancellationToken: ct);
        byte[] syncBytes = msSync.ToArray();
        Assert.True(syncBytes.AsSpan().StartsWith(Encoding.Unicode.Preamble));

        msSync.Position = 0;
        using var syncStreamReader = new StreamReader(msSync, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string syncDecoded = await syncStreamReader.ReadToEndAsync(ct);
        Assert.Equal(Encoding.Unicode, syncStreamReader.CurrentEncoding);
        List<Phase2Record> syncBack =
        [
            .. Csv.Read<Phase2Record>()
                .Map(r => r.Id)
                .Map(r => r.Name)
                .Map(r => r.Amount)
                .FromText(syncDecoded)
        ];
        Assert.Equal(2, syncBack.Count);
        Assert.Equal("Alpha", syncBack[0].Name);

        // 2. IAsyncEnumerable -> ToStreamAsync with Encoding.Unicode emits UTF-16 LE BOM
        using var msAsync = new MemoryStream();
        await Csv.Write<Phase2Record>().WithEncoding(Encoding.Unicode).ToStreamAsync(msAsync, CreateRecordsAsync(ct), cancellationToken: ct);
        byte[] asyncBytes = msAsync.ToArray();
        Assert.True(asyncBytes.AsSpan().StartsWith(Encoding.Unicode.Preamble));
        Assert.Equal(syncBytes, asyncBytes);

        // 3. ToFileAsync with Encoding.Unicode writes BOM to file and BOM-aware StreamReader detects Unicode automatically
        string tempFile = Path.Combine(Path.GetTempPath(), $"hero-v3-bom-{Guid.NewGuid():N}.csv");
        try
        {
            await Csv.Write<Phase2Record>().WithEncoding(Encoding.Unicode).ToFileAsync(tempFile, CreateRecordsAsync(ct), ct);
            byte[] fileBytes = await File.ReadAllBytesAsync(tempFile, ct);
            Assert.True(fileBytes.AsSpan().StartsWith(Encoding.Unicode.Preamble));
            using var bomReader = new StreamReader(tempFile, detectEncodingFromByteOrderMarks: true);
            string decodedText = await bomReader.ReadToEndAsync(ct);
            Assert.Equal(Encoding.Unicode, bomReader.CurrentEncoding);
            List<Phase2Record> fileBack =
            [
                .. Csv.Read<Phase2Record>()
                    .Map(r => r.Id)
                    .Map(r => r.Name)
                    .Map(r => r.Amount)
                    .FromText(decodedText)
            ];
            Assert.Equal(2, fileBack.Count);
            Assert.Equal("Beta", fileBack[1].Name);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }

        // 4. UTF8Encoding(false) emits no BOM
        using var msNoBom = new MemoryStream();
        await Csv.Write<Phase2Record>()
            .WithEncoding(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            .ToStreamAsync(msNoBom, records, cancellationToken: ct);
        byte[] noBomBytes = msNoBom.ToArray();
        Assert.False(noBomBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));

        // 5. Empty writer FlushAsync with Encoding.Unicode is a no-op (0 bytes), while writing data emits BOM first
        using var emptyUtf16Stream = new MemoryStream();
        await using (var rawWriter = new CsvAsyncStreamWriter(emptyUtf16Stream, encoding: Encoding.Unicode, leaveOpen: true))
        {
            await rawWriter.FlushAsync(ct);
            Assert.Empty(emptyUtf16Stream.ToArray());
            await rawWriter.WriteFieldAsync("A", ct);
            await rawWriter.EndRowAsync(ct);
            await rawWriter.FlushAsync(ct);
        }
        byte[] writtenUtf16 = emptyUtf16Stream.ToArray();
        Assert.True(writtenUtf16.AsSpan().StartsWith(Encoding.Unicode.Preamble));
        Assert.Equal("A\r\n", Encoding.Unicode.GetString(writtenUtf16.AsSpan(Encoding.Unicode.Preamble.Length)));

        // 6. Empty writer FlushAsync with UTF8Encoding(false) emits 0 bytes
        using var emptyNoBomStream = new MemoryStream();
        await using (var rawNoBom = new CsvAsyncStreamWriter(emptyNoBomStream, encoding: new UTF8Encoding(false), leaveOpen: true))
        {
            await rawNoBom.FlushAsync(ct);
        }
        Assert.Empty(emptyNoBomStream.ToArray());
    }

    [Fact]
    public async Task WriteFromDataReader_AllFormats_DestinationFirst_AndOptionsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var table = CreateSampleTable();

        // CSV: TextWriter & Stream sync/async, honoring CsvWriteOptions.WriteHeader = false
        using var csvSw = new StringWriter();
        using (var r = table.CreateDataReader())
            Csv.WriteFromDataReader(csvSw, r, new CsvWriteOptions { NewLine = "\n", WriteHeader = false });
        Assert.Equal("1,Alice\n2,Bob\n", csvSw.ToString());

        using var csvAsyncMs = new MemoryStream();
        await using (var r = table.CreateDataReader())
            await Csv.WriteFromDataReaderAsync(csvAsyncMs, r, new CsvWriteOptions { NewLine = "\n", WriteHeader = false }, leaveOpen: true, cancellationToken: ct);
        Assert.Equal("1,Alice\n2,Bob\n", Encoding.UTF8.GetString(csvAsyncMs.ToArray()).TrimStart('\uFEFF'));

        // FixedWidth: default WriteHeader=false and explicit WriteHeader=true
        FixedWidthFieldDefinition[] fwCols = [new("Id", 4, FieldAlignment.Right, '0'), new("Name", 6)];
        using var fwSwNoHeader = new StringWriter();
        using (var r = table.CreateDataReader())
            FixedWidth.WriteFromDataReader(fwSwNoHeader, r, fwCols, new FixedWidthWriteOptions { NewLine = "\n" });
        Assert.Equal("0001Alice \n0002Bob   \n", fwSwNoHeader.ToString());

        using var fwMsHeader = new MemoryStream();
        await using (var r = table.CreateDataReader())
            await FixedWidth.WriteFromDataReaderAsync(fwMsHeader, r, fwCols, new FixedWidthWriteOptions { NewLine = "\n", WriteHeader = true }, leaveOpen: true, cancellationToken: ct);
        Assert.StartsWith("00IdName  \n0001Alice \n", Encoding.UTF8.GetString(fwMsHeader.ToArray()).TrimStart('\uFEFF'), StringComparison.Ordinal);

        // Excel: ValueTask + WriteFromDataReaderToBytesAsync
        byte[] xlsxBytes;
        await using (var r = table.CreateDataReader())
            xlsxBytes = await HeroParser.Excel.WriteFromDataReaderToBytesAsync(r, sheetName: "Export", cancellationToken: ct);
        using (var xlsxMs = new MemoryStream(xlsxBytes))
        {
            var rows = HeroParser.Excel.Read().FromSheet("Export").FromStream(xlsxMs);
            Assert.Equal(2, rows.Count);
            Assert.Equal("Alice", rows[0][1]);
        }

        // JSONL: destination first
        using var jsonlMs = new MemoryStream();
        await using (var r = table.CreateDataReader())
            await Jsonl.WriteFromDataReaderAsync(jsonlMs, r, new JsonlWriteOptions { NewLine = "\n" }, leaveOpen: true, cancellationToken: ct);
        Assert.Contains("\"Name\":\"Alice\"", Encoding.UTF8.GetString(jsonlMs.ToArray()), StringComparison.Ordinal);

        // HTB: WriteFromDataReaderToBytesAsync
        byte[] htbBytes;
        await using (var r = table.CreateDataReader())
            htbBytes = await HeroParser.Htb.WriteFromDataReaderToBytesAsync(r, cancellationToken: ct);
        using var htbMs = new MemoryStream(htbBytes);
        using var dr = HeroParser.Htb.CreateDataReader(htbMs);
        Assert.True(dr.Read());
        Assert.Equal(1, dr.GetInt32(0));
        Assert.Equal("Alice", dr.GetString(1));
    }

    [Fact]
    public async Task NonGenericWriterBuilders_ExportDataReader_AcrossAllFiveFormatsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var table = CreateSampleTable();
        string tempDir = Path.Combine(Path.GetTempPath(), $"hero-v3-p2-builders-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Csv.Write()
            using (var r = table.CreateDataReader())
                Assert.Equal("Id;Name\n1;Alice\n2;Bob\n", Csv.Write().WithDelimiter(';').WithNewLine("\n").WithMaxRows(2).ToText(r));
            using (var rCap = table.CreateDataReader())
                Assert.Throws<CsvException>(() => Csv.Write().WithMaxRows(1).ToText(rCap));

            string csvFile = Path.Combine(tempDir, "out.csv");
            await using (var r = table.CreateDataReader())
                await Csv.Write().WithoutHeader().WithNewLine("\n").ToFileAsync(csvFile, r, ct);
            Assert.Equal("1,Alice\n2,Bob\n", (await File.ReadAllTextAsync(csvFile, ct)).TrimStart('\uFEFF'));

            // 2. FixedWidth.Write()
            FixedWidthFieldDefinition[] fwCols = [new("Id", 3, FieldAlignment.Right, '0'), new("Name", 5)];
            using (var r = table.CreateDataReader())
            {
                string fwText = FixedWidth.Write().WithHeader().WithNewLine("\n").WithMaxRows(2).ToText(r, fwCols);
                Assert.Equal("0IdName \n001Alice\n002Bob  \n", fwText);
            }
            using (var rCap = table.CreateDataReader())
                Assert.Throws<FixedWidthException>(() => FixedWidth.Write().WithMaxRows(1).ToText(rCap, fwCols));

            using var fwStream = new MemoryStream();
            await using (var r = table.CreateDataReader())
                await FixedWidth.Write().WithoutHeader().WithNewLine("\n").ToStreamAsync(fwStream, r, fwCols, leaveOpen: true, cancellationToken: ct);
            Assert.Equal("001Alice\n002Bob  \n", Encoding.UTF8.GetString(fwStream.ToArray()).TrimStart('\uFEFF'));

            // 3. Excel.Write() (Excel caps cleanly at MaxRows)
            byte[] excelSyncBytes;
            using (var r = table.CreateDataReader())
                excelSyncBytes = HeroParser.Excel.Write().WithSheetName("Report").WithMaxRows(1).ToBytes(r);
            using (var checkExcel = new MemoryStream(excelSyncBytes))
            {
                var excelRows = HeroParser.Excel.Read().FromSheet("Report").FromStream(checkExcel);
                Assert.Single(excelRows);
                Assert.Equal("Alice", excelRows[0][1]);
            }

            string excelFile = Path.Combine(tempDir, "out.xlsx");
            await using (var r = table.CreateDataReader())
                await HeroParser.Excel.Write().WithSheetName("AsyncSheet").ToFileAsync(excelFile, r, ct);
            Assert.Equal("Bob", HeroParser.Excel.Read().FromSheet("AsyncSheet").FromFile(excelFile)[1][1]);

            // 4. Jsonl.Write()
            using (var r = table.CreateDataReader())
            {
                string jText = Jsonl.Write().WithMaxRows(2).WithFinalNewline().ToText(r);
                Assert.Equal("{\"Id\":1,\"Name\":\"Alice\"}\n{\"Id\":2,\"Name\":\"Bob\"}\n", jText);
            }
            using (var rCap = table.CreateDataReader())
                Assert.Throws<JsonlException>(() => Jsonl.Write().WithMaxRows(1).ToText(rCap));

            using var jsonlMs = new MemoryStream();
            await using (var r = table.CreateDataReader())
                await Jsonl.Write().ToStreamAsync(jsonlMs, r, leaveOpen: true, cancellationToken: ct);
            Assert.Contains("\"Name\":\"Bob\"", Encoding.UTF8.GetString(jsonlMs.ToArray()), StringComparison.Ordinal);

            // 5. Htb.Write()
            var explicitSchema = new HtbSchema([new HtbColumn("Id", HtbDataType.Int32, false), new HtbColumn("Name", HtbDataType.String, false)]);
            byte[] htbBytes;
            await using (var r = table.CreateDataReader())
                htbBytes = await HeroParser.Htb.Write().WithSchema(explicitSchema).WithMaxRows(2).ToBytesAsync(r, ct);
            using var checkHtb = new MemoryStream(htbBytes);
            using var htbDr = HeroParser.Htb.CreateDataReader(checkHtb);
            Assert.True(htbDr.Read());
            Assert.Equal("Alice", htbDr.GetString(1));
            Assert.True(htbDr.Read());
            Assert.Equal("Bob", htbDr.GetString(1));
            await using (var rCap = table.CreateDataReader())
                await Assert.ThrowsAsync<HtbException>(async () => await HeroParser.Htb.Write().WithSchema(explicitSchema).WithMaxRows(1).ToBytesAsync(rCap, ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TabularMap_And_CsvMap_WorkInterchangeablyAcrossCsvAndExcel()
    {
        Phase2Record[] input =
        [
            new() { Id = 10, Name = "Widget", Amount = 42.50m },
            new() { Id = 20, Name = "Gadget", Amount = 99.00m }
        ];

        // 1. Format-agnostic TabularMap<T> drives both CSV and Excel write/read
        var tabularMap = new TabularMap<Phase2Record>()
            .Map(r => r.Id, col => col.Name("Item Id"))
            .Map(r => r.Name, col => col.Name("Item Name").NotEmpty())
            .Map(r => r.Amount, col => col.Name("Unit Price").Format("F2"));

        string csvText = Csv.Write<Phase2Record>().WithMap(tabularMap).ToText(input);
        Assert.Contains("Item Id,Item Name,Unit Price", csvText, StringComparison.Ordinal);
        List<Phase2Record> csvBack = [.. Csv.Read<Phase2Record>().WithMap(tabularMap).FromText(csvText)];
        Assert.Equal(2, csvBack.Count);
        Assert.Equal(42.50m, csvBack[0].Amount);

        byte[] xlsxBytes = HeroParser.Excel.Write<Phase2Record>().WithMap(tabularMap).ToBytes(input);
        using (var ms = new MemoryStream(xlsxBytes))
        {
            List<Phase2Record> excelBack = HeroParser.Excel.Read<Phase2Record>().WithMap(tabularMap).FromStream(ms);
            Assert.Equal(2, excelBack.Count);
            Assert.Equal("Gadget", excelBack[1].Name);
            Assert.Equal(99.00m, excelBack[1].Amount);
        }

        // 2. CsvMap<T> inherits TabularMap<T> and works directly with Excel
        var csvMap = new CsvMap<Phase2Record>()
            .Map(r => r.Id, col => col.Name("Item Id"))
            .Map(r => r.Name, col => col.Name("Item Name"))
            .Map(r => r.Amount, col => col.Name("Unit Price").Format("F2"));
        Assert.IsAssignableFrom<TabularMap<Phase2Record>>(csvMap);
        byte[] csvMapExcelBytes = HeroParser.Excel.Write<Phase2Record>().WithMap(csvMap).ToBytes(input);
        using (var ms2 = new MemoryStream(csvMapExcelBytes))
        {
            List<Phase2Record> excelFromCsvMap = HeroParser.Excel.Read<Phase2Record>().WithMap(csvMap).FromStream(ms2);
            Assert.Equal(20, excelFromCsvMap[1].Id);
        }

        // 3. Inline Excel.Read<T>().Map(...) uses TabularColumnBuilder
        using (var ms3 = new MemoryStream(xlsxBytes))
        {
            List<Phase2Record> inlineExcel = HeroParser.Excel.Read<Phase2Record>()
                .Map(r => r.Id, c => c.Name("Item Id"))
                .Map(r => r.Name, c => c.Name("Item Name"))
                .Map(r => r.Amount, c => c.Name("Unit Price"))
                .FromStream(ms3);
            Assert.Equal(2, inlineExcel.Count);
            Assert.Equal("Widget", inlineExcel[0].Name);
        }

        // 4. Custom ITabularReadMapSource<T> and ITabularWriteMapSource<T>
        var customSource = new CustomTabularMapSource();
        byte[] customXlsx = HeroParser.Excel.Write<Phase2Record>().WithMap(customSource).ToBytes(input);
        string customCsv = Csv.Write<Phase2Record>().WithMap(customSource).ToText(input);
        Assert.Contains("Code,Title,Total", customCsv, StringComparison.Ordinal);

        using var ms4 = new MemoryStream(customXlsx);
        List<Phase2Record> customExcelBack = HeroParser.Excel.Read<Phase2Record>().WithMap(customSource).FromStream(ms4);
        Assert.Equal(2, customExcelBack.Count);
        Assert.Equal(42.50m, customExcelBack[0].Amount);
    }

    public sealed class FixedWidthExactHeaderRecord
    {
        [PositionalMap(Start = 0, Length = 2, Alignment = FieldAlignment.Right, PadChar = '0')]
        public int Id { get; set; }

        [PositionalMap(Start = 2, Length = 4)]
        public string Name { get; set; } = "";
    }

    public sealed class FixedWidthNarrowHeaderRecord
    {
        [PositionalMap(Start = 0, Length = 1)]
        public int Id { get; set; }
    }

    [Fact]
    public void FixedWidth_WriteGeneric_WithHeader_AndThrowOnOverflow_AllowsExactWidthHeaderAndRejectsOverflow()
    {
        FixedWidthExactHeaderRecord[] exactRecords =
        [
            new() { Id = 1, Name = "John" },
            new() { Id = 12, Name = "Amy" }
        ];

        string text = FixedWidth.Write<FixedWidthExactHeaderRecord>()
            .WithHeader()
            .ThrowOnOverflow()
            .ToText(exactRecords);

        Assert.Equal("IdName\r\n01John\r\n12Amy \r\n", text);

        var overflowEx = Assert.Throws<FixedWidthException>(() =>
            FixedWidth.Write<FixedWidthNarrowHeaderRecord>()
                .WithHeader()
                .ThrowOnOverflow()
                .ToText([new FixedWidthNarrowHeaderRecord { Id = 1 }]));
        Assert.Equal(FixedWidthErrorCode.FieldOverflow, overflowEx.ErrorCode);
    }

    public sealed class FixedWidthHeaderRecord
    {
        [PositionalMap(Start = 0, Length = 5, Alignment = FieldAlignment.Right, PadChar = '0')]
        public int Id { get; set; }

        [PositionalMap(Start = 5, Length = 8)]
        public string Name { get; set; } = "";
    }

    [Fact]
    public async Task FixedWidth_WriteGeneric_WithHeader_WritesHeaderRowSyncAndAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        FixedWidthHeaderRecord[] records =
        [
            new() { Id = 1, Name = "Alice" },
            new() { Id = 2, Name = "Bob" }
        ];

        // 1. Sync ToText with WithHeader()
        string withHeaderText = FixedWidth.Write<FixedWidthHeaderRecord>()
            .WithHeader()
            .ToText(records);
        string[] lines = withHeaderText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("000IdName    ", lines[0]);
        Assert.Equal("00001Alice   ", lines[1]);
        Assert.Equal("00002Bob     ", lines[2]);

        // 2. Default / WithoutHeader() omits header
        string withoutHeaderText = FixedWidth.Write<FixedWidthHeaderRecord>()
            .WithoutHeader()
            .ToText(records);
        Assert.Equal("00001Alice   \r\n00002Bob     \r\n", withoutHeaderText);

        // 3. Async ToTextAsync(IAsyncEnumerable<T>) with WithHeader()
        static async IAsyncEnumerable<FixedWidthHeaderRecord> StreamRecordsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new FixedWidthHeaderRecord { Id = 1, Name = "Alice" };
            yield return new FixedWidthHeaderRecord { Id = 2, Name = "Bob" };
        }

        string asyncText = await FixedWidth.Write<FixedWidthHeaderRecord>()
            .WithHeader()
            .ToTextAsync(StreamRecordsAsync(ct), ct);
        Assert.Equal(withHeaderText, asyncText);

        // 4. Async ToStreamAsync(Stream, IEnumerable<T>) with WithHeader()
        using var ms = new MemoryStream();
        await FixedWidth.Write<FixedWidthHeaderRecord>()
            .WithHeader()
            .ToStreamAsync(ms, records, leaveOpen: true, cancellationToken: ct);
        ms.Position = 0;
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        Assert.Equal(withHeaderText, await reader.ReadToEndAsync(ct));

        // 5. Header row does not count against WithMaxRows
        string oneRowText = FixedWidth.Write<FixedWidthHeaderRecord>()
            .WithHeader()
            .WithMaxRows(1)
            .ToText([records[0]]);
        Assert.Equal("000IdName    \r\n00001Alice   \r\n", oneRowText);

        // 6. Empty sequence still writes the header row when WithHeader() is set
        string emptyHeaderText = FixedWidth.Write<FixedWidthHeaderRecord>()
            .WithHeader()
            .ToText([]);
        Assert.Equal("000IdName    \r\n", emptyHeaderText);
    }

    [Fact]
    public async Task CsvAsyncStreamWriter_AppendToExistingStream_DoesNotWriteDuplicateBom()
    {
        var ct = TestContext.Current.CancellationToken;
        Phase2Record[] batch1 = [new() { Id = 1, Name = "Alpha", Amount = 12.50m }];
        Phase2Record[] batch2 = [new() { Id = 2, Name = "Beta", Amount = 34.75m }];

        using var ms = new MemoryStream();
        await Csv.Write<Phase2Record>()
            .WithEncoding(Encoding.UTF8)
            .ToStreamAsync(ms, batch1, leaveOpen: true, cancellationToken: ct);

        long afterBatch1Pos = ms.Position;
        Assert.True(afterBatch1Pos > 0);

        await Csv.Write<Phase2Record>()
            .WithEncoding(Encoding.UTF8)
            .WithoutHeader()
            .ToStreamAsync(ms, batch2, leaveOpen: true, cancellationToken: ct);

        byte[] bytes = ms.ToArray();
        byte[] bom = [0xEF, 0xBB, 0xBF];
        Assert.True(bytes.AsSpan().StartsWith(bom));
        Assert.Equal(-1, bytes.AsSpan(bom.Length).IndexOf(bom));

        ms.Position = 0;
        using var streamReader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string combinedCsv = await streamReader.ReadToEndAsync(ct);
        List<Phase2Record> rows =
        [
            .. Csv.Read<Phase2Record>()
                .Map(r => r.Id)
                .Map(r => r.Name)
                .Map(r => r.Amount)
                .FromText(combinedCsv)
        ];

        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows[0].Id);
        Assert.Equal("Alpha", rows[0].Name);
        Assert.Equal(2, rows[1].Id);
        Assert.Equal("Beta", rows[1].Name);
    }
}
