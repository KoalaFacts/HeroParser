using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace HeroParser.Tests.Cli.Mcp;

/// <summary>
/// Runs the real `heroparser mcp` process and reads its standard output as raw lines, so any other text there fails.
/// CI sets HEROPARSER_CLI to run the same checks against the Native AOT binary.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.INTEGRATION)]
public sealed class McpProcessTests : IDisposable
{
    private const string META = """
        "_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"}}
        """;

    private readonly string directory = Directory.CreateTempSubdirectory("hp-mcp-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact(Timeout = 60_000)]
    public async Task CurrentProtocol_EveryToolWorksAndStandardOutputIsProtocolOnly()
    {
        File.WriteAllText(Path.Join(directory, "people.csv"), "Name,Age\nAlice,30\n");
        // With one argument, the CLI profiles a file of that name; the server must start anyway.
        File.WriteAllText(Path.Join(directory, "mcp"), "Name,Age\nAlice,30\n");
        using Process process = Start();

        JsonElement tools = (await RequestAsync(process, 1, "tools/list", "{" + META + "}", TestContext.Current.CancellationToken)).GetProperty("tools");
        Assert.Equal(5, tools.GetArrayLength());
        foreach (JsonElement tool in tools.EnumerateArray())
        {
            Assert.NotEmpty(tool.GetProperty("description").GetString()!);
            JsonElement properties = tool.GetProperty("inputSchema").GetProperty("properties");
            Assert.True(properties.TryGetProperty("path", out _) || properties.TryGetProperty("inputPath", out _));
            Assert.All(properties.EnumerateObject(), p => Assert.NotEmpty(p.Value.GetProperty("description").GetString()!));
        }

        int id = 2;
        foreach (string tool in new[] { "inspect_file", "validate_file", "profile_file", "read_rows" })
            await CallAsync(process, id++, tool, """{"path":"people.csv"}""", TestContext.Current.CancellationToken);
        await CallAsync(process, id++, "convert_file", """{"inputPath":"people.csv","outputPath":"people.jsonl"}""", TestContext.Current.CancellationToken);
        Assert.Contains("Alice", File.ReadAllText(Path.Join(directory, "people.jsonl")));

        await StopAsync(process);
    }

    [Fact(Timeout = 60_000)]
    public async Task PreviousProtocol_InitializesAndCallsATool()
    {
        File.WriteAllText(Path.Join(directory, "people.csv"), "Name,Age\nAlice,30\n");
        using Process process = Start();

        JsonElement result = await RequestAsync(process, 1, "initialize",
            """{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}""", TestContext.Current.CancellationToken);
        Assert.Equal("2025-11-25", result.GetProperty("protocolVersion").GetString());
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        JsonElement rows = await RequestAsync(process, 2, "tools/call", """{"name":"read_rows","arguments":{"path":"people.csv"}}""", TestContext.Current.CancellationToken);
        Assert.Equal("Alice", rows.GetProperty("structuredContent").GetProperty("rows")[0][0].GetString());

        await StopAsync(process);
    }

    private Process Start()
    {
        string? native = Environment.GetEnvironmentVariable("HEROPARSER_CLI");
        var start = new ProcessStartInfo(string.IsNullOrEmpty(native) ? "dotnet" : Path.GetFullPath(native))
        {
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (string.IsNullOrEmpty(native))
            start.ArgumentList.Add(Path.Join(AppContext.BaseDirectory, "HeroParser.Cli.dll"));
        start.ArgumentList.Add("mcp");
        return Process.Start(start)!;
    }

    private static async Task CallAsync(Process process, int id, string tool, string arguments, CancellationToken cancellationToken)
    {
        JsonElement result = await RequestAsync(process, id, "tools/call",
            $$"""{"name":"{{tool}}","arguments":{{arguments}},{{META}}}""", cancellationToken);
        Assert.False(result.TryGetProperty("isError", out JsonElement isError) && isError.GetBoolean(), $"{tool}: {result}");
        Assert.Equal(JsonValueKind.Object, result.GetProperty("structuredContent").ValueKind);
    }

    /// <summary>The next line on standard output must be the JSON-RPC response to this request.</summary>
    private static async Task<JsonElement> RequestAsync(Process process, int id, string method, string parameters, CancellationToken cancellationToken)
    {
        await process.StandardInput.WriteLineAsync(
            $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""".AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
        string? line = await process.StandardOutput.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        Assert.False(line is null, "The server ended early.");

        using JsonDocument document = JsonDocument.Parse(line);
        Assert.Equal("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal(id, document.RootElement.GetProperty("id").GetInt32());
        Assert.True(document.RootElement.TryGetProperty("result", out JsonElement result), line);
        return result.Clone();
    }

    private static async Task StopAsync(Process process)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        process.StandardInput.Close();
        string rest = await process.StandardOutput.ReadToEndAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        string errors = await process.StandardError.ReadToEndAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        Assert.Empty(rest);
        Assert.Empty(errors);
        Assert.Equal(0, process.ExitCode);
    }
}
