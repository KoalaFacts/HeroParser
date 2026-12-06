using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Xml.Linq;
using HeroParser.Excels.Core;
using HeroParser.Excels.Writing;
using HeroParser.Excels.Xlsx;
using Xunit;

namespace HeroParser.Tests.Excel;

[Trait("Category", "Unit")]
public class ExcelCellValueWriterTests
{
    private static readonly XNamespace SheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private sealed class CustomFormattable(string text) : ISpanFormattable
    {
        public string ToString(string? format, IFormatProvider? formatProvider) => text;

        public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            if (text.AsSpan().TryCopyTo(destination))
            {
                charsWritten = text.Length;
                return true;
            }
            charsWritten = 0;
            return false;
        }
    }

    [Fact]
    public void WriteCellValue_PreservesPrecisionForDatesLargeIntsAndSpecialValues()
    {
        var cellWriter = default(ExcelCellValueWriter);
        var options = new ExcelWriteOptions { Culture = CultureInfo.InvariantCulture, NullValue = "NULL" };

        using var stream = new MemoryStream();
        using (var writer = new XlsxWriter(stream, leaveOpen: true))
        {
            using var sheet = writer.StartSheet("Values");
            sheet.StartRow(1);
            cellWriter.WriteCellValue(sheet, 1, new DateTime(1899, 12, 31), null, options, null);
            cellWriter.WriteCellValue(sheet, 2, new DateTime(2026, 3, 1, 10, 20, 30, 123), null, options, null);
            cellWriter.WriteCellValue(sheet, 3, 999_999_999_999_999L, null, options, null);
            cellWriter.WriteCellValue(sheet, 4, 1_000_000_000_000_000L, null, options, null);
            cellWriter.WriteCellValue(sheet, 5, 123.4567890123456789m, null, options, null);
            cellWriter.WriteCellValue(sheet, 6, Half.NaN, null, options, null);
            cellWriter.WriteCellValue(sheet, 7, new byte[] { 1, 2, 3 }, null, options, null);
            cellWriter.WriteCellValue(sheet, 8, new Uri("https://example.com/test"), null, options, null);
            cellWriter.WriteCellValue(sheet, 9, new CustomFormattable("custom-span"), null, options, null);
            cellWriter.WriteCellValue(sheet, 10, BigInteger.Parse("123456789012345678901234567890"), null, options, null);
            cellWriter.WriteCellValue(sheet, 11, "NULL", null, options, null);
            sheet.EndRow();
            sheet.Close();
        }

        stream.Position = 0;
        using var workbook = new XlsxReader(stream, leaveOpen: true);
        using var sheetReader = workbook.OpenSheet(workbook.Workbook.Sheets[0]);
        var row = sheetReader.ReadNextRow();
        Assert.NotNull(row);

        Assert.Equal("1899-12-31T00:00:00.0000000", row[0]);
        Assert.Equal("2026-03-01T10:20:30.1230000", row[1]);
        Assert.Equal("999999999999999", row[2]);
        Assert.Equal("1000000000000000", row[3]);
        Assert.Equal("123.4567890123456789", row[4]);
        Assert.Equal("NaN", row[5]);
        Assert.Equal("AQID", row[6]);
        Assert.Equal("https://example.com/test", row[7]);
        Assert.Equal("custom-span", row[8]);
        Assert.Equal("123456789012345678901234567890", row[9]);
        Assert.Equal("", row[10]);

        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var sheetStream = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var sheetDoc = XDocument.Load(sheetStream);
        var typesByRef = sheetDoc.Descendants(SheetNs + "c")
            .ToDictionary(c => c.Attribute("r")!.Value, c => c.Attribute("t")?.Value);

        Assert.Null(typesByRef["C1"]); // exact integer fits in double
        Assert.Contains(typesByRef["D1"], new[] { "s", "inlineStr" }); // >15 digits written as text
    }
}
