using Xunit;

namespace HeroParser.Tests.Cli.Mcp;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class McpReadToolsTests
{
    [Theory(Timeout = 30_000)]
    [InlineData("2026-07-28")]
    [InlineData("2025-11-25")]
    public async Task BothProtocolVersions_ListAndCallTools(string protocolVersion)
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken, protocolVersion);
        session.Write("people.csv", "Name,Age\nAlice,30\nBob,25\n");

        Assert.Equal(protocolVersion, session.Client.NegotiatedProtocolVersion);
        var tools = await session.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["convert_file", "inspect_file", "profile_file", "read_rows", "validate_file"],
            tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, t => Assert.Equal(t.Name != "convert_file", t.ProtocolTool.Annotations?.ReadOnlyHint));

        var result = await session.CallAsync("validate_file", new() { ["path"] = "people.csv" });
        Assert.True(result.GetProperty("valid").GetBoolean());
        Assert.Equal(2, result.GetProperty("columnCount").GetInt32());
    }

    [Fact(Timeout = 30_000)]
    public async Task InspectFile_ReportsDelimiterAndColumnTypes()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("orders.csv", "Id;Total;Note\n1;2.5;a\n2;3.5;\n");

        var result = await session.CallAsync("inspect_file", new() { ["path"] = "orders.csv" });

        Assert.Equal(";", result.GetProperty("delimiter").GetString());
        Assert.Equal(2, result.GetProperty("sampledRows").GetInt32());
        var columns = result.GetProperty("columns").EnumerateArray().ToList();
        Assert.Equal(["Integer", "Decimal", "String"], columns.Select(c => c.GetProperty("type").GetString()));
        Assert.Equal(1, columns[2].GetProperty("emptyCount").GetInt32());
    }

    [Fact(Timeout = 30_000)]
    public async Task ValidateFile_InvalidFileIsAResultNotAnError()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("ragged.csv", "A,B\n1,2\n3\n4,5\n");

        var result = await session.CallAsync("validate_file", new() { ["path"] = "ragged.csv" });

        Assert.False(result.GetProperty("valid").GetBoolean());
        Assert.Equal(1, result.GetProperty("errorCount").GetInt32());
        Assert.Equal(3, result.GetProperty("errors")[0].GetProperty("row").GetInt32());
    }

    [Fact(Timeout = 30_000)]
    public async Task ProfileFile_ReportsNumericRangeAndSurvivesNaN()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("stats.csv", "Value,Odd,Kind\n1,NaN,x\n3,1,x\n");

        var result = await session.CallAsync("profile_file", new() { ["path"] = "stats.csv" });

        Assert.Equal(2, result.GetProperty("rowCount").GetInt32());
        var columns = result.GetProperty("columns").EnumerateArray().ToList();
        Assert.Equal(1, columns[0].GetProperty("min").GetDouble());
        Assert.Equal(3, columns[0].GetProperty("max").GetDouble());
        Assert.Equal(2, columns[0].GetProperty("average").GetDouble());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, columns[1].GetProperty("average").ValueKind);
        Assert.Equal(2, columns[2].GetProperty("topValues")[0].GetProperty("count").GetInt32());
    }

    [Fact(Timeout = 30_000)]
    public async Task ReadRows_PagesUntilTheEnd()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("rows.csv", "Id,Text\n1,\"a,\nb\"\n2,c\n3,d\n");

        var first = await session.CallAsync("read_rows", new() { ["path"] = "rows.csv", ["limit"] = 2 });
        Assert.Equal("a,\nb", first.GetProperty("rows")[0][1].GetString());
        Assert.Equal(2, first.GetProperty("nextOffset").GetInt64());

        var second = await session.CallAsync("read_rows", new() { ["path"] = "rows.csv", ["limit"] = 2, ["offset"] = 2 });
        Assert.Equal("3", Assert.Single(second.GetProperty("rows").EnumerateArray())[0].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, second.GetProperty("nextOffset").ValueKind);

        var past = await session.CallAsync("read_rows", new() { ["path"] = "rows.csv", ["offset"] = 10 });
        Assert.Equal(0, past.GetProperty("rows").GetArrayLength());
    }

    [Fact(Timeout = 30_000)]
    public async Task ReadRows_ShortensLongValuesAndEndsLargePagesEarly()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        string row = new('x', 5_000);
        session.Write("large.csv", "Id,Text\n" + string.Concat(Enumerable.Range(0, 100).Select(i => $"{i},{row}\n")));

        var result = await session.CallAsync("read_rows", new() { ["path"] = "large.csv", ["limit"] = 100 });

        int count = result.GetProperty("rows").GetArrayLength();
        Assert.InRange(count, 1, 30);
        Assert.Equal(count, result.GetProperty("nextOffset").GetInt64());
        Assert.Equal(count, result.GetProperty("shortenedValues").GetInt32());
    }

    [Fact(Timeout = 30_000)]
    public async Task Excel_UsesTheFirstSheetAndNamesTheOthers()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("people.csv", "Name,Age\nAlice,30\n");
        await session.CallAsync("convert_file", new() { ["inputPath"] = "people.csv", ["outputPath"] = "people.xlsx", ["sheet"] = "Staff" });

        var rows = await session.CallAsync("read_rows", new() { ["path"] = "people.xlsx" });
        Assert.Equal("Staff", rows.GetProperty("sheet").GetString());
        Assert.Equal("Alice", rows.GetProperty("rows")[0][0].GetString());

        var profile = await session.CallAsync("profile_file", new() { ["path"] = "people.xlsx", ["sheet"] = "staff" });
        Assert.Equal(1, profile.GetProperty("rowCount").GetInt32());

        string error = await session.CallExpectingErrorAsync("read_rows", new() { ["path"] = "people.xlsx", ["sheet"] = "Other" });
        Assert.Contains("Available: Staff", error);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("limit", 0)]
    [InlineData("limit", 501)]
    [InlineData("offset", -1)]
    [InlineData("delimiter", ",,")]
    public async Task ReadRows_RejectsBadArguments(string name, object value)
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("a.csv", "A,B\n1,2\n");

        string error = await session.CallExpectingErrorAsync("read_rows", new() { ["path"] = "a.csv", [name] = value });

        Assert.Contains(name, error);
    }

    [Fact(Timeout = 30_000)]
    public async Task UnsupportedAndMissingFiles_ExplainTheProblem()
    {
        await using var session = await McpTestSession.StartAsync(TestContext.Current.CancellationToken);
        session.Write("notes.md", "# hi");

        Assert.Contains("Unsupported file type", await session.CallExpectingErrorAsync("inspect_file", new() { ["path"] = "notes.md" }));
        Assert.Contains("File not found", await session.CallExpectingErrorAsync("inspect_file", new() { ["path"] = "none.csv" }));
    }
}
