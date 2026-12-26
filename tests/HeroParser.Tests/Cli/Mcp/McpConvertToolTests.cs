using Xunit;

namespace HeroParser.Tests.Cli.Mcp;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class McpConvertToolTests
{
    [Theory(Timeout = 30_000)]
    [InlineData("out.jsonl")]
    [InlineData("out.jsonl.gz")]
    [InlineData("out.xlsx")]
    [InlineData("out.htb")]
    [InlineData("out.txt")]
    public async Task ConvertFile_CreatesTheOutputAndNoStagingFile(string output)
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.csv", "Name,Age\nAlice,30\n");

        var result = await session.CallAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = output });

        Assert.True(result.GetProperty("outputBytes").GetInt64() > 0);
        Assert.Equal(["people.csv", output], Files(session));
    }

    [Fact(Timeout = 30_000)]
    public async Task ConvertFile_DetectsTheInputDelimiter()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.csv", "Name;Age\nAlice;30\n");

        await session.CallAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = "out.jsonl" });

        Assert.Contains("\"Name\":\"Alice\"", File.ReadAllText(Path.Join(session.Root, "out.jsonl")));
    }

    [Fact(Timeout = 30_000)]
    public async Task ConvertFile_ConvertsWideCsvWithLineBreaksInsideQuotesToJsonl()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        string headers = string.Join(',', Enumerable.Range(0, 150).Select(i => $"c{i}"));
        string values = string.Join(',', Enumerable.Range(0, 149));
        session.Write("wide.csv", $"{headers}\n{values},\"line one\nline two\"\n");

        await session.CallAsync("convert_file", new() { ["inputPath"] = "wide.csv", ["outputPath"] = "out.jsonl" });

        Assert.EndsWith("\"c149\":\"line one\\nline two\"}", File.ReadAllText(Path.Join(session.Root, "out.jsonl")).TrimEnd());
    }

    [Fact(Timeout = 30_000)]
    public async Task ConvertFile_FixedWidthNeedsWidths()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.txt", "Name  Age\nAlice 30 \n");

        string error = await session.CallExpectingErrorAsync("convert_file", new() { ["inputPath"] = "people.txt", ["outputPath"] = "out.csv" });
        Assert.Contains("needs widths", error);

        await session.CallAsync("convert_file", new() { ["inputPath"] = "people.txt", ["outputPath"] = "out.csv", ["widths"] = new[] { 6, 3 } });
        Assert.StartsWith("Name,Age", File.ReadAllText(Path.Join(session.Root, "out.csv")));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("people.csv")]
    [InlineData("kept.jsonl")]
    public async Task ConvertFile_NeverOverwrites(string output)
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        const string INPUT = "Name,Age\nAlice,30\n";
        session.Write("people.csv", INPUT);
        session.Write("kept.jsonl", "keep");

        string error = await session.CallExpectingErrorAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = output });

        Assert.Contains("never overwritten", error);
        Assert.Equal(INPUT, File.ReadAllText(Path.Join(session.Root, "people.csv")));
        Assert.Equal("keep", File.ReadAllText(Path.Join(session.Root, "kept.jsonl")));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("bad.jsonl", "{\"a\":1}\nnot json\n", "out.csv")]
    [InlineData("people.csv", "Name,Age\nAlice,30\n", "out.pdf")]
    public async Task ConvertFile_FailureLeavesNoFileBehind(string input, string contents, string output)
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write(input, contents);

        await session.CallExpectingErrorAsync("convert_file", new() { ["inputPath"] = input, ["outputPath"] = output });

        Assert.Equal([input], Files(session));
    }

    private static IEnumerable<string?> Files(McpTestSession session)
        => Directory.EnumerateFiles(session.Root).Select(Path.GetFileName).OrderBy(name => name != "people.csv").ThenBy(name => name);
}
