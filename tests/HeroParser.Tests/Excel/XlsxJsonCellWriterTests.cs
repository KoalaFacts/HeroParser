using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using HeroParser.Excels.Xlsx;
using Xunit;

namespace HeroParser.Tests.Excel;

[Trait("Category", "Unit")]
public class XlsxJsonCellWriterTests
{
    private static readonly XNamespace SheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public void WriteCell_WritesPrimitiveAndComplexJsonTypesCorrectly()
    {
        using var stream = new MemoryStream();
        using (var writer = new XlsxWriter(stream, leaveOpen: true))
        {
            using var sheet = writer.StartSheet("Data");
            var cellWriter = new XlsxJsonCellWriter(sheet);
            using var doc = JsonDocument.Parse("""
                {
                  "intExact": 999999999999999,
                  "intOverflow": 1000000000000000,
                  "negZero": -0,
                  "decExact": 12.345,
                  "decLossy": 0.12345678901234567,
                  "subnormal": 1e-320,
                  "flagTrue": true,
                  "flagFalse": false,
                  "emptyNull": null,
                  "text": "hello",
                  "nested": {"a": 1}
                }
                """);

            var root = doc.RootElement;
            sheet.StartRow(1);
            int col = 1;
            foreach (var prop in root.EnumerateObject())
            {
                cellWriter.WriteCell(col++, prop.Value);
            }
            sheet.EndRow();
            sheet.Close();
        }

        stream.Position = 0;
        using (var workbook = new XlsxReader(stream, leaveOpen: true))
        {
            using var sheetReader = workbook.OpenSheet(workbook.Workbook.Sheets[0]);
            var row = sheetReader.ReadNextRow();
            Assert.NotNull(row);

            Assert.Equal("999999999999999", row[0]);
            Assert.Equal("1000000000000000", row[1]);
            Assert.Equal("-0", row[2]);
            Assert.Equal("12.345", row[3]);
            Assert.Equal("0.12345678901234567", row[4]);
            Assert.Equal("1e-320", row[5]);
            Assert.Equal("TRUE", row[6]);
            Assert.Equal("FALSE", row[7]);
            Assert.Equal("", row[8]);
            Assert.Equal("hello", row[9]);
            Assert.Equal("""{"a": 1}""", row[10]);
        }

        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var sheetStream = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var sheetDoc = XDocument.Load(sheetStream);
        var cells = sheetDoc.Descendants(SheetNs + "c")
            .ToDictionary(c => c.Attribute("r")!.Value, c => c.Attribute("t")?.Value);

        Assert.Null(cells["A1"]);
        Assert.Null(cells["D1"]);
        Assert.Contains(cells["B1"], new[] { "s", "inlineStr" });
        Assert.Contains(cells["C1"], new[] { "s", "inlineStr" });
        Assert.Contains(cells["E1"], new[] { "s", "inlineStr" });
        Assert.Contains(cells["F1"], new[] { "s", "inlineStr" });
        Assert.Contains(cells["J1"], new[] { "s", "inlineStr" });
        Assert.Contains(cells["K1"], new[] { "s", "inlineStr" });
        Assert.Equal("b", cells["G1"]);
        Assert.Equal("b", cells["H1"]);
    }

    [Theory]
    [InlineData("0", true, 0d)]
    [InlineData("-999999999999999", true, -999999999999999d)]
    [InlineData("1000000000000000", false, 0d)]
    [InlineData("-0", false, 0d)]
    [InlineData("1.5e2", true, 150d)]
    [InlineData("0.12345678901234567", false, 0d)]
    [InlineData("1e500", false, 0d)]
    [InlineData("1e-320", false, 0d)]
    public void TryGetLosslessExcelNumber_PreservesOnlyLosslessNumbers(string jsonLiteral, bool expectedSuccess, double expectedValue)
    {
        using var doc = JsonDocument.Parse(jsonLiteral);
        bool actual = XlsxJsonCellWriter.TryGetLosslessExcelNumber(doc.RootElement, out double number);

        Assert.Equal(expectedSuccess, actual);
        if (expectedSuccess)
        {
            Assert.Equal(expectedValue, number);
        }
    }

    [Theory]
    [InlineData("00120.500", "1205", 2L, false, false)]
    [InlineData("-0.00450", "45", -3L, false, true)]
    [InlineData("0.000", "", 0L, true, false)]
    [InlineData("-0.0e5", "", 0L, true, true)]
    [InlineData("+1.25e-2", "125", -2L, false, false)]
    public void TryCanonicalizeDecimalNumber_NormalizesSignificandAndExponent(
        string input,
        string expectedDigits,
        long expectedExp,
        bool expectedZero,
        bool expectedNegative)
    {
        Span<char> buffer = stackalloc char[15];
        bool ok = XlsxJsonCellWriter.TryCanonicalizeDecimalNumber(
            input.AsSpan(),
            buffer,
            out int len,
            out long exp10,
            out bool isZero,
            out bool isNegative);

        Assert.True(ok);
        Assert.Equal(expectedDigits, buffer[..len].ToString());
        Assert.Equal(expectedExp, exp10);
        Assert.Equal(expectedZero, isZero);
        Assert.Equal(expectedNegative, isNegative);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2.3")]
    [InlineData("12e")]
    [InlineData("12x")]
    [InlineData("10e9223372036854775807")]
    [InlineData("1e9223372036854775808")]
    public void TryCanonicalizeDecimalNumber_InvalidOrOverflow_ReturnsFalse(string input)
    {
        Span<char> buffer = stackalloc char[15];
        bool ok = XlsxJsonCellWriter.TryCanonicalizeDecimalNumber(
            input.AsSpan(),
            buffer,
            out _,
            out _,
            out _,
            out _);

        Assert.False(ok);
    }
}
