using System.Text;
using HeroParser.Cli;
using Xunit;

namespace HeroParser.Tests.Cli;

/// <summary>Output-file guarantees of <c>heroparser convert</c> from CSV to JSONL.</summary>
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
}
