using System.Text;
using System.Text.Json;
using HeroParser.Cli;
using HeroParser.Tests.ConsoleUi;
using Xunit;

namespace HeroParser.Tests.Cli;

/// <summary>Output-file guarantees and limits of <c>heroparser convert</c>.</summary>
[Collection(AnsiConsoleCurrentCollection.NAME)]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class CliCsvToJsonlConvertTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hp-csv-jsonl-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private string InDirectory(string name) => Path.Join(directory, name);

    private static bool Convert(string input, string output)
        => new CliConvertCommand(new CliConsole()).Convert(input, output, null, null, null);

    [Theory]
    [InlineData("out.jsonl")]
    [InlineData("out.jsonl.gz")]
    public void FailedConversion_LeavesExistingOutputUnchanged(string outputName)
    {
        string input = InDirectory("bad.csv");
        string output = InDirectory(outputName);
        File.WriteAllText(input, "Id,Name\n1,a\n2,\"never closed\n");
        byte[] original = Encoding.UTF8.GetBytes("{\"keep\":\"me\"}\n");
        File.WriteAllBytes(output, original);

        Assert.False(Convert(input, output));

        Assert.Equal(original, File.ReadAllBytes(output));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    [Fact]
    public void FailedConversion_WithoutExistingOutput_CreatesNoFile()
    {
        string input = InDirectory("bad.csv");
        string output = InDirectory("out.jsonl");
        File.WriteAllText(input, "Id,Name\n1,a\n2,\"never closed\n");

        Assert.False(Convert(input, output));

        Assert.Equal([input], Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData("out.csv")]
    [InlineData("out.tsv")]
    [InlineData("out.csv.gz")]
    public void FailedJsonlToCsvConversion_LeavesExistingOutputUnchanged(string outputName)
    {
        string input = InDirectory("bad.jsonl");
        string output = InDirectory(outputName);
        File.WriteAllText(input, "{\"a\":1}\nnot json\n");
        File.WriteAllText(output, "keep");

        Assert.False(Convert(input, output));

        Assert.Equal("keep", File.ReadAllText(output));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    [Theory]
    [InlineData("out.csv", "\uFEFFId,Name\r\n1,a\r\n")]
    [InlineData("out.jsonl", "{\"Id\":\"1\",\"Name\":\"a\"}\n")]
    public void ExcelConversion_ReplacesTheOutputInsteadOfWritingIntoIt(string outputName, string expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows locks open files, so the old contents cannot be watched.");
        string source = InDirectory("source.csv");
        string workbook = InDirectory("book.xlsx");
        string output = InDirectory(outputName);
        File.WriteAllText(source, "Id,Name\n1,a\n");
        Assert.True(Convert(source, workbook));
        File.WriteAllText(output, "keep");
        using var previous = new StreamReader(new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

        Assert.True(Convert(workbook, output));

        Assert.Equal("keep", previous.ReadToEnd());
        Assert.Equal(Encoding.UTF8.GetBytes(expected), File.ReadAllBytes(output));
    }

    [Fact]
    public void SuccessfulConversion_ReplacesExistingOutput()
    {
        string input = InDirectory("good.csv");
        string output = InDirectory("out.jsonl");
        File.WriteAllText(input, "Id,Name\n1,a\n");
        File.WriteAllText(output, new string('x', 10_000));

        Assert.True(Convert(input, output));

        Assert.Equal("{\"Id\":\"1\",\"Name\":\"a\"}", File.ReadAllText(output).TrimEnd());
    }

    [Fact]
    public void MoreThanOneHundredThousandRows_AreAllConverted()
    {
        const int ROWS = 100_050;
        string input = InDirectory("big.csv");
        string output = InDirectory("big.jsonl");
        File.WriteAllLines(input, Enumerable.Range(0, ROWS).Select(i => $"{i},n{i}").Prepend("Id,Name"));

        Assert.True(Convert(input, output));

        string[] lines = File.ReadAllLines(output);
        Assert.Equal(ROWS, lines.Length);
        Assert.Equal($"{{\"Id\":\"{ROWS - 1}\",\"Name\":\"n{ROWS - 1}\"}}", lines[^1]);
    }

    [Fact]
    public void LineBreaksInsideQuotes_AreKept()
    {
        string input = InDirectory("notes.csv");
        string output = InDirectory("notes.jsonl");
        File.WriteAllText(input, "Id,Note\r\n1,\"line one\nline two\"\r\n2,\"a\r\nb, \"\"c\"\"\"\r\n");

        Assert.True(Convert(input, output));

        Assert.Equal(
            ["{\"Id\":\"1\",\"Note\":\"line one\\nline two\"}", "{\"Id\":\"2\",\"Note\":\"a\\r\\nb, \\\"c\\\"\"}"],
            File.ReadAllLines(output));
    }

    [Theory]
    [InlineData(101, true)]
    [InlineData(CliFileFormat.EXCEL_MAX_COLUMNS, true)]
    [InlineData(CliFileFormat.EXCEL_MAX_COLUMNS + 1, false)]
    public void WideFiles_ConvertUpToTheColumnLimit(int columns, bool converts)
    {
        string input = InDirectory("wide.csv");
        string output = InDirectory("wide.jsonl");
        var indexes = Enumerable.Range(0, columns);
        File.WriteAllLines(input, [string.Join(',', indexes.Select(i => $"c{i}")), string.Join(',', indexes)]);

        Assert.Equal(converts, Convert(input, output));

        if (converts)
        {
            using var record = JsonDocument.Parse(File.ReadAllText(output));
            Assert.Equal(columns, record.RootElement.EnumerateObject().Count());
            Assert.Equal($"{columns - 1}", record.RootElement.GetProperty($"c{columns - 1}").GetString());
        }
        else
        {
            Assert.False(File.Exists(output));
        }
    }
}
