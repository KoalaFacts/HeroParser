using System.Globalization;
using System.Text;
using System.Text.Json;
using HeroParser.Cli;
using HeroParser.Cli.AI;
using HeroParser.Tests.ConsoleUi;
using Xunit;
using AnsiConsoleApi = HeroParser.Console.AnsiConsole;
using SystemConsole = HeroParser.Console.SystemAnsiConsole;

namespace HeroParser.Tests.Cli;

/// <summary>
/// Covers the three AI-backed CLI commands end to end with a scripted model.
///
/// Each of these commands used to construct its own LlmClient, so running one meant
/// shelling out to a real agent CLI — none of them had ever been executed by a test.
/// They now accept a client, which lets the whole pipeline (read file, profile it, build
/// the prompt, parse the answer, write the output) run against a canned response.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
[Collection(AnsiConsoleCurrentCollection.NAME)]
public class CliAiCommandTests : IDisposable
{
    private readonly HeroParser.Console.IAnsiConsole previousConsole = AnsiConsoleApi.Current;
    private readonly CliCommands cliCommands = new();
    private readonly StringWriter output = new(CultureInfo.InvariantCulture);
    private readonly List<string> tempFiles = [];

    public CliAiCommandTests()
    {
        AnsiConsoleApi.Current = new SystemConsole(output);
    }

