using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HeroParser.AI;
using HeroParser.Cli.AI;
using HeroParser.Excels.Reading.Data;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Validation;
using AnsiConsole = HeroParser.Console.AnsiConsole;
using BoxBorder = HeroParser.Console.BoxBorder;
using Color = HeroParser.Console.Color;
using Markup = HeroParser.Console.Markup;
using Panel = HeroParser.Console.Panel;
using PanelHeader = HeroParser.Console.PanelHeader;
using Style = HeroParser.Console.Style;
using SysConsole = System.Console;
using Table = HeroParser.Console.Table;
using TableBorder = HeroParser.Console.TableBorder;

namespace HeroParser.Cli;

internal sealed class CliCommands
{
    private readonly CliConsole console;
    private readonly CliInspectCommand inspectCommand;
    private readonly CliConvertCommand convertCommand;
    private readonly CliAiCommand aiCommand;

    public CliCommands()
    {
        console = new CliConsole();
        inspectCommand = new CliInspectCommand(console);
        convertCommand = new CliConvertCommand(console);
        aiCommand = new CliAiCommand(console);
    }

    public Task<bool> InspectAsync(string path, char? delimiter, int sampleRows, string? savePlanPath = null)
        => inspectCommand.InspectAsync(path, delimiter, sampleRows, savePlanPath);

    public bool Convert(string inputPath, string outputPath, char? delimiter, string? shapeName, string? sheet, CsvImportPlan? plan = null, int[]? widths = null)
        => convertCommand.Convert(inputPath, outputPath, delimiter, shapeName, sheet, plan, widths);

    public Task<bool> SchemaAsync(string path, char? delimiter, bool useAi, string? providerName, string? apiKey, string? model,
        LlmClient? aiClientOverride = null, CsvImportPlan? plan = null)
        => aiCommand.SchemaAsync(path, delimiter, useAi, providerName, apiKey, model, aiClientOverride, plan);

    public Task<bool> QueryAsync(string path, char? delimiter, string? sheet, string userQuery, string? providerName, string? apiKey, string? model, LlmClient? aiClientOverride = null)
        => aiCommand.QueryAsync(path, delimiter, sheet, userQuery, providerName, apiKey, model, aiClientOverride);

    public Task<bool> TranslateAsync(string path, char? delimiter, string? sheet, string transformPrompt, string outputPath, int batchSize, string? providerName, string? apiKey, string? model, LlmClient? aiClientOverride = null)
        => aiCommand.TranslateAsync(path, delimiter, sheet, transformPrompt, outputPath, batchSize, providerName, apiKey, model, aiClientOverride);

