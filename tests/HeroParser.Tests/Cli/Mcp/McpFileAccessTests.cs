using HeroParser.Cli.Mcp;
using Xunit;

namespace HeroParser.Tests.Cli.Mcp;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class McpFileAccessTests
{
    private const string CSV = "Name,Age\nAlice,30\n";

    [Fact(Timeout = 30_000)]
    public async Task PathsOutsideTheAllowedDirectory_AreRejectedForReadingAndWriting()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        string inside = session.Write("people.csv", CSV);
        string secret = Path.Join(session.Outside, "secret.csv");
        File.WriteAllText(secret, CSV);

        // The sibling directory shares the allowed directory's name as a prefix.
        foreach (string path in new[] { secret, Path.Join("..", "allowed-not", "secret.csv") })
            Assert.Contains("outside the allowed", await session.CallExpectingErrorAsync("read_rows", new() { ["path"] = path }));

        string error = await session.CallExpectingErrorAsync("convert_file",
            new() { ["inputPath"] = inside, ["outputPath"] = Path.Join(session.Outside, "out.jsonl") });
        Assert.Contains("outside the allowed", error);
        Assert.False(File.Exists(Path.Join(session.Outside, "out.jsonl")));
    }

    [Fact(Timeout = 30_000)]
    public async Task LinksThatLeaveTheAllowedDirectory_AreRejected()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links needs extra rights on Windows.");
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.csv", CSV);
        File.WriteAllText(Path.Join(session.Outside, "secret.csv"), CSV);
        File.CreateSymbolicLink(Path.Join(session.Root, "file.csv"), Path.Join(session.Outside, "secret.csv"));
        Directory.CreateSymbolicLink(Path.Join(session.Root, "dir"), session.Outside);
        File.CreateSymbolicLink(Path.Join(session.Root, "dangling.jsonl"), Path.Join(session.Outside, "new.jsonl"));

        foreach (string path in new[] { "file.csv", "dir/secret.csv" })
            Assert.Contains("outside the allowed", await session.CallExpectingErrorAsync("read_rows", new() { ["path"] = path }));
        foreach (string path in new[] { "dir/out.jsonl", "dangling.jsonl" })
            Assert.Contains("outside the allowed", await session.CallExpectingErrorAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = path }));

        Assert.Equal("secret.csv", Path.GetFileName(Assert.Single(Directory.GetFiles(session.Outside))));
    }

    [Fact]
    public async Task MissingDirectory_FailsToStart()
        => Assert.Equal(1, await new McpServerCommand().RunAsync([Path.Join(Path.GetTempPath(), Path.GetRandomFileName())]));

    [Fact]
    public void SecondDirectory_IsAllowedToo()
    {
        string first = Directory.CreateTempSubdirectory("hp-mcp-").FullName;
        string second = Directory.CreateTempSubdirectory("hp-mcp-").FullName;
        try
        {
            string file = Path.Join(second, "a.csv");
            File.WriteAllText(file, CSV);
            Assert.EndsWith("a.csv", new McpFileAccess([first, second]).ResolveInput(file));
        }
        finally
        {
            Directory.Delete(first, recursive: true);
            Directory.Delete(second, recursive: true);
        }
    }
}
