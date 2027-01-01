using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using Xunit;

namespace HeroParser.Tests.Excel;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class XlsxPackageWriterTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Parts_OfAnySize_ReadBackThroughZipArchive(bool canSeek)
    {
        int[] sizes = [0, 1, XlsxDeflater.MAX_BLOCK_SIZE, XlsxDeflater.MAX_BLOCK_SIZE + 1, 400_000];
        using var target = new WriteOnlyStream(canSeek);
        using (var package = new XlsxPackageWriter(target, leaveOpen: true))
        {
            foreach (int size in sizes)
            {
                using var part = package.OpenPart($"part{size}.xml");
                part.Write(CreateText(size));
                Assert.Equal(size, part.BytesWritten);
            }
        }

        using var written = new MemoryStream(target.ToArray());
        using var archive = new ZipArchive(written, ZipArchiveMode.Read);
        Assert.Equal(sizes.Length, archive.Entries.Count);
        foreach (int size in sizes)
        {
            // Reading an entry to its end also checks its CRC-32 and sizes.
            var entry = archive.GetEntry($"part{size}.xml")!;
            Assert.Equal(size, entry.Length);
            using var content = new MemoryStream();
            using (var stream = entry.Open())
                stream.CopyTo(content);
            Assert.True(content.ToArray().AsSpan().SequenceEqual(CreateText(size)));
        }
    }

    [Fact]
    public void OpenPart_WhileAnotherIsOpen_Throws()
    {
        using var target = new MemoryStream();
        using var package = new XlsxPackageWriter(target, leaveOpen: true);
        using var part = package.OpenPart("first.xml");

        Assert.Throws<IOException>(() => package.OpenPart("second.xml"));
    }

    [Fact]
    public void WriteEscaped_TextAcrossBlockBoundaries_IsKeptInFull()
    {
        // Every distance to the end of the block, so that each kind of write meets the boundary.
        const string TEXT = "漢字😀 & <text> plain\r\n";
        for (int shift = 0; shift < 60; shift++)
        {
            string padding = new('x', XlsxDeflater.MAX_BLOCK_SIZE - shift);
            using var target = new MemoryStream();
            using (var package = new XlsxPackageWriter(target, leaveOpen: true))
            {
                using var part = package.OpenPart("part.xml");
                part.Write("<t>"u8);
                part.WriteEscaped(padding);
                part.WriteEscaped(TEXT);
                part.Write(1234567890);
                part.Write("</t>"u8);
            }

            using var archive = new ZipArchive(target, ZipArchiveMode.Read);
            using var stream = archive.GetEntry("part.xml")!.Open();
            string text = XDocument.Load(stream).Root!.Value;
            Assert.Equal(padding.Length + TEXT.Length + 10, text.Length);
            Assert.EndsWith(TEXT + "1234567890", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Workbook_WithLongTexts_ReadsBackUnchanged()
    {
        var random = new Random(3);
        var texts = Enumerable.Range(0, 400).Select(i => i + string.Concat(Enumerable.Repeat("é漢😀&a", random.Next(400)))).ToArray();
        using var target = new MemoryStream();
        using (var writer = new XlsxWriter(target, leaveOpen: true, ExcelInjectionProtection.None))
        {
            using var sheet = writer.StartSheet("Long");
            for (int i = 0; i < texts.Length; i++)
            {
                sheet.StartRow(i + 1);
                sheet.WriteCellString(1, texts[i]);
                sheet.WriteCellLiteralString(2, texts[i]);
                sheet.EndRow();
            }
        }

        target.Position = 0;
        using var reader = new XlsxReader(target);
        using var rows = reader.OpenSheet(reader.Workbook.Sheets[0]);
        foreach (string text in texts)
            Assert.Equal([text, text], rows.ReadNextRow()!);
        Assert.Null(rows.ReadNextRow());
    }

    // The compressor is told where rows repeat; this covers rows that don't, and rows longer than its window.
    [Theory]
    [InlineData(6, 3000)]
    [InlineData(1500, 12)]
    public void Workbook_WithIrregularRows_ReadsBackUnchanged(int columns, int rowCount)
    {
        var random = new Random(columns);
        var expected = new List<string[]>();
        using var target = new MemoryStream();
        using (var writer = new XlsxWriter(target, leaveOpen: true, ExcelInjectionProtection.None))
        {
            using var sheet = writer.StartSheet("Irregular");
            for (int row = 1; row <= rowCount; row++)
            {
                var values = new string[random.Next(1, columns + 1)];
                sheet.StartRow(row);
                for (int column = 0; column < values.Length; column++)
                    values[column] = WriteRandomCell(sheet, column == values.Length - 1 ? 0 : random.Next(5), column + 1, random);
                sheet.EndRow();
                expected.Add(values);
            }
        }

        target.Position = 0;
        using var reader = new XlsxReader(target);
        using var rows = reader.OpenSheet(reader.Workbook.Sheets[0]);
        foreach (string[] values in expected)
            Assert.Equal(values, rows.ReadNextRow());
        Assert.Null(rows.ReadNextRow());
    }

    private static string WriteRandomCell(XlsxWriter.SheetWriter sheet, int kind, int column, Random random)
    {
        int number = random.Next(100_000);
        string text = number.ToString(CultureInfo.InvariantCulture);
        switch (kind)
        {
            case 0:
                sheet.WriteCellNumber(column, number);
                return text;
            case 1:
                sheet.WriteCellString(column, "shared " + number % 50);
                return "shared " + number % 50;
            case 2:
                sheet.WriteCellString(column, text.AsSpan());
                return text;
            case 3:
                sheet.WriteCellBoolean(column, number % 2 == 0);
                return number % 2 == 0 ? "TRUE" : "FALSE";
            default:
                sheet.WriteCellEmpty(column);
                return "";
        }
    }

    private static byte[] CreateText(int size)
    {
        var text = new StringBuilder();
        for (int i = 0; text.Length < size; i++)
            text.Append("<c r=\"A").Append(i).Append("\"><v>").Append(i * 7919L % 10007).Append("</v></c>");
        return Encoding.ASCII.GetBytes(text.ToString(0, size));
    }

    // A stream that fails on anything a non-seekable stream cannot do.
    private sealed class WriteOnlyStream(bool canSeek) : MemoryStream
    {
        public override bool CanRead => false;
        public override bool CanSeek => canSeek;
        public override long Position
        {
            get => canSeek ? base.Position : throw new NotSupportedException();
            set => base.Position = canSeek ? value : throw new NotSupportedException();
        }
    }
}