    public void Dispose()
    {
        AnsiConsoleApi.Current = previousConsole;
        output.Dispose();
        foreach (string path in tempFiles.Where(File.Exists))
        {
            File.Delete(path);
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>Replays a fixed model answer and remembers the prompt it was given.</summary>
    private sealed class ScriptedRunner(params string[] responses) : ILlmCliRunner
    {
        private int index;

        public List<string> Prompts { get; } = [];

        public Task<string> RunAsync(string commandName, string arguments, string prompt, CancellationToken cancellationToken)
        {
            Prompts.Add(prompt);
            string response = responses.Length == 0 ? string.Empty : responses[Math.Min(index, responses.Length - 1)];
            index++;
            return Task.FromResult(response);
        }
    }

    private static LlmClient ClientFor(ScriptedRunner runner) => new(LlmProvider.Google, null, runner);

    private string TempFile(string contents, string extension = ".csv", Encoding? encoding = null)
    {
        string path = Path.Join(Path.GetTempPath(), Path.GetRandomFileName() + extension);
        File.WriteAllText(path, contents, encoding ?? new UTF8Encoding(false));
        tempFiles.Add(path);
        return path;
    }

    private string TempPath(string extension = ".csv")
    {
        string path = Path.Join(Path.GetTempPath(), Path.GetRandomFileName() + extension);
        tempFiles.Add(path);
        return path;
    }

    public sealed class ExcelPerson
    {
        public string Name { get; set; } = "";
        public string Age { get; set; } = "";
    }

    private string ExcelFile(string sheet, IEnumerable<ExcelPerson> people)
    {
        string path = TempPath(".xlsx");
        HeroParser.Excel.Write<ExcelPerson>().WithSheetName(sheet).ToFile(path, people);
        return path;
    }

    private const string SAMPLE_CSV = "Name,Age\nAlice,30\nBob,25";

    // ---- schema ----------------------------------------------------------------

    [Fact]
    public async Task Schema_WithoutAi_GeneratesALocalRecordClass()
    {
        var runner = new ScriptedRunner();
        await cliCommands.SchemaAsync(TempFile(SAMPLE_CSV), null, useAi: false, null, null, null, ClientFor(runner));

        // The model must not be consulted when the caller did not ask for it.
        Assert.Empty(runner.Prompts);
    }

    [Fact]
    public async Task Schema_WithAi_SendsTheLocalSchemaAndProfileToTheModel()
    {
        var runner = new ScriptedRunner("```csharp\npublic sealed class Refined { }\n```");
        await cliCommands.SchemaAsync(TempFile(SAMPLE_CSV), null, useAi: true, null, null, null, ClientFor(runner));

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("Dataset Profile", prompt, StringComparison.Ordinal);   // the context card
        Assert.Contains("[GenerateBinder]", prompt, StringComparison.Ordinal);  // the locally inferred class
        Assert.Contains("TabularMap(Name = \"Name\")", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Schema_AcceptsMoreThanOneHundredColumns(bool useAi)
    {
        var runner = new ScriptedRunner("```csharp\npublic sealed class Refined { }\n```");
        var indexes = Enumerable.Range(0, 150);
        string csv = $"{string.Join(',', indexes.Select(i => $"c{i}"))}\n{string.Join(',', indexes)}\n";

        Assert.True(await cliCommands.SchemaAsync(TempFile(csv), null, useAi, null, null, null, ClientFor(runner)));
    }

    [Fact]
    public async Task Schema_WithAi_StopsReadingBeforeOversizedTail()
    {
        var runner = new ScriptedRunner("```csharp\npublic sealed class Refined { }\n```");
        string csv = "Id,Active\n" + string.Concat(Enumerable.Range(0, 100).Select(i => $"{i},true\n")) +
            new string('x', 600_000);

        Assert.True(await cliCommands.SchemaAsync(TempFile(csv), null, useAi: true, null, null, null, ClientFor(runner)));

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("at most the first 10 data rows", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 100), prompt, StringComparison.Ordinal);
        Assert.Contains("Types inferred from 100 data rows", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Schema_Utf16_SamplesOnlyFirstRows(bool bigEndian)
    {
        var runner = new ScriptedRunner("```csharp\npublic sealed class Refined { }\n```");
        string csv = "Name;Count\n" + string.Concat(Enumerable.Range(0, 100).Select(i => $"猫{i};{i}\n")) +
            new string('x', 600_000);

        Assert.True(await cliCommands.SchemaAsync(TempFile(csv, encoding: bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode),
            ';', useAi: true, null, null, null, ClientFor(runner)), output.ToString());

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("TabularMap(Name = \"Name\")", prompt, StringComparison.Ordinal);
        Assert.Contains("public int Count", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 100), prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_ColumnTypes_ComeFromInference()
    {
        var runner = new ScriptedRunner("x");
        await cliCommands.SchemaAsync(
            TempFile("Id,Price,When,Ok\n1,2.5,2024-01-31,true"), null, useAi: true, null, null, null, ClientFor(runner));

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("public int Id", prompt, StringComparison.Ordinal);
        Assert.Contains("public double Price", prompt, StringComparison.Ordinal);
        Assert.Contains("public DateTime When", prompt, StringComparison.Ordinal);
        Assert.Contains("public bool Ok", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_ColumnNamesThatAreNotIdentifiers_BecomeValidProperties()
    {
        var runner = new ScriptedRunner("x");
        await cliCommands.SchemaAsync(
            TempFile("first name,%,2nd\na,b,c"), null, useAi: true, null, null, null, ClientFor(runner));

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("public string Firstname", prompt, StringComparison.Ordinal);
        Assert.Contains("TabularMap(Name = \"%\")", prompt, StringComparison.Ordinal);
        Assert.Contains("public string Property", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_MissingFile_ReportsAnErrorAndDoesNotCallTheModel()
    {
        var runner = new ScriptedRunner();
        await cliCommands.SchemaAsync("does-not-exist.csv", null, useAi: true, null, null, null, ClientFor(runner));

        Assert.Empty(runner.Prompts);
        Assert.Contains("File not found", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_ModelFailure_IsReportedRatherThanThrown()
    {
        await cliCommands.SchemaAsync(
            TempFile(SAMPLE_CSV), null, useAi: true, null, null, null, new LlmClient(LlmProvider.Google, null, new FailingRunner()));

        Assert.Contains("Schema generation failed", output.ToString(), StringComparison.Ordinal);
    }

    // ---- query -----------------------------------------------------------------

    [Fact]
    public async Task Query_SendsTheProfileAndSampleRowsAndShowsTheAnswer()
    {
        var runner = new ScriptedRunner("Alice is the oldest.");
        await cliCommands.QueryAsync(TempFile(SAMPLE_CSV), null, null, "who is oldest?", null, null, null, ClientFor(runner));

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("who is oldest?", prompt, StringComparison.Ordinal);
        Assert.Contains("Dataset Profile", prompt, StringComparison.Ordinal);
        Assert.Contains("| Name | Age |", prompt, StringComparison.Ordinal);
        Assert.Contains("Alice is the oldest.", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_EscapesPipesInSampleRows()
    {
        // An unescaped pipe would break the markdown table the model is shown.
        var runner = new ScriptedRunner("ok");
        await cliCommands.QueryAsync(
            TempFile("Name,Note\nAlice,\"x|y\""), ',', null, "q", null, null, null, ClientFor(runner));

        Assert.Contains("x\\|y", Assert.Single(runner.Prompts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_TreatsUnknownExtensionAsCsv()
    {
        var runner = new ScriptedRunner("ok");

        Assert.True(await cliCommands.QueryAsync(TempFile(SAMPLE_CSV, ".data"), ',', null,
            "count", null, null, null, ClientFor(runner)), output.ToString());

        Assert.Contains("| Alice | 30 |", Assert.Single(runner.Prompts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_ProfilesAllRowsButShowsOnlyTenSamples()
    {
        var runner = new ScriptedRunner("ok");
        string csv = "Name,Age\n" + string.Join('\n', Enumerable.Range(0, 200).Select(i => $"n{i},{i}"));

        Assert.True(await cliCommands.QueryAsync(
            TempFile(csv), null, null, "count the rows", null, null, null, ClientFor(runner)));

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("(200 rows)", prompt, StringComparison.Ordinal);
        Assert.Contains("| n9 | 9 |", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("| n10 | 10 |", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_Utf16_ProfilesAllRowsAndSamplesTen()
    {
        var runner = new ScriptedRunner("ok");
        string csv = "Name;Age\n" + string.Join('\n', Enumerable.Range(0, 20).Select(i => $"猫{i};{i}"));

        Assert.True(await cliCommands.QueryAsync(TempFile(csv, encoding: Encoding.BigEndianUnicode),
            null, null, "count", null, null, null, ClientFor(runner)));

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("(20 rows)", prompt, StringComparison.Ordinal);
        Assert.Contains("| 猫9 | 9 |", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("| 猫10 | 10 |", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Excel_ProfileAndQuery_UseSelectedSheetAndOnlySampleTenRows()
    {
        var runner = new ScriptedRunner("ok");
        string path = ExcelFile("Records", Enumerable.Range(0, 20).Select(i => new ExcelPerson
        {
            Name = $"n{i}",
            Age = i.ToString(CultureInfo.InvariantCulture)
        }));

        Assert.True(await cliCommands.ProfileAsync(path, null, "Records"), output.ToString());
        Assert.True(await cliCommands.QueryAsync(path, null, "Records", "count", null, null, null, ClientFor(runner)),
            output.ToString());

        string prompt = Assert.Single(runner.Prompts);
        Assert.Contains("(20 rows)", prompt, StringComparison.Ordinal);
        Assert.Contains("| n9 | 9 |", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("| n10 | 10 |", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Excel_RowBatches_PreserveBlankCells()
    {
        string path = ExcelFile("Records", [
            new ExcelPerson { Name = "Alice", Age = "30" },
            new ExcelPerson { Name = "Bob", Age = "" }
        ]);

        await using var source = ExcelRowBatchSource.Open(path, "Records");
        Assert.Equal(["Name", "Age"], source.Headers);
        Assert.Equal(["Alice", "30"], Assert.Single(await source.ReadBatchAsync(1)));
        Assert.Equal(["Bob", ""], Assert.Single(await source.ReadBatchAsync(2)));
        Assert.Empty(await source.ReadBatchAsync(1));
    }

    [Fact]
    public async Task Excel_EmptySheet_ProfilesAndTranslatesWithoutModelCalls()
    {
        string path = TempPath(".xlsx");
        HeroParser.Excel.Write<ExcelPerson>().WithSheetName("Records").WithoutHeader().ToFile(path, []);
        var runner = new ScriptedRunner();
        string outputPath = TempPath();

        Assert.True(await cliCommands.ProfileAsync(path, null, "Records"), output.ToString());
        Assert.True(await cliCommands.TranslateAsync(path, null, "Records", "unchanged", outputPath,
            batchSize: 2, null, null, null, ClientFor(runner)), output.ToString());

        Assert.Empty(runner.Prompts);
        Assert.Empty(File.ReadAllText(outputPath));
    }

    [Fact]
    public async Task Utf16_ProfileAndQuery_SupportMoreThanDefaultRowLimit()
    {
        var runner = new ScriptedRunner("ok");
        string csv = "Name,Age\n" + string.Concat(Enumerable.Range(0, 100_001).Select(i => $"n{i},{i}\n"));
        string path = TempFile(csv, encoding: Encoding.Unicode);

        Assert.True(await cliCommands.ProfileAsync(path, ',', null), output.ToString());
        Assert.True(await cliCommands.QueryAsync(path, ',', null, "count", null, null, null, ClientFor(runner)),
            output.ToString());
        Assert.Contains($"({100_001:N0} rows)", Assert.Single(runner.Prompts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_ProfilesLargeRowBeyondSamples()
    {
        var runner = new ScriptedRunner("ok");
        string csv = "Value\n" + string.Concat(Enumerable.Repeat("small\n", 10)) + new string('x', 600_000);

        Assert.True(await cliCommands.QueryAsync(
            TempFile(csv), ',', null, "count", null, null, null, ClientFor(runner)));

        Assert.Contains("(11 rows)", Assert.Single(runner.Prompts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_RejectsTruncatedUndetectableDelimiterSample()
    {
        var runner = new ScriptedRunner("ok");
        string csv = "\"" + new string('x', 70_000) + "\";B\n1;2";

        Assert.False(await cliCommands.QueryAsync(
            TempFile(csv), null, null, "count", null, null, null, ClientFor(runner)));

        Assert.Empty(runner.Prompts);
        Assert.Contains("specify --delimiter", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_MissingFile_ReportsAnError()
    {
        var runner = new ScriptedRunner();
        await cliCommands.QueryAsync("nope.csv", null, null, "q", null, null, null, ClientFor(runner));

        Assert.Empty(runner.Prompts);
        Assert.Contains("File not found", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_ModelFailure_IsReportedRatherThanThrown()
    {
        await cliCommands.QueryAsync(
            TempFile(SAMPLE_CSV), null, null, "q", null, null, null, new LlmClient(LlmProvider.Google, null, new FailingRunner()));

        Assert.Contains("Query failed", output.ToString(), StringComparison.Ordinal);
    }

    // ---- translate -------------------------------------------------------------

    [Fact]
    public async Task Translate_WritesTheModelsRowsToTheOutputFile()
    {
        var runner = new ScriptedRunner("{\"Name\":\"ALICE\",\"Age\":\"30\"}\n{\"Name\":\"BOB\",\"Age\":\"25\"}");
        string outputPath = TempPath();

        await cliCommands.TranslateAsync(
            TempFile(SAMPLE_CSV), null, null, "uppercase the names", outputPath, batchSize: 10, null, null, null, ClientFor(runner));

        string written = File.ReadAllText(outputPath);
        Assert.Contains("Name,Age", written, StringComparison.Ordinal);
        Assert.Contains("ALICE,30", written, StringComparison.Ordinal);
        Assert.Contains("BOB,25", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_HeaderComesFromTheFirstParsedObject()
    {
        // The model may rename or add columns; the output header has to follow it.
        var runner = new ScriptedRunner("{\"Upper\":\"ALICE\",\"Decade\":\"3\"}");
        string outputPath = TempPath();

        await cliCommands.TranslateAsync(
            TempFile("Name,Age\nAlice,30"), null, null, "t", outputPath, batchSize: 10, null, null, null, ClientFor(runner));

        Assert.StartsWith("Upper,Decade", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_EscapesInputAndWritesMixedJsonValues()
    {
        var runner = new ScriptedRunner("{\"Renamed\":\"caf\\u00e9\",\"Count\":12,\"Enabled\":true,\"Optional\":null}");
        string outputPath = TempPath();

        Assert.True(await cliCommands.TranslateAsync(
            TempFile("Name,Note\n\"A\"\"B\",\"line 1\nline 2\""), ',', null, "t", outputPath,
            batchSize: 1, null, null, null, ClientFor(runner)));

        string prompt = Assert.Single(runner.Prompts);
        int start = prompt.IndexOf('[', prompt.IndexOf("Input Rows (JSON):", StringComparison.Ordinal));
        int end = prompt.IndexOf("Instructions:", start, StringComparison.Ordinal);
        using var batch = JsonDocument.Parse(prompt[start..end].Trim());
        JsonElement row = batch.RootElement[0];
        // The model receives each field's value, not its CSV encoding.
        Assert.Equal("A\"B", row.GetProperty("Name").GetString());
        Assert.Equal("line 1\nline 2", row.GetProperty("Note").GetString());
        Assert.Equal("Renamed,Count,Enabled,Optional", File.ReadLines(outputPath).First());
        Assert.Contains("caf\u00e9,12,true,", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_DuplicateInputHeadersUseTheLastValueWithoutDuplicateJsonKeys()
    {
        var runner = new ScriptedRunner("{\"Name\":\"ok\",\"Other\":\"x\"}");

        Assert.True(await cliCommands.TranslateAsync(
            TempFile("Name,Other,Name\nfirst,x,last"), ',', null, "t", TempPath(),
            batchSize: 1, null, null, null, ClientFor(runner)));

        string prompt = Assert.Single(runner.Prompts);
        int start = prompt.IndexOf('[', prompt.IndexOf("Input Rows (JSON):", StringComparison.Ordinal));
        int end = prompt.IndexOf("Instructions:", start, StringComparison.Ordinal);
        using var batch = JsonDocument.Parse(prompt[start..end].Trim());
        JsonProperty[] properties = [.. batch.RootElement[0].EnumerateObject()];
        Assert.Equal(["Name", "Other"], properties.Select(property => property.Name));
        Assert.Equal("last", properties[0].Value.GetString());
        Assert.Equal("x", properties[1].Value.GetString());
    }

    [Fact]
    public async Task Translate_DuplicateOutputPropertiesDoNotReplaceExistingOutput()
    {
        string outputPath = TempPath();
        File.WriteAllText(outputPath, "previous result");

        // Progress rendering runs on a background task while translation reports errors.
        // Match the synchronized Console.Out behavior for this redirected StringWriter.
        AnsiConsoleApi.Current = new SystemConsole(TextWriter.Synchronized(output));
        var runner = new ScriptedRunner("{\"Name\":\"first\",\"Name\":\"second\"}");

        bool succeeded = await cliCommands.TranslateAsync(
            TempFile("Name\ninput"), ',', null, "t", outputPath,
            batchSize: 1, null, null, null, ClientFor(runner));

        // A negative result alone could come from an earlier input failure.
        Assert.Single(runner.Prompts);
        Assert.False(succeeded);
        Assert.Equal("previous result", File.ReadAllText(outputPath));
        Assert.Contains("Failed to parse output line", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_BatchesRowsAndCallsTheModelOncePerBatch()
    {
        var runner = new ScriptedRunner("{\"Name\":\"x\",\"Age\":\"1\"}\n{\"Name\":\"y\",\"Age\":\"2\"}",
            "{\"Name\":\"x\",\"Age\":\"1\"}\n{\"Name\":\"y\",\"Age\":\"2\"}",
            "{\"Name\":\"z\",\"Age\":\"3\"}");
        string csv = "Name,Age\n" + string.Join('\n', Enumerable.Range(0, 5).Select(i => $"n{i},{i}"));

        await cliCommands.TranslateAsync(
            TempFile(csv), null, null, "t", TempPath(), batchSize: 2, null, null, null, ClientFor(runner));

        // 5 rows in batches of 2 is three calls, the last one short.
        Assert.Equal(3, runner.Prompts.Count);
        Assert.Contains("Transform the input rows according to this prompt: \"t\"", runner.Prompts[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_Utf16_UsesConfiguredBatches()
    {
        var runner = new ScriptedRunner("{\"Name\":\"ok\"}\n{\"Name\":\"ok\"}", "{\"Name\":\"ok\"}");
        string outputPath = TempPath();

        Assert.True(await cliCommands.TranslateAsync(
            TempFile("Name\nA\nB\nC", encoding: Encoding.Unicode), null, null, "t",
            outputPath, batchSize: 2, null, null, null, ClientFor(runner)));

        Assert.Equal(2, runner.Prompts.Count);
        Assert.Contains("\"A\"", runner.Prompts[0], StringComparison.Ordinal);
        Assert.Contains("\"C\"", runner.Prompts[1], StringComparison.Ordinal);
        Assert.Contains("ok", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Excel_Translate_UsesSelectedSheetAndConfiguredBatches()
    {
        var runner = new ScriptedRunner(
            "{\"Name\":\"n0\",\"Age\":\"0\"}\n{\"Name\":\"n1\",\"Age\":\"1\"}",
            "{\"Name\":\"n2\",\"Age\":\"2\"}\n{\"Name\":\"n3\",\"Age\":\"3\"}",
            "{\"Name\":\"n4\",\"Age\":\"4\"}");
        string path = ExcelFile("Records", Enumerable.Range(0, 5).Select(i => new ExcelPerson
        {
            Name = $"n{i}",
            Age = i.ToString(CultureInfo.InvariantCulture)
        }));
        string outputPath = TempPath();

        Assert.True(await cliCommands.TranslateAsync(path, null, "Records", "unchanged", outputPath,
            batchSize: 2, null, null, null, ClientFor(runner)), output.ToString());

        Assert.Equal(3, runner.Prompts.Count);
        Assert.Contains("\"n0\"", runner.Prompts[0], StringComparison.Ordinal);
        Assert.Contains("\"n4\"", runner.Prompts[2], StringComparison.Ordinal);
        Assert.Equal(6, File.ReadLines(outputPath).Count());
        Assert.Contains("n4,4", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"Name\":\"only-one\"}")]
    [InlineData("{\"Name\":\"first\"}\n{\"Name\":\"second\"}\n{\"Name\":\"extra\"}")]
    public async Task Translate_RejectsWrongRecordCountWithoutReplacingOutput(string response)
    {
        var runner = new ScriptedRunner(response);
        string outputPath = TempPath();
        File.WriteAllText(outputPath, "previous result");

        Assert.False(await cliCommands.TranslateAsync(
            TempFile("Name\nA\nB\n"), ',', null, "t", outputPath, batchSize: 2, null, null, null, ClientFor(runner)));

        Assert.Equal("previous result", File.ReadAllText(outputPath));
    }

    [Fact]
    public async Task Translate_PreservesExistingUnixOutputMode()
    {
        if (OperatingSystem.IsWindows())
            return;

        string outputPath = TempPath();
        File.WriteAllText(outputPath, "previous result");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(outputPath, mode);

        Assert.True(await cliCommands.TranslateAsync(
            TempFile("Name\nAlice\n"), ',', null, "t", outputPath, batchSize: 1, null, null, null,
            ClientFor(new ScriptedRunner("{\"Name\":\"translated\"}"))));

        Assert.Equal(mode, File.GetUnixFileMode(outputPath));
    }

    [Fact]
    public async Task Translate_CountsAndReadsLargeRow()
    {
        var runner = new ScriptedRunner("{\"Value\":\"ok\"}");
        string csv = "Value\n" + new string('x', 600_000);
        string outputPath = TempPath();

        Assert.True(await cliCommands.TranslateAsync(
            TempFile(csv), ',', null, "t", outputPath, batchSize: 1, null, null, null, ClientFor(runner)));

        Assert.Single(runner.Prompts);
        Assert.Contains("ok", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_SkipsLinesThatAreNotJsonObjects()
    {
        var runner = new ScriptedRunner("Here you go:\n{\"Name\":\"ok\",\"Age\":\"1\"}\nthat's all");
        string outputPath = TempPath();

        await cliCommands.TranslateAsync(
            TempFile("Name,Age\nAlice,30"), null, null, "t", outputPath, batchSize: 10, null, null, null, ClientFor(runner));

        string written = File.ReadAllText(outputPath);
        Assert.Contains("ok,1", written, StringComparison.Ordinal);
        Assert.DoesNotContain("that's all", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_MalformedJsonLine_IsWarnedAboutAndSkipped()
    {
        var runner = new ScriptedRunner("{\"Name\":\"good\",\"Age\":\"1\"}\n{\"broken\": ");
        string outputPath = TempPath();

        await cliCommands.TranslateAsync(
            TempFile("Name,Age\nAlice,30"), null, null, "t", outputPath, batchSize: 10, null, null, null, ClientFor(runner));

        Assert.Contains("Failed to parse output line", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("good,1", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_MissingColumnInResponse_BecomesEmpty()
    {
        var runner = new ScriptedRunner("{\"Name\":\"a\",\"Age\":\"1\"}\n{\"Name\":\"b\"}");
        string outputPath = TempPath();

        await cliCommands.TranslateAsync(
            TempFile("Name,Age\nAlice,30\nBob,25"), null, null, "t", outputPath, batchSize: 10, null, null, null, ClientFor(runner));

        Assert.Contains("b,", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_MissingFile_ReportsAnError()
    {
        var runner = new ScriptedRunner();
        await cliCommands.TranslateAsync(
            "nope.csv", null, null, "t", TempPath(), batchSize: 10, null, null, null, ClientFor(runner));

        Assert.Empty(runner.Prompts);
        Assert.Contains("File not found", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_ModelFailure_IsReportedRatherThanThrown()
    {
        await cliCommands.TranslateAsync(
            TempFile(SAMPLE_CSV), null, null, "t", TempPath(), batchSize: 10, null, null, null,
            new LlmClient(LlmProvider.Google, null, new FailingRunner()));

        Assert.Contains("Translation pipeline failed", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translate_DoesNotOverwriteItsInput()
    {
        string input = TempFile(SAMPLE_CSV);
        var runner = new ScriptedRunner("{}");

        Assert.False(await cliCommands.TranslateAsync(
            input, null, null, "t", input, batchSize: 2, null, null, null, ClientFor(runner)));

        Assert.Equal(SAMPLE_CSV, File.ReadAllText(input));
        Assert.Empty(runner.Prompts);
    }

    private sealed class FailingRunner : ILlmCliRunner
    {
        public Task<string> RunAsync(string commandName, string arguments, string prompt, CancellationToken cancellationToken)
            => throw new InvalidOperationException("agent unavailable");
    }
}
