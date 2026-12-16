using System.Globalization;
using System.Text;
using HeroParser.Cli;
using HeroParser.Tests.ConsoleUi;
using Xunit;
using AnsiConsoleApi = HeroParser.Console.AnsiConsole;
using SystemConsole = HeroParser.Console.SystemAnsiConsole;

namespace HeroParser.Tests.Cli;

/// <summary>
/// Covers the non-AI CLI commands: the conversion matrix, each command's missing-file and
/// failure reporting, and the reporting details that only appear for particular inputs.
///
/// These are what a user actually runs. Their happy paths were tested; the branches that
/// tell someone what went wrong were not, so a command could fail silently — or crash
/// where it meant to print an error — without any test noticing.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
[Collection(AnsiConsoleCurrentCollection.NAME)]
public sealed class CliCommandCoverageTests : IDisposable
{
    private readonly HeroParser.Console.IAnsiConsole previousConsole = AnsiConsoleApi.Current;
    private readonly CliCommands cliCommands = new();
    private readonly StringWriter output = new(CultureInfo.InvariantCulture);
    private readonly List<string> tempFiles = [];

    public CliCommandCoverageTests()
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
    }

    private string Output => output.ToString();

    private string TempFile(string contents, string extension = ".csv")
    {
        string path = TempPath(extension);
        File.WriteAllText(path, contents);
        return path;
    }

    private string TempPath(string extension = ".csv")
    {
        string path = Path.Join(Path.GetTempPath(), Path.GetRandomFileName() + extension);
        tempFiles.Add(path);
        return path;
    }

    // ---- inspect ---------------------------------------------------------------

    [Fact]
    public async Task Inspect_ReportsSampleEvidenceAndRaggedRows()
    {
        string path = TempFile("Name;Age\nAlice;30\nBob;\nCharlie\n");

        Assert.True(await cliCommands.InspectAsync(path, ';', 3));

        Assert.Contains("Delimiter evidence", Output, StringComparison.Ordinal);
        Assert.Contains("Sample type", Output, StringComparison.Ordinal);
        Assert.Contains("Row-width mismatches in sample", Output, StringComparison.Ordinal);
        Assert.Contains("Re-use parser setting: --delimiter \";\"", Output, StringComparison.Ordinal);
        Assert.Contains("not a full-file count", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_AutoDetectsDelimiterFromRegularSample()
    {
        string path = TempFile("Name;Age\nAlice;30\nBob;25\n");

        Assert.True(await cliCommands.InspectAsync(path, null, 2));

        Assert.Contains("confidence from", Output, StringComparison.Ordinal);
        Assert.Contains("Re-use parser setting: --delimiter \";\"", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_UsesUnquotedHeadersAndValues()
    {
        string path = TempFile("\"Name\",\"Age\",\"Active\"\n\"Alice \"\"A\"\"\",\"30\",\"true\"\n");

        Assert.True(await cliCommands.InspectAsync(path, ',', 1));

        Assert.Contains("Alice \"A\"", Output, StringComparison.Ordinal);
        Assert.Contains("Integer", Output, StringComparison.Ordinal);
        Assert.Contains("Boolean", Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Age\"", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_AllowsMoreThanOneHundredColumns()
    {
        string path = TempFile(string.Join(',', Enumerable.Range(0, 101).Select(i => $"C{i}")) + "\n" +
            string.Join(',', Enumerable.Repeat("1", 101)) + "\n");

        Assert.True(await cliCommands.InspectAsync(path, ',', 1));
        Assert.Contains("C100", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_ReportsItsColumnLimit()
    {
        string path = TempFile(string.Join(',', Enumerable.Range(0, 1001).Select(i => $"C{i}")) + "\n");

        Assert.False(await cliCommands.InspectAsync(path, ',', 1));
        Assert.Contains("more than 1000 columns", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_DetectsDelimiterOutsideQuotedText()
    {
        string path = TempFile("Name,Note\nAlice,\"x;y;z\"\nBob,\"p;q;r\"\n");

        Assert.True(await cliCommands.InspectAsync(path, null, 2));
        Assert.Contains("Re-use parser setting: --delimiter \",\"", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_DetectsDelimiterAcrossQuotedNewlines()
    {
        string path = TempFile("Name,Note\nAlice,\"x;y\nz\"\nBob,\"p;q\nr\"\n");

        Assert.True(await cliCommands.InspectAsync(path, null, 2));
        Assert.Contains("Re-use parser setting: --delimiter \",\"", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_EscapesTerminalControlsFromCsvContent()
    {
        string path = TempFile("Name,Value\n\u001b]52;c;AAAA\u0007,30\n");

        Assert.True(await cliCommands.InspectAsync(path, ',', 1));
        Assert.DoesNotContain("\u001b]52;c;AAAA\u0007", Output, StringComparison.Ordinal);
        Assert.Contains("\\u001B", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_StopsAtRequestedDataRows()
    {
        string path = TempFile("Name,Age\nAlice,30\nBob,25\nCharlie,invalid\n");

        Assert.True(await cliCommands.InspectAsync(path, ',', 2));

        Assert.DoesNotContain("Charlie", Output, StringComparison.Ordinal);
        Assert.Contains("Explicit --delimiter override", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_RequiresDelimiterForSingleColumnFile()
    {
        string path = TempFile("Name\nAlice\nBob\n");

        Assert.False(await cliCommands.InspectAsync(path, null, 2));
        Assert.Contains("Specify --delimiter", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_EmptyFileDoesNotClaimAHeader()
    {
        Assert.True(await cliCommands.InspectAsync(TempFile(""), null, 10));
        Assert.Contains("File is empty", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_RejectsUtf16AndExcel()
    {
        string utf16 = TempPath();
        File.WriteAllText(utf16, "Name,Age\nAlice,30\n", Encoding.Unicode);

        Assert.False(await cliCommands.InspectAsync(utf16, null, 10));
        Assert.Contains("UTF-16 BOM", Output, StringComparison.Ordinal);
        Assert.False(await cliCommands.InspectAsync(TempFile("", ".xlsx"), null, 10));
        Assert.Contains("CSV/TSV only", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_RejectsOtherExtensionsBeforeSavingPlan()
    {
        string plan = TempPath(".json");

        Assert.False(await cliCommands.InspectAsync(TempFile("Name,Age\nAlice,30\n", ".txt"), null, 1, plan));
        Assert.False(File.Exists(plan));
    }

    [Fact]
    public async Task Inspect_TabsAndMarkupInCellsAreSafe()
    {
        string path = TempFile("Name\tAge\n[red]\t30\n", ".tsv");

        Assert.True(await cliCommands.InspectAsync(path, null, 1));
        Assert.Contains("Tab", Output, StringComparison.Ordinal);
        Assert.Contains("[red]", Output, StringComparison.Ordinal);
    }

    // ---- detect ----------------------------------------------------------------

    [Theory]
    [InlineData("a;b;c\n1;2;3\n", "Semicolon")]
    [InlineData("a|b|c\n1|2|3\n", "Pipe")]
    [InlineData("a\tb\tc\n1\t2\t3\n", "Tab")]
    public void Detect_NamesEachDelimiterItRecognises(string csv, string expected)
    {
        cliCommands.Detect(TempFile(csv));
        Assert.Contains(expected, Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Detect_RaggedInput_WarnsAboutConfidence()
    {
        // Wildly inconsistent column counts leave the detector unsure, and the user needs
        // to be told rather than handed a guess.
        cliCommands.Detect(TempFile("a,b,c\n1,2\n3,4,5,6\n7,8,9\n"));
        Assert.Contains("Low delimiter confidence", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Detect_UndelimitedInput_ReportsTheFailure()
    {
        // With no consistent delimiter the detector refuses rather than guessing, and the
        // command has to turn that into a message instead of a stack trace.
        cliCommands.Detect(TempFile("one two three\nfour five\nsix\n"));
        Assert.Contains("Detection failed", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Detect_MissingFile_IsReported()
    {
        cliCommands.Detect("no-such-file.csv");
        Assert.Contains("File not found", Output, StringComparison.Ordinal);
    }

    // ---- validate --------------------------------------------------------------

    [Fact]
    public async Task Validate_MissingFile_IsReported()
    {
        Assert.False(await cliCommands.ValidateAsync("no-such-file.csv", null));
        Assert.Contains("File not found", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validate_ManyErrors_SummarisesTheRemainder()
    {
        // The table is capped, so the count of what it left out has to be reported.
        var rows = new List<string> { "a,b,c" };
        rows.AddRange(Enumerable.Range(0, 40).Select(i => $"{i},{i}"));

        Assert.False(await cliCommands.ValidateAsync(TempFile(string.Join('\n', rows) + "\n"), null));

        Assert.Contains("and ", Output, StringComparison.Ordinal);
        Assert.Contains("Validation Failed", Output, StringComparison.Ordinal);
    }

    // ---- profile ---------------------------------------------------------------

    [Fact]
    public async Task Profile_MissingFile_IsReported()
    {
        Assert.False(await cliCommands.ProfileAsync("no-such-file.csv", null, null));
        Assert.Contains("File not found", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Profile_HeaderOnlyFile_ReportsNoData()
    {
        Assert.True(await cliCommands.ProfileAsync(TempFile("a,b,c\n"), null, null));
        Assert.Contains("No data", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Profile_ManyCategories_LabelsDistinctCountAsLowerBound()
    {
        string csv = "Category,Value\n" + string.Join('\n', Enumerable.Range(0, 110).Select(i => $"value{i},1"));

        Assert.True(await cliCommands.ProfileAsync(TempFile(csv), null, null));

        Assert.Contains("At least 100 distinct categories tracked", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Profile_ByteObservedNumbers_PreserveRangesAndNulls()
    {
        string csv = "Amount,Label\n1,North\n2,North\n3.5,South\n,South\n";

        Assert.True(await cliCommands.ProfileAsync(TempFile(csv), ',', null));

        Assert.Contains("Decimal", Output, StringComparison.Ordinal);
        Assert.Contains("25.0%", Output, StringComparison.Ordinal);
        Assert.Contains("3.50", Output, StringComparison.Ordinal);
        Assert.Contains("North", Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Profile_QuotedValues_AreReportedUnquoted()
    {
        string csv = "\"Item\",Qty\n\"Gadget, large\",1\n\"Gadget, large\",2\n\"Say \"\"hi\"\"\",3\n";

        Assert.True(await cliCommands.ProfileAsync(TempFile(csv), ',', null));

        // The profile wraps each category in one pair of quotes for display; the CSV
        // encoding (outer quotes, doubled inner quotes) must not leak into the value.
        // The table may wrap after a category, so only assert within one category.
        Assert.Contains("\"Gadget, large\"", Output, StringComparison.Ordinal);
        Assert.Contains("\"Say \"hi\"\"", Output, StringComparison.Ordinal);
        Assert.Contains("Item", Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Item\"", Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"\"Gadget", Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"\"hi", Output, StringComparison.Ordinal);
    }

    // ---- convert ---------------------------------------------------------------

    [Fact]
    public void Convert_MissingInput_IsReported()
    {
        cliCommands.Convert("no-such-file.csv", TempPath(".jsonl"), null, null, null);
        Assert.Contains("Input file not found", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_CsvToJsonl_WithTheAnthropicShape()
    {
        string input = TempFile("Question,Answer\nwhy?,because\n");
        string outputPath = TempPath(".jsonl");

        cliCommands.Convert(input, outputPath, null, "anthropic", null);

        Assert.Contains("messages", File.ReadAllText(outputPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_CsvToFixedWidth_WritesAlignedText()
    {
        string input = TempFile("Name,Age\nAlice,30\nBob,25\n");
        string outputPath = TempPath(".txt");

        cliCommands.Convert(input, outputPath, null, null, null);

        string written = File.ReadAllText(outputPath);
        Assert.Contains("Alice", written, StringComparison.Ordinal);
        Assert.Contains("Converted", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_CsvToFixedWidth_UnquotesQuotedFields()
    {
        string input = TempFile("Name,Note\n\"Gadget, large\",\"Say \"\"hi\"\"\"\n");
        string outputPath = TempPath(".txt");

        cliCommands.Convert(input, outputPath, null, null, null);

        string written = File.ReadAllText(outputPath);
        Assert.Contains("Gadget, large", written, StringComparison.Ordinal);
        Assert.Contains("Say \"hi\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Gadget", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_FixedWidthToCsv_ExplainsWhyItCannot()
    {
        // Widths cannot be inferred from the text alone, so the CLI declines rather than guessing.
        cliCommands.Convert(TempFile("Alice 30\n", ".txt"), TempPath(".csv"), null, null, null);

        Assert.Contains("requires column widths", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_FixedWidthToCsv_WithWidths_WritesHeaderAndTrimmedFields()
    {
        string input = TempFile("Name  Age\nAlice 30 \nBob   25 \n", ".txt");
        string outputPath = TempPath(".csv");

        Assert.True(cliCommands.Convert(input, outputPath, null, null, null, widths: [6, 3]));

        string written = File.ReadAllText(outputPath);
        Assert.Contains("Name,Age", written, StringComparison.Ordinal);
        Assert.Contains("Alice,30", written, StringComparison.Ordinal);
        Assert.Contains("Bob,25", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_FixedWidthToJsonl_WithWidths_UsesTheFirstRowAsKeys()
    {
        string input = TempFile("Name  Age\nAlice 30 \n", ".txt");
        string outputPath = TempPath(".jsonl");

        Assert.True(cliCommands.Convert(input, outputPath, null, null, null, widths: [6, 3]));

        string written = File.ReadAllText(outputPath);
        Assert.Contains("\"Name\":\"Alice\"", written, StringComparison.Ordinal);
        Assert.Contains("\"Age\":\"30\"", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_FixedWidthToExcel_WithWidths_WritesHeaderAndRows()
    {
        string input = TempFile("Name  Age\nAlice 30 \nBob   25 \n", ".txt");
        string outputPath = TempPath(".xlsx");

        Assert.True(cliCommands.Convert(input, outputPath, null, null, "Data", widths: [6, 3]));

        var rows = HeroParser.Excel.Read().WithoutHeader().FromSheet("Data").FromFile(outputPath);
        Assert.Equal(3, rows.Count);
        Assert.Equal("Name", rows[0][0]);
        Assert.Equal("Age", rows[0][1]);
        Assert.Equal("Alice", rows[1][0]);
        Assert.Equal("30", rows[1][1]);
        Assert.Equal("Bob", rows[2][0]);
        Assert.Equal("25", rows[2][1]);
    }

    [Fact]
    public void Convert_WidthsWithNonFixedWidthInput_IsRejected()
    {
        cliCommands.Convert(TempFile("Name,Age\nAlice,30\n"), TempPath(".jsonl"), null, null, null, widths: [6, 3]);

        Assert.Contains("--widths is only valid for fixed-width", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_FixedWidthToUnsupportedOutput_IsReported()
    {
        Assert.False(cliCommands.Convert(TempFile("Alice 30\n", ".txt"), TempPath(".htb"), null, null, null, widths: [6, 3]));

        Assert.Contains("Unsupported conversion direction from Fixed-Width", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_UnsupportedDirection_IsReported()
    {
        cliCommands.Convert(TempFile("a,b\n", ".csv"), TempPath(".xyz"), null, null, null);
        Assert.Contains("Unsupported conversion direction", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_ExcelToCsv_WritesEveryRow()
    {
        string input = ExcelFile(new Person { Name = "Alice", Age = "30" });
        string outputPath = TempPath(".csv");

        cliCommands.Convert(input, outputPath, null, null, null);

        string written = File.ReadAllText(outputPath);
        Assert.Contains("Name,Age", written, StringComparison.Ordinal);
        Assert.Contains("Alice,30", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_ExcelToJsonl_UsesTheFirstRowAsKeys()
    {
        string input = ExcelFile(new Person { Name = "Alice", Age = "30" });
        string outputPath = TempPath(".jsonl");

        cliCommands.Convert(input, outputPath, null, null, null);

        string written = File.ReadAllText(outputPath);
        Assert.Contains("\"Name\":\"Alice\"", written, StringComparison.Ordinal);
        Assert.Contains("\"Age\":\"30\"", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_EmptyExcelSheet_IsReported()
    {
        string input = EmptyExcelFile();
        string outputPath = TempPath(".csv");

        cliCommands.Convert(input, outputPath, null, null, null);

        Assert.Contains("empty", Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, File.ReadAllText(outputPath));
    }

    [Fact]
    public void Convert_ExcelToAnUnsupportedFormat_IsReported()
    {
        cliCommands.Convert(ExcelFile(new Person { Name = "a", Age = "1" }), TempPath(".xyz"), null, null, null);
        Assert.Contains("Unsupported output extension", Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Convert_EmptyExcelToAnUnsupportedFormat_DoesNotCreateOutput()
    {
        string outputPath = TempPath(".xyz");

        Assert.False(cliCommands.Convert(EmptyExcelFile(), outputPath, null, null, null));
        Assert.False(File.Exists(outputPath));
    }

    // ---- repair ----------------------------------------------------------------

    [Fact]
    public void Repair_MissingInput_IsReported()
    {
        cliCommands.Repair("no-such-file.csv", TempPath());
        Assert.Contains("not found", Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Repair_StripsMarkdownFencing()
    {
        string input = TempFile("```csv\nName,Age\nAlice,30\n```\n");
        string outputPath = TempPath();

        cliCommands.Repair(input, outputPath);

        string written = File.ReadAllText(outputPath);
        Assert.DoesNotContain("```", written, StringComparison.Ordinal);
        Assert.Contains("Alice", written, StringComparison.Ordinal);
    }

    /// <summary>A record whose property names become the sheet's first row.</summary>
    public sealed class Person
    {
        public string Name { get; set; } = "";
        public string Age { get; set; } = "";
    }

    /// <summary>Writes a small workbook with a header row and returns its path.</summary>
    private string ExcelFile(params Person[] people)
    {
        string path = TempPath(".xlsx");
        HeroParser.Excel.Write<Person>().WithSheetName("Sheet1").ToFile(path, people);
        return path;
    }

    /// <summary>Writes a workbook whose sheet has no rows at all.</summary>
    private string EmptyExcelFile()
    {
        string path = TempPath(".xlsx");
        HeroParser.Excel.Write<Person>().WithSheetName("Sheet1").WithoutHeader().ToFile(path, []);
        return path;
    }
}
