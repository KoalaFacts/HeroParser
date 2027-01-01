using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.SeparatedValues.Reading.Records;
using Xunit;

namespace HeroParser.Tests.Excel;

/// <summary>Files that Excel does not write itself, but that other programs or attackers do.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class XlsxUnusualInputTests
{
    private const string RELATIONSHIPS = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string STRICT_RELATIONSHIPS = "http://purl.oclc.org/ooxml/officeDocument/relationships";

    [Theory]
    [InlineData("<c r=\"A2\" t=\"s\"><v>0</v></c><c r=\"B2\" t=\"s\"><v>0</v></c><c r=\"C2\" t=\"s\"><v>0</v></c>")]
    [InlineData("<c r=\"A2\" t=\"str\"><v> 42\t</v></c><c r=\"B2\" t=\"str\"><v> 42\t</v></c><c r=\"C2\" t=\"str\"><v> 42\t</v></c>")]
    [InlineData("<c r=\"C2\" t=\"str\"><v> 42\t</v></c><c r=\"A2\" t=\"str\"><v> 7 </v></c><c r=\"B2\" t=\"s\"><v>0</v></c><c r=\"A2\" t=\"s\"><v>0</v></c>")]
    public void Read_IntegersWithWhiteSpace_AreParsedAndStringsKeepIt(string cells)
    {
        const string HEADER = "<row r=\"1\"><c t=\"str\"><v> 2024 </v></c><c t=\"str\"><v>Number</v></c><c t=\"str\"><v>Nullable</v></c><c t=\"str\"><v>Small</v></c></row>";
        // A number in scientific notation, as Excel stores small ones, must be read the same way in any row.
        const string SMALL = "<c r=\"D2\"><v>1E-05</v></c>";
        using var reader = OpenSheet(" 42\t", $"{HEADER}<row r=\"2\">{cells}{SMALL}</row>");
        var binder = new XlsxRowBinder<PaddedRecord>(reader, new CsvRecordOptions());

        Assert.True(binder.ReadHeader());
        Assert.True(binder.ReadRow());
        Assert.True(binder.TryBind(out var record, []));

        Assert.Equal(new PaddedRecord { Text = " 42\t", Number = 42, Nullable = 42, Small = 0.00001m }, record);
    }

    [Fact]
    public void ReadNextRow_LongSharedStringInEveryCell_IsNotCopied()
    {
        using var reader = OpenRowOfOneSharedString(new string('a', 1_000_000));

        long before = GC.GetAllocatedBytesForCurrentThread();
        var row = reader.ReadNextRow();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(row);
        Assert.Equal(1_000, row.Length);
        Assert.All(row, cell => Assert.Same(row[0], cell));
        Assert.True(allocated < 10_000_000, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void MoveToNextRow_MoreTextThanARowMayHold_Throws()
    {
        using var reader = OpenRowOfOneSharedString(new string('a', 1_000_000));

        Assert.Throws<ExcelException>(() => reader.MoveToNextRow(forBinding: true));
    }

    [Fact]
    public void CreateRow_MoreTextThanARowMayHold_Throws()
    {
        // Types without a generated binder are bound from strings.
        string[] cells = [.. Enumerable.Repeat(new string('a', 1_000_000), 1_000)];

        Assert.Throws<ExcelException>(() => { new XlsxRowAdapter().CreateRow(cells, 1); });
    }

    [Fact]
    public void ReadTag_VeryLongTagInSmallPieces_IsScannedInLinearTime()
    {
        byte[] document = Encoding.UTF8.GetBytes($"<a b=\"{new string('x', 20_000_000)}\"></a>");
        using var reader = new XlsxXmlReader(new SmallReadStream(document, 1_000), long.MaxValue);

        // Scanning from the start after every piece would read 200 GB.
        var time = Stopwatch.StartNew();
        Assert.True(reader.ReadTag());
        Assert.True(reader.TryGetAttribute("b"u8, out var value));
        Assert.Equal(20_000_000, value.Length);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(20), $"Took {time.Elapsed}.");
    }

    [Theory]
    // Another prefix for the same namespace on an element that is closed again, or next to the one in use.
    [InlineData($"xmlns:r=\"{RELATIONSHIPS}\"", $"<x:ext xmlns:x=\"{RELATIONSHIPS}\"/>", "r:id")]
    [InlineData($"xmlns:x=\"{RELATIONSHIPS}\" xmlns:r=\"{RELATIONSHIPS}\"", "", "r:id")]
    [InlineData($"xmlns:s=\"{STRICT_RELATIONSHIPS}\" xmlns:r=\"{RELATIONSHIPS}\"", "", "s:id")]
    [InlineData("", "", $"xmlns:q=\"{RELATIONSHIPS}\" q:id")]
    // The usual prefix with another meaning for a while.
    [InlineData($"xmlns:r=\"{RELATIONSHIPS}\"", "<r:ext xmlns:r=\"urn:other\"><sheet name=\"no\" r:id=\"rId1\"/></r:ext>", "r:id")]
    public void Parse_UnusualNamespaceDeclarations_FindsTheSheets(string root, string before, string id)
    {
        using var stream = new MemoryStream();
        using (var output = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(output, "xl/workbook.xml", $"<workbook {root}>{before}<sheets><sheet name=\"A\" {id}=\"rId1\"/><sheet name=\"B\" {id}=\"rId2\"/></sheets></workbook>");
            Add(output, "xl/_rels/workbook.xml.rels", $"""
                <Relationships><Relationship Id="rId1" Type="{RELATIONSHIPS}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="{RELATIONSHIPS}/worksheet" Target="worksheets/sheet2.xml"/></Relationships>
                """);
        }

        using var archive = new ZipArchive(stream);
        Assert.Equal(["A", "B"], XlsxWorkbook.Parse(archive).Sheets.Select(sheet => sheet.Name));
    }

    private static XlsxSheetReader OpenRowOfOneSharedString(string text)
        => OpenSheet(text, $"<row>{string.Concat(Enumerable.Repeat("<c t=\"s\"><v>0</v></c>", 1_000))}</row>");

    private static XlsxSheetReader OpenSheet(string sharedString, string rows)
    {
        var sharedStrings = XlsxSharedStrings.Parse(new MemoryStream(Encoding.UTF8.GetBytes($"<sst><si><t>{sharedString}</t></si></sst>")));
        var sheet = new MemoryStream(Encoding.UTF8.GetBytes($"<worksheet><sheetData>{rows}</sheetData></worksheet>"));
        return new XlsxSheetReader(sheet, sharedStrings, XlsxStylesheet.Parse(null));
    }

    private static void Add(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(content);
    }

    private sealed class SmallReadStream(byte[] content, int size) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, size));
    }
}

[GenerateBinder]
public record PaddedRecord
{
    [TabularMap(Name = " 2024 ")]
    public string Text { get; set; } = "";
    public int Number { get; set; }
    public long? Nullable { get; set; }
    public decimal Small { get; set; }
}
