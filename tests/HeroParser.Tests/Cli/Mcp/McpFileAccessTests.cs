using System.Diagnostics;
using HeroParser.Cli;
using HeroParser.Cli.Mcp;
using HeroParser.Tests.ConsoleUi;
using Xunit;

namespace HeroParser.Tests.Cli.Mcp;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
[Collection(AnsiConsoleCurrentCollection.NAME)]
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
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.csv", CSV);
        File.WriteAllText(Path.Join(session.Outside, "secret.csv"), CSV);
        Link(directory: false, Path.Join(session.Root, "file.csv"), Path.Join(session.Outside, "secret.csv"));
        Link(directory: true, Path.Join(session.Root, "dir"), session.Outside);
        Link(directory: false, Path.Join(session.Root, "dangling.jsonl"), Path.Join(session.Outside, "new.jsonl"));

        foreach (string path in new[] { "file.csv", "dir/secret.csv" })
            Assert.Contains("outside the allowed", await session.CallExpectingErrorAsync("read_rows", new() { ["path"] = path }));
        foreach (string path in new[] { "dir/out.jsonl", "dangling.jsonl" })
            Assert.Contains("outside the allowed", await session.CallExpectingErrorAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = path }));

        Assert.Equal("secret.csv", Path.GetFileName(Assert.Single(Directory.GetFiles(session.Outside))));
    }

    [Fact(Timeout = 30_000)]
    public async Task JunctionsThatLeaveTheAllowedDirectory_AreRejectedOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist only on Windows.");
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.csv", CSV);
        File.WriteAllText(Path.Join(session.Outside, "secret.csv"), CSV);
        Directory.CreateDirectory(Path.Join(session.Root, "real"));
        session.Write(Path.Join("real", "people.csv"), CSV);
        string outward = Path.Join(session.Root, "out");
        string inward = Path.Join(session.Root, "in");
        try
        {
            await JunctionAsync(outward, session.Outside);
            await JunctionAsync(inward, Path.Join(session.Root, "real"));

            await session.CallAsync("read_rows", new() { ["path"] = "in/people.csv" });
            Assert.Contains("outside the allowed", await session.CallExpectingErrorAsync("read_rows", new() { ["path"] = "out/secret.csv" }));
            Assert.Contains("outside the allowed", await session.CallExpectingErrorAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = "out/new.jsonl" }));
            Assert.False(File.Exists(Path.Join(session.Outside, "new.jsonl")));
        }
        finally
        {
            // On .NET 10, deleting the parent recursively can fail with "access denied" on a junction, so remove them first.
            foreach (string junction in new[] { outward, inward }.Where(Directory.Exists))
                Directory.Delete(junction);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task LinksInsideTheAllowedDirectory_AreFollowed()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Join(session.Root, "real"));
        session.Write("real/people.csv", CSV);
        Link(directory: true, Path.Join(session.Root, "relative"), "real");
        Link(directory: true, Path.Join(session.Root, "chained"), Path.Join(session.Root, "relative"));

        foreach (string path in new[] { "relative/people.csv", "chained/people.csv" })
        {
            var result = await session.CallAsync("read_rows", new() { ["path"] = path });
            Assert.EndsWith(Path.Join("real", "people.csv"), result.GetProperty("path").GetString());
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("a~1.csv")]
    [InlineData("\uE000~.csv")]
    public async Task NamesWithTilde_AreKept(string name)
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write(name, CSV);

        var result = await session.CallAsync("read_rows", new() { ["path"] = name });

        Assert.Equal(name, Path.GetFileName(result.GetProperty("path").GetString()));
    }

    [Fact]
    public void AllowedDirectoryBehindLinks_AcceptsBothSpellings()
    {
        string parent = Directory.CreateTempSubdirectory("hp-mcp-").FullName;
        try
        {
            string real = Directory.CreateDirectory(Path.Join(parent, "real")).FullName;
            File.WriteAllText(Path.Join(real, "a.csv"), CSV);
            Link(directory: true, Path.Join(parent, "middle"), real);
            string link = Path.Join(parent, "link");
            Link(directory: true, link, Path.Join(parent, "middle"));

            var files = new McpFileAccess([link]);

            string resolved = files.ResolveInput("a.csv");
            Assert.EndsWith(Path.Join("real", "a.csv"), resolved);
            Assert.Equal(resolved, files.ResolveInput(Path.Join(link, "a.csv")));
            Assert.Equal(resolved, files.ResolveInput(resolved));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    /// <summary>These must be refused as text: opening them would connect to the host first.</summary>
    [Theory]
    [InlineData(@"\\hp-test.invalid\share\a.csv")]
    [InlineData(@"\\hp-test.invalid\share\LONGNA~1.csv")]
    [InlineData("//hp-test.invalid/share/a.csv")]
    [InlineData(@"\/hp-test.invalid\share\a.csv")]
    [InlineData(@"\\?\UNC\hp-test.invalid\share\a.csv")]
    [InlineData(@"\??\UNC\hp-test.invalid\share\a.csv")]
    [InlineData(@"\\.\pipe\a.csv")]
    public void NetworkAndDevicePaths_AreRejectedOnWindows(string path)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows gives these paths a special meaning.");
        string root = Directory.CreateTempSubdirectory("hp-mcp-").FullName;
        try
        {
            var files = new McpFileAccess([root]);
            Assert.Contains("outside the allowed", Assert.Throws<ModelContextProtocol.McpException>(() => files.ResolveInput(path)).Message);
            Assert.Contains("outside the allowed", Assert.Throws<ModelContextProtocol.McpException>(() => files.ResolveNewFile(path)).Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("people.csv:new.csv")]
    [InlineData("missing.csv:new.csv")]
    public async Task AlternateDataStreams_AreRejectedOnWindows(string output)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows gives ':' in a file name a special meaning.");
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.csv", CSV);

        string error = await session.CallExpectingErrorAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = output });

        Assert.Contains("cannot contain ':'", error);
        Assert.Equal("people.csv", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(session.Root))));
    }

    [Fact]
    public async Task OptionsAfterMcp_AreRejected()
        => Assert.Equal(1, await Program.Main(["mcp", Path.GetTempPath(), "-o", "x"]));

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

    /// <summary>Windows allows symbolic links only with extra rights, which CI runners have and many computers do not.</summary>
    private static void Link(bool directory, string path, string target)
    {
        try
        {
            _ = directory ? Directory.CreateSymbolicLink(path, target) : File.CreateSymbolicLink(path, target);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"This Windows user cannot create symbolic links: {ex.Message}");
        }
    }

    private static async Task JunctionAsync(string path, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", path, target]) { RedirectStandardOutput = true })!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
    }
}
