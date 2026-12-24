using System.IO.Pipelines;
using System.Text.Json;
using HeroParser.Cli.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace HeroParser.Tests.Cli.Mcp;

/// <summary>A real MCP client connected to the CLI's server in memory, over a temporary allowed directory.</summary>
internal sealed class McpTestSession : IAsyncDisposable
{
    private readonly string parent;
    private readonly McpServer server;
    private readonly StreamServerTransport transport;
    private readonly CancellationTokenSource stop = new();
    private readonly Task running;

    private McpTestSession(string parent, McpServer server, StreamServerTransport transport)
    {
        this.parent = parent;
        this.server = server;
        this.transport = transport;
        running = server.RunAsync(stop.Token);
    }

    public McpClient Client { get; private set; } = null!;

    /// <summary>The directory the server may use.</summary>
    public string Root => Path.Join(parent, "allowed");

    /// <summary>A directory next to <see cref="Root"/> that the server must not touch.</summary>
    public string Outside => Path.Join(parent, "allowed-not");

    public static async Task<McpTestSession> StartAsync(CancellationToken cancellationToken, string? protocolVersion = null)
    {
        string parent = Directory.CreateTempSubdirectory("hp-mcp-").FullName;
        Directory.CreateDirectory(Path.Join(parent, "allowed"));
        Directory.CreateDirectory(Path.Join(parent, "allowed-not"));

        var toServer = new Pipe();
        var toClient = new Pipe();
        var options = McpServerCommand.CreateOptions(new McpFileAccess([Path.Join(parent, "allowed")]));
        var transport = new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "heroparser");
        var session = new McpTestSession(parent, McpServer.Create(transport, options), transport);
        try
        {
            session.Client = await McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
                new McpClientOptions { ProtocolVersion = protocolVersion, InitializationTimeout = TimeSpan.FromSeconds(10) },
                cancellationToken: cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public string Write(string name, string contents)
    {
        string path = Path.Join(Root, name);
        File.WriteAllText(path, contents);
        return path;
    }

    public async Task<JsonElement> CallAsync(string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await Client.CallToolAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.IsError is true, Text(result));
        return Assert.NotNull(result.StructuredContent);
    }

    public async Task<string> CallExpectingErrorAsync(string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await Client.CallToolAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.IsError, Text(result));
        return Text(result);
    }

    private static string Text(CallToolResult result)
        => string.Join('\n', result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    public async ValueTask DisposeAsync()
    {
        if (Client is not null)
            await Client.DisposeAsync();
        await stop.CancelAsync();
        try
        {
            await running.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // Expected: the server loop ends through this token.
        }
        await server.DisposeAsync();
        await transport.DisposeAsync();
        stop.Dispose();
        Directory.Delete(parent, recursive: true);
    }
}
