using System.IO;
using HeroParser.Cli;
using HeroParser.Excels.Xlsx;
using HeroParser.Tests.ConsoleUi;
using Xunit;

namespace HeroParser.Tests.Cli;

[Collection(AnsiConsoleCurrentCollection.NAME)]
[Trait("Category", "Unit")]
public class CliCommandHandlersTests
{
    [Fact]
    public void CliInspectCommand_SanitizeAndTruncate_NeutralizesControlCharacters()
    {
        Assert.Equal("a  b c", CliInspectCommand.SanitizeTerminalText("a\r\nb\tc"));
        Assert.Equal("x\\u001By", CliInspectCommand.SanitizeTerminalText("x\u001by"));

        string longText = new('a', 90);
        string truncated = CliInspectCommand.TruncatePreview(longText);
        Assert.Equal(83, truncated.Length);
        Assert.EndsWith("...", truncated, StringComparison.Ordinal);
    }

    [Fact]
    public void CliFileFormat_ReadCsvSampleAndDetectDelimiter_DetectsSemicolon()
    {
        string tempFile = Path.GetTempFileName() + ".csv";
        try
        {
            File.WriteAllText(tempFile, "Id;Name;Score\n1;Ada;99.5\n2;Bob;88.0\n");
            var (bytes, length) = CliFileFormat.ReadCsvSample(tempFile);
            Assert.True(length > 0);
            Assert.Equal(';', CliFileFormat.DetectSchemaDelimiter(tempFile, bytes, length));
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void CliJsonlToExcelConverter_CollectHeadersAndConvert_HandlesSparseObjectsAndDuplicates()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hp-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string jsonlPath = Path.Combine(tempDir, "input.jsonl");
            string xlsxPath = Path.Combine(tempDir, "out.xlsx");
            File.WriteAllText(jsonlPath, """
                {"b": 1, "a": "first"}
                {"c": true, "b": 2, "b": 3}
                """);

            var converter = new CliJsonlToExcelConverter();
            var (headers, count) = converter.CollectHeaders(jsonlPath);
            Assert.Equal(["b", "a", "c"], headers);
            Assert.Equal(2, count);

            converter.Convert(jsonlPath, xlsxPath, "Items");
            using var xlsxStream = File.OpenRead(xlsxPath);
            using var workbook = new XlsxReader(xlsxStream);
            using var sheet = workbook.OpenSheet(workbook.Workbook.Sheets.Single(s => s.Name == "Items"));
            Assert.Equal(["b", "a", "c"], sheet.ReadNextRow()!);
            Assert.Equal(["1", "first"], sheet.ReadNextRow()!);
            Assert.Equal(["3", "", "TRUE"], sheet.ReadNextRow()!);
            Assert.Null(sheet.ReadNextRow());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CliConvertCommand_RejectsMissingInputAndCompressedXlsx()
    {
        var cmd = new CliConvertCommand(new CliConsole());
        Assert.False(cmd.Convert(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.csv"), "out.jsonl", null, null, null));

        string tempXlsxGz = Path.Combine(Path.GetTempPath(), $"bad-{Guid.NewGuid():N}.xlsx.gz");
        File.WriteAllBytes(tempXlsxGz, [0x1f, 0x8b]);
        try
        {
            Assert.False(cmd.Convert(tempXlsxGz, Path.ChangeExtension(tempXlsxGz, ".csv"), null, null, null));
        }
        finally
        {
            if (File.Exists(tempXlsxGz))
                File.Delete(tempXlsxGz);
        }
    }
}