    public bool Detect(string path)
    {
        if (!File.Exists(path))
        {
            console.Error($"File not found: {path}");
            return false;
        }

        console.Info($"Analyzing delimiter and encoding for: {path}");

        try
        {
            var (bytes, length) = CliFileFormat.ReadCsvSample(path);
            DetectedBom bom = EncodingBomSniffer.Detect(bytes.AsSpan(0, length));
            string content = EncodingBomSniffer.DecodeSample(bytes.AsSpan(0, length));

            // Delimiter detection
            var detection = CsvDelimiterDetector.Detect(content);
            string readableDelimiter = detection.DetectedDelimiter switch
            {
                ',' => "Comma (,)",
                ';' => "Semicolon (;)",
                '|' => "Pipe (|)",
                '\t' => "Tab (\\t)",
                _ => $"Character '{detection.DetectedDelimiter}'"
            };

            // Display results in a table
            var table = new Table();
            table.Border(TableBorder.Rounded);
            table.AddColumn("[blue bold]Metadata Property[/]");
            table.AddColumn("[blue bold]Value[/]");

            table.AddRow("File Path", path);
            string encodingLabel = bom.Kind switch
            {
                BomKind.Utf32LittleEndian => "UTF-32 LE with BOM",
                BomKind.Utf32BigEndian => "UTF-32 BE with BOM",
                BomKind.Utf16LittleEndian => "UTF-16 LE with BOM",
                BomKind.Utf16BigEndian => "UTF-16 BE with BOM",
                BomKind.Utf8 => "UTF-8 with BOM",
                _ => "UTF-8 or ASCII (assumed)"
            };
            table.AddRow("Encoding", encodingLabel);
            table.AddRow("Detected Delimiter", readableDelimiter);

            string confColor = detection.Confidence >= 80 ? "green" : (detection.Confidence >= 50 ? "yellow" : "red");
            table.AddRow("Confidence Score", $"[{confColor}]{detection.Confidence}/100[/]");
            table.AddRow("Sampled Rows", detection.SampledRows.ToString());
            table.AddRow("Avg Columns/Row", detection.AverageDelimiterCount.ToString("F2"));

            SysConsole.WriteLine();
            console.Header("Detection Results");
            AnsiConsole.Write(table);

            var candTable = new Table();
            candTable.Border(TableBorder.Rounded);
            candTable.AddColumn("[blue bold]Delimiter Candidate[/]");
            candTable.AddColumn("[blue bold]Occurrences Across Sampled Lines[/]");

            foreach (var cand in detection.CandidateCounts)
            {
                string label = cand.Key switch
                {
                    ',' => "comma (,)",
                    ';' => "semicolon (;)",
                    '|' => "pipe (|)",
                    '\t' => "tab (\\t)",
                    _ => $"'{cand.Key}'"
                };
                candTable.AddRow(label, cand.Value.ToString());
            }

            SysConsole.WriteLine();
            console.Header("Delimiter Occurrence Counts");
            AnsiConsole.Write(candTable);
            SysConsole.WriteLine();

            if (detection.Confidence >= 80)
            {
                console.Success("Delimiter detected with high confidence.");
            }
            else
            {
                console.Warning("Low delimiter confidence. Please manually verify using --delimiter option.");
            }
            return true;
        }
        catch (Exception ex)
        {
            console.Error($"Detection failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> ValidateAsync(string path, char? delimiter, CsvImportPlan? plan = null, string? reportPath = null)
    {
        if (!File.Exists(path))
        {
            console.Error($"File not found: {path}");
            return false;
        }

        console.Info($"Running structural validation on: {path}");

        try
        {
            if (reportPath is not null && Path.GetFullPath(path).Equals(Path.GetFullPath(reportPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                console.Error("Validation report path must differ from the CSV input path.");
                return false;
            }

            if (plan is not null && !CliFileFormat.IsCsvInput(path))
            {
                console.Error("CSV import plans support .csv and .tsv UTF-8 input only.");
                return false;
            }

            var options = new CsvValidationOptions { MaxRows = 0 };
            if (delimiter.HasValue)
            {
                options = options with { Delimiter = delimiter.Value };
            }
            if (plan is not null)
            {
                options = plan.ToValidationOptions();
                var (sample, sampleLength) = CliFileFormat.ReadCsvSample(path);
                DetectedBom bom = EncodingBomSniffer.Detect(sample.AsSpan(0, sampleLength));
                if (bom.IsUtf32)
                {
                    console.Error("CSV import plans support UTF-8 only; this file has a UTF-32 BOM.");
                    return false;
                }
                if (bom.IsUtf16)
                {
                    console.Error("CSV import plans support UTF-8 only; this file has a UTF-16 BOM.");
                    return false;
                }
            }
            var result = await Csv.ValidateFileAsync(path, options).ConfigureAwait(false);

            if (reportPath is not null)
            {
                new CsvValidationReport(result).Save(reportPath);
                console.Info($"Saved validation report: {reportPath}");
            }

            if (result.IsValid)
            {
                var panel = new Panel(new Markup("[green]File structure is completely valid! No inconsistencies detected.[/]"))
                {
                    Header = new PanelHeader("[bold green] Validation Success [/]"),
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Green)
                };
                AnsiConsole.Write(panel);
            }
            else
            {
                var errTable = new Table();
                errTable.Border(TableBorder.Rounded);
                errTable.AddColumn("[red bold]Row[/]");
                errTable.AddColumn("[red bold]Validation Error Description[/]");

                int displayLimit = Math.Min(10, result.Errors.Count);
                for (int i = 0; i < displayLimit; i++)
                {
                    var err = result.Errors[i];
                    errTable.AddRow($"[red]{err.RowNumber}[/]", Markup.Escape(err.Message));
                }

                var panel = new Panel(errTable)
                {
                    Header = new PanelHeader($"[bold red] Validation Failed ({result.Errors.Count} Errors) [/]"),
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Red)
                };
                AnsiConsole.Write(panel);

                if (result.Errors.Count > displayLimit)
                {
                    console.Info($"... and {result.Errors.Count - displayLimit} more errors.");
                }
                if (result.StoppedEarly)
                    console.Warning("Validation stopped after reaching the error limit; later rows were not checked.");
            }
            return result.IsValid;
        }
        catch (Exception ex)
        {
            console.Error($"Validation failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> ProfileAsync(string path, char? delimiter, string? sheet)
    {
        if (!File.Exists(path))
        {
            console.Error($"File not found: {path}");
            return false;
        }

        console.Info($"Profiling dataset: {path}");

        try
        {
            List<DynamicColumnStats> statsList;
            int totalRows;
            if (CliFileFormat.IsExcelInput(path))
            {
                (_, statsList, totalRows, _) = ProfileExcel(path, sheet);
            }
            else
            {
                (_, statsList, totalRows) = await ProfileCsvAsync(path, delimiter).ConfigureAwait(false);
            }
            var filename = Path.GetFileName(path);

            var table = new Table();
            table.Border(TableBorder.Rounded);
            table.AddColumn("[blue bold]Column Name[/]");
            table.AddColumn("[blue bold]Inferred Type[/]");
            table.AddColumn("[blue bold]Null Density[/]");
            table.AddColumn("[blue bold]Statistics / Frequency Details[/]");

            foreach (var stats in statsList)
            {
                double nullPct = totalRows > 0 ? (double)stats.NullCount / totalRows * 100 : 0;
                string nullStr = stats.NullCount > 0 ? $"[yellow]{stats.NullCount} ({nullPct:F1}%)[/]" : "[green]0 (0%)[/]";
                string typeName = stats.InferTypeName();

                string detail = "";
                if (totalRows == 0)
                {
                    detail = "[grey]No data[/]";
                }
                else if (typeName == "Integer" || typeName == "Decimal")
                {
                    double minVal = stats.Min == double.MaxValue ? 0 : stats.Min;
                    double maxVal = stats.Max == double.MinValue ? 0 : stats.Max;
                    double avg = stats.NonNullCount > 0 ? stats.Sum / stats.NonNullCount : 0;
                    detail = $"Range: [[{minVal:N2} to {maxVal:N2}]], Avg: {avg:N2}";
                }
                else if (typeName == "Boolean")
                {
                    double truePct = totalRows > 0 ? (double)stats.TrueCount / totalRows * 100 : 0;
                    detail = $"True: {stats.TrueCount} ({truePct:F1}%), False: {stats.FalseCount} ({100 - truePct:F1}%)";
                }
                else
                {
                    int distinctCount = stats.ValueCounts.Count;
                    var sb = new StringBuilder();
                    sb.Append(stats.CategoriesTruncated
                        ? $"At least {distinctCount} distinct categories tracked. Top tracked: "
                        : $"{distinctCount} distinct categories. Top: ");
                    var topValues = stats.ValueCounts.OrderByDescending(v => v.Value).Take(3).ToList();
                    for (int j = 0; j < topValues.Count; j++)
                    {
                        double pct = (double)topValues[j].Value / totalRows * 100;
                        sb.Append($"\"{Markup.Escape(topValues[j].Key)}\" ({pct:F1}%)");
                        if (j < topValues.Count - 1) sb.Append(", ");
                    }
                    detail = sb.ToString();
                }

                table.AddRow(stats.Name, typeName, nullStr, detail);
            }

            SysConsole.WriteLine();
            console.Header($"Dataset Profile: {filename} ({totalRows:N0} rows)");
            AnsiConsole.Write(table);
            SysConsole.WriteLine();
            return true;
        }
        catch (Exception ex)
        {
            console.Error($"Profiling failed: {ex.Message}");
            return false;
        }
    }

    public bool Repair(string inputPath, string outputPath)
    {
        if (!File.Exists(inputPath))
        {
            console.Error($"Input file not found: {inputPath}");
            return false;
        }

        console.Info($"Repairing: {inputPath} -> {outputPath}");

        try
        {
            var text = File.ReadAllText(inputPath);
            var repaired = LlmRepair.RepairText(text);
            File.WriteAllText(outputPath, repaired);
            console.Success("Text repaired successfully (stripped markdown blocks & resolved unbalanced quotes).");
            return true;
        }
        catch (Exception ex)
        {
            console.Error($"Repair failed: {ex.Message}");
            return false;
        }
    }

    internal static (string[] Headers, List<DynamicColumnStats> Stats, int RowCount, List<string[]> SampleRows)
        ProfileExcel(string path, string? sheet)
    {
        using var reader = Excel.CreateDataReader(path,
            new ExcelDataReaderOptions { AllowMissingColumns = true }, sheet ?? "Sheet1");
        var headers = new string[reader.FieldCount];
        for (int i = 0; i < headers.Length; i++)
            headers[i] = reader.GetName(i);

        var profiler = new DynamicProfiler(headers);
        var sampleRows = new List<string[]>(10);
        int rowCount = 0;
        while (reader.Read())
        {
            rowCount++;
            string[]? sample = sampleRows.Count < 10 ? new string[headers.Length] : null;
            for (int i = 0; i < profiler.Columns.Count; i++)
            {
                string? value = reader.GetValue(i) as string;
                profiler.ObserveCell(i, value);
                sample?[i] = value ?? "";
            }
            if (sample is not null)
                sampleRows.Add(sample);
        }

        return (headers, profiler.Columns, rowCount, sampleRows);
    }

    internal static async Task<(string[] Headers, List<DynamicColumnStats> Stats, int RowCount)> ProfileCsvAsync(
        string path, char? delimiter)
    {
        var (sample, sampleLength) = CliFileFormat.ReadCsvSample(path);
        char detectedDelimiter = delimiter ?? CliFileFormat.DetectSchemaDelimiter(path, sample, sampleLength);
        await using var reader = Csv.Read()
            .WithDelimiter(detectedDelimiter)
            .WithMaxRows(int.MaxValue)
            .WithMaxRowSize(null)
            .AllowNewlinesInQuotes()
            .FromTextFileAsync(path);
        if (!await reader.MoveNextAsync().ConfigureAwait(false))
            return ([], [], 0);

        var header = reader.Current;
        var columnNames = new string[header.ColumnCount];
        for (int i = 0; i < columnNames.Length; i++)
            columnNames[i] = header[i].UnquoteToString();

        var profiler = new DynamicProfiler(columnNames);
        int rowCount = 0;
        while (await reader.MoveNextAsync().ConfigureAwait(false))
        {
            rowCount++;
            var row = reader.Current;
            for (int i = 0; i < profiler.Columns.Count; i++)
            {
                if (i < row.ColumnCount)
                {
                    var cell = row[i];
                    // A quoted field carries its quotes and doubled quotes in the raw span;
                    // profile the field's value, not its CSV encoding.
                    if (cell.Span is [(byte)'"', ..])
                        profiler.ObserveCell(i, cell.UnquoteToString());
                    else
                        profiler.ObserveCellUtf8(i, cell.Span);
                }
                else
                    profiler.ObserveCell(i, null);
            }
        }

        return (columnNames, profiler.Columns, rowCount);
    }
}
