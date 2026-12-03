using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HeroParser.AI;
using HeroParser.Conversion;
using HeroParser.Excels.Reading.Data;
using HeroParser.Excels.Xlsx;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Writing;
using HeroParser.Htbs.Records;
using HeroParser.JsonLines.Reading;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Validation;
using HeroParser.SeparatedValues.Writing;
using HeroParser.Cli.AI;
using AnsiConsole = HeroParser.Console.AnsiConsole;
using Color = HeroParser.Console.Color;
using Markup = HeroParser.Console.Markup;
using Panel = HeroParser.Console.Panel;
using Rule = HeroParser.Console.Rule;
using Style = HeroParser.Console.Style;
using Table = HeroParser.Console.Table;
using Text = HeroParser.Console.Text;
using ProgressBarColumn = HeroParser.Console.ProgressBarColumn;
using TaskDescriptionColumn = HeroParser.Console.TaskDescriptionColumn;
using PercentageColumn = HeroParser.Console.PercentageColumn;
using RemainingTimeColumn = HeroParser.Console.RemainingTimeColumn;
using SpinnerColumn = HeroParser.Console.SpinnerColumn;
using TableBorder = HeroParser.Console.TableBorder;
using BoxBorder = HeroParser.Console.BoxBorder;
using PanelHeader = HeroParser.Console.PanelHeader;
using SysConsole = System.Console;

namespace HeroParser.Cli;

internal sealed partial class CliCommands
{
    public async Task<bool> SchemaAsync(string path, char? delimiter, bool useAi, string? providerName, string? apiKey, string? model,
        LlmClient? aiClientOverride = null, CsvImportPlan? plan = null)
    {
        if (!File.Exists(path))
        {
            console.Error($"File not found: {path}");
            return false;
        }

        console.Info($"Generating schema for: {path}");

        try
        {
            if (plan is not null && !IsCsvInput(path))
            {
                console.Error("CSV import plans support .csv and .tsv UTF-8 input only.");
                return false;
            }

            var (sample, sampleLength) = ReadCsvSample(path);
            bool utf32 = IsUtf32LittleEndian(sample, sampleLength) || IsUtf32BigEndian(sample, sampleLength);
            bool utf16 = IsUtf16LittleEndian(sample, sampleLength) || IsUtf16BigEndian(sample, sampleLength);
            if (plan is not null && utf32)
            {
                console.Error("CSV import plans support UTF-8 only; this file has a UTF-32 BOM.");
                return false;
            }
            if (plan is not null && utf16)
            {
                console.Error("CSV import plans support UTF-8 only; this file has a UTF-16 BOM.");
                return false;
            }

            char effectiveDelimiter = delimiter ?? DetectSchemaDelimiter(path, sample, sampleLength, utf16);
            var schemaResult = await Csv.InferSchemaFileAsync(path, new CsvSchemaInferenceOptions
            {
                Delimiter = effectiveDelimiter,
                MaxColumnCount = plan is null ? 100 : 1000
            }).ConfigureAwait(false);
            if (plan is not null && schemaResult.Columns.Count != plan.ExpectedColumnCount)
            {
                console.Error($"CSV header has {schemaResult.Columns.Count} columns, but the import plan expects {plan.ExpectedColumnCount}.");
                return false;
            }

            console.Info($"Types inferred from {schemaResult.SampledRowCount} data rows (limit 100); this is not full-file validation.");

            var className = Path.GetFileNameWithoutExtension(path);
            // Replace non-alphanumeric for class name
            className = string.Concat(className.Where(char.IsLetterOrDigit));
            if (string.IsNullOrWhiteSpace(className)) className = "RecordModel";

            // Pascal case class name
            className = char.ToUpper(className[0]) + className[1..];

            var codeBuilder = new StringBuilder();
            codeBuilder.AppendLine("using System;");
            codeBuilder.AppendLine("using HeroParser.Attributes;");
            codeBuilder.AppendLine();
            codeBuilder.AppendLine("namespace HeroParser.Cli.Generated;");
            codeBuilder.AppendLine();
            codeBuilder.AppendLine("[GenerateBinder]");
            codeBuilder.AppendLine($"public sealed class {className}");
            codeBuilder.AppendLine("{");

            // Build a preview table for columns
            var schemaTable = new Table();
            schemaTable.Border(TableBorder.Rounded);
            schemaTable.AddColumn("[blue bold]Column Name[/]");
            schemaTable.AddColumn("[blue bold]Inferred Type[/]");
            schemaTable.AddColumn("[blue bold]Nullable[/]");
            schemaTable.AddColumn("[blue bold]Property Name[/]");

            foreach (var col in schemaResult.Columns)
            {
                var cSharpName = string.Concat(col.Name.Where(char.IsLetterOrDigit));
                if (string.IsNullOrEmpty(cSharpName)) cSharpName = "Property";
                cSharpName = char.ToUpper(cSharpName[0]) + cSharpName[1..];

                var propType = col.InferredType switch
                {
                    CsvInferredType.Integer => "int",
                    CsvInferredType.Long => "long",
                    CsvInferredType.Decimal => "double",
                    CsvInferredType.Boolean => "bool",
                    CsvInferredType.DateTime => "DateTime",
                    CsvInferredType.DateOnly => "DateOnly",
                    CsvInferredType.TimeOnly => "TimeOnly",
                    CsvInferredType.DateTimeOffset => "DateTimeOffset",
                    CsvInferredType.TimeSpan => "TimeSpan",
                    CsvInferredType.Guid => "Guid",
                    _ => "string"
                };

                schemaTable.AddRow(col.Name, propType, col.IsNullable ? "Yes" : "No", cSharpName);

                if (col.IsNullable && propType != "string")
                {
                    propType += "?";
                }

                codeBuilder.AppendLine($"    [TabularMap(Name = \"{col.Name.Replace("\"", "\\\"")}\")]");
                codeBuilder.AppendLine($"    public {propType} {cSharpName} {{ get; set; }}");
                codeBuilder.AppendLine();
            }

            codeBuilder.AppendLine("}");

            var localSchema = codeBuilder.ToString();

            SysConsole.WriteLine();
            console.Header("Schema Preview");
            AnsiConsole.Write(schemaTable);
            SysConsole.WriteLine();

            if (!useAi)
            {
                console.Header("Generated C# Class (Local Inference)");
                SysConsole.WriteLine(localSchema);
                console.Header("End of Class");
                return true;
            }

            // AI Schema Generation
            var filename = Path.GetFileName(path);
            var (headers, rows) = await ReadSchemaContextAsync(path, effectiveDelimiter, plan is null ? 100 : 1000).ConfigureAwait(false);
            var contextProfiler = new DynamicProfiler(headers);
            contextProfiler.ObserveRows(rows.Take(10));
            var contextCard = contextProfiler.GenerateContextCard(filename);

            var aiClient = aiClientOverride ?? LlmClient.CreateFromEnvironment(providerName, apiKey, model);

            string prompt = $"""
You are an expert compiler engineer and software architect.
Here is the dataset profile and sample rows:
{contextCard}

This profile covers at most the first 10 data rows, not the whole file.

Here is a basic inferred C# record class:
```csharp
{localSchema}
```

Task: Rewrite the C# record class to make it semantically rich and ready for production parsing in HeroParser:
1. Ensure property names are clean PascalCase matching the column meanings, mapped via `[TabularMap(Name = "...")]`.
2. Add bidirectional validators using the `[Validate(...)]` attribute where applicable. Validations support:
   - `NotNull = true` for non-nullable values
   - `NotEmpty = true` for string columns that should not be blank
   - `MinLength = X`, `MaxLength = Y`
   - `RangeMin = X`, `RangeMax = Y` for numeric columns
   - `Pattern = @"..."` for string regex matching (e.g. Email format, phone format, zip code)
3. Use specific types if observed data warrants it (e.g. use enums if a column has limited distinct categorical values, and define that enum).
4. Add XML docs (`/// <summary>...`) explaining each property's role.
5. Retain the `[GenerateBinder]` attribute on the class.

Output ONLY the complete C# code, wrapped inside a single C# markdown code block. Do not provide conversational text.
""";

            var response = await console.RunWithSpinnerAsync(
                "Querying LLM for schema optimizations",
                token => aiClient.AskAsync(prompt, token)
            );

            var repairedCode = LlmRepair.RepairText(response);
            SysConsole.WriteLine();
            console.Header("Generated AI-Optimized C# Class");
            SysConsole.WriteLine(repairedCode);
            console.Header("End of Class");
            return true;
        }
        catch (Exception ex)
        {
            console.Error($"Schema generation failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> QueryAsync(string path, char? delimiter, string? sheet, string userQuery, string? providerName, string? apiKey, string? model, LlmClient? aiClientOverride = null)
    {
        if (!File.Exists(path))
        {
            console.Error($"File not found: {path}");
            return false;
        }

        console.Info($"Loading dataset for AI Q&A...");

        try
        {
            string[] headers;
            List<string[]> sampleRows;
            var filename = Path.GetFileName(path);
            string card;
            if (!IsExcelInput(path))
            {
                var (sample, sampleLength) = ReadCsvSample(path);
                bool utf16 = IsUtf16LittleEndian(sample, sampleLength) || IsUtf16BigEndian(sample, sampleLength);
                char effectiveDelimiter = delimiter ?? DetectSchemaDelimiter(path, sample, sampleLength, utf16);
                var (streamHeaders, stats, totalRows) = await ProfileCsvAsync(path, effectiveDelimiter).ConfigureAwait(false);
                headers = streamHeaders;
                (_, sampleRows) = await ReadSchemaContextAsync(path, effectiveDelimiter, 100).ConfigureAwait(false);
                card = new DynamicProfiler(stats, totalRows).GenerateContextCard(filename);
            }
            else
            {
                (headers, var stats, var totalRows, sampleRows) = ProfileExcel(path, sheet);
                card = new DynamicProfiler(stats, totalRows).GenerateContextCard(filename);
            }

            // Format sample rows
            var sampleSb = new StringBuilder();
            sampleSb.AppendLine("| " + string.Join(" | ", headers) + " |");
            sampleSb.AppendLine("| " + string.Join(" | ", headers.Select(_ => "---")) + " |");
            foreach (var r in sampleRows.Take(10))
            {
                sampleSb.AppendLine("| " + string.Join(" | ", r.Select(c => c?.Replace("|", "\\|") ?? "")) + " |");
            }

            var aiClient = aiClientOverride ?? LlmClient.CreateFromEnvironment(providerName, apiKey, model);

            string prompt = $"""
You are a helpful data analyst querying a tabular dataset.
Here is the dataset profile card:
{card}

Here are the first 10 sample rows:
{sampleSb}

User Query: {userQuery}

Answer the query clearly and concisely based on the schema, stats, and sample rows. If you need to make numeric inferences or math calculations, show your step-by-step logic.
""";

            var response = await console.RunWithSpinnerAsync(
                "Analyzing dataset and generating answer",
                token => aiClient.AskAsync(prompt, token)
            );

            SysConsole.WriteLine();
            var panel = new Panel(new Text(response))
            {
                Header = new PanelHeader("[bold cyan] AI Query Response [/]"),
                Border = BoxBorder.Rounded,
                BorderStyle = new Style(Color.FromConsoleColor(ConsoleColor.Cyan))
            };
            AnsiConsole.Write(panel);
            SysConsole.WriteLine();
            return true;
        }
        catch (Exception ex)
        {
            console.Error($"Query failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> TranslateAsync(string path, char? delimiter, string? sheet, string transformPrompt, string outputPath, int batchSize, string? providerName, string? apiKey, string? model, LlmClient? aiClientOverride = null)
    {
        if (!File.Exists(path))
        {
            console.Error($"File not found: {path}");
            return false;
        }

        if (batchSize <= 0)
        {
            console.Error("Batch size must be positive.");
            return false;
        }
        if (Path.GetFullPath(path).Equals(Path.GetFullPath(outputPath),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            console.Error("Translation output path must differ from the input path.");
            return false;
        }

        console.Info($"Starting batch translation / transformation pipeline...");
        console.Info($"Output will be written to: {outputPath}");

        string? stagingPath = null;
        try
        {
            bool streamCsv = !IsExcelInput(path);
            char inputDelimiter = ',';
            if (streamCsv)
            {
                var (sample, sampleLength) = ReadCsvSample(path);
                bool utf16 = IsUtf16LittleEndian(sample, sampleLength) || IsUtf16BigEndian(sample, sampleLength);
                inputDelimiter = delimiter ?? DetectSchemaDelimiter(path, sample, sampleLength, utf16);
            }
            string[] headers;
            long totalRows;
            await using (IRowBatchSource counting = streamCsv
                ? await CsvRowBatchSource.OpenAsync(path, inputDelimiter).ConfigureAwait(false)
                : ExcelRowBatchSource.Open(path, sheet))
            {
                headers = counting.Headers;
                totalRows = await counting.CountRemainingRowsAsync().ConfigureAwait(false);
            }
            await using IRowBatchSource source = streamCsv
                ? await CsvRowBatchSource.OpenAsync(path, inputDelimiter).ConfigureAwait(false)
                : ExcelRowBatchSource.Open(path, sheet);
            var aiClient = aiClientOverride ?? LlmClient.CreateFromEnvironment(providerName, apiKey, model);

            var headersJoined = string.Join(",", headers);
            var duplicateInputColumns = new HashSet<string>(headers, StringComparer.Ordinal).Count == headers.Length
                ? null
                : headers.Select((name, index) => (name, index))
                    .GroupBy(column => column.name, StringComparer.Ordinal)
                    .Select(group => (Name: group.Key, Indexes: group.Select(column => column.index).ToArray()))
                    .ToArray();

            stagingPath = $"{Path.GetFullPath(outputPath)}.{Guid.NewGuid():N}.tmp";
            var stagingOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                stagingOptions.UnixCreateMode = File.Exists(outputPath)
                    ? File.GetUnixFileMode(outputPath)
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stagingStream = new FileStream(stagingPath, stagingOptions))
            using (var fileWriter = Csv.CreateStreamWriter(stagingStream,
                new CsvWriteOptions { Delimiter = delimiter ?? ',' }, leaveOpen: false))
            {

                bool isFirstBatch = true;
                string[] outputHeaders = headers;

                char openBrace = '{';
                char closeBrace = '}';
                var batchJsonBuffer = new ArrayBufferWriter<byte>();
                var responsePropertyNames = new HashSet<string>(StringComparer.Ordinal);

                await AnsiConsole.Progress()
                    .Columns([
                        new TaskDescriptionColumn(),
                    new ProgressBarColumn(),
                    new PercentageColumn(),
                    new RemainingTimeColumn(),
                    new SpinnerColumn()
                    ])
                    .StartAsync(async ctx =>
                    {
                        var progressTask = ctx.AddTask("[green]Transforming rows[/]", maxValue: totalRows);

                        for (long i = 0; i < totalRows; i += batchSize)
                        {
                            List<string[]> batch = await source.ReadBatchAsync(batchSize).ConfigureAwait(false);
                            if (batch.Count == 0)
                                throw new IOException("Input changed while translating; expected more rows.");
                            progressTask.Description = $"[green]Transforming rows {i + 1} to {Math.Min(i + batchSize, totalRows)} of {totalRows}[/]";

                            batchJsonBuffer.Clear();
                            using (var jsonWriter = new Utf8JsonWriter(batchJsonBuffer))
                            {
                                jsonWriter.WriteStartArray();
                                foreach (var r in batch)
                                {
                                    jsonWriter.WriteStartObject();
                                    if (duplicateInputColumns is null)
                                    {
                                        for (int c = 0; c < Math.Min(headers.Length, r.Length); c++)
                                            jsonWriter.WriteString(headers[c], r[c]);
                                    }
                                    else
                                    {
                                        foreach (var (name, indexes) in duplicateInputColumns)
                                        {
                                            for (int index = indexes.Length - 1; index >= 0; index--)
                                            {
                                                if (indexes[index] >= r.Length) continue;
                                                jsonWriter.WriteString(name, r[indexes[index]]);
                                                break;
                                            }
                                        }
                                    }
                                    jsonWriter.WriteEndObject();
                                }
                                jsonWriter.WriteEndArray();
                            }
                            string batchJson = Encoding.UTF8.GetString(batchJsonBuffer.WrittenSpan);

                            string prompt = $"""
You are a high-performance tabular data mapping agent. 
Task: Transform the input rows according to this prompt: "{transformPrompt}"

Input Columns: {headersJoined}
Input Rows (JSON):
{batchJson}

Instructions:
1. Process each row.
2. Return exactly one JSONL line per processed row. Each line must be a flat JSON object representing the columns of the row.
3. Keep the keys matching the columns (PascalCase or original header names) unless the instruction explicitly renames or adds fields.
4. Output ONLY the JSONL records. Do not output markdown code blocks (no ```json or ```), conversational text, or explanations. Each line must start with '{openBrace}' and end with '{closeBrace}'.
""";

                            // Call AI without inner status spinner, letting progress bar own rendering
                            var responseText = await aiClient.AskAsync(prompt).ConfigureAwait(false);

                            var cleaned = LlmRepair.RepairText(responseText);
                            var lines = cleaned.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                            int acceptedRows = 0;
                            foreach (var line in lines)
                            {
                                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("{")) continue;

                                try
                                {
                                    using var parsed = JsonDocument.Parse(line);
                                    JsonElement parsedObj = parsed.RootElement;
                                    if (parsedObj.ValueKind != JsonValueKind.Object) continue;

                                    if (isFirstBatch)
                                    {
                                        responsePropertyNames.Clear();
                                        var firstHeaders = new List<string>();
                                        foreach (JsonProperty property in parsedObj.EnumerateObject())
                                        {
                                            string name = property.Name;
                                            if (!responsePropertyNames.Add(name))
                                                throw new JsonException($"Duplicate property '{name}' in model output.");
                                            firstHeaders.Add(name);
                                        }
                                        isFirstBatch = false;
                                        outputHeaders = [.. firstHeaders];
                                        fileWriter.WriteRow(outputHeaders);
                                    }
                                    else
                                    {
                                        // Stable model schemas can be checked without allocating property-name strings per row.
                                        int propertyIndex = 0;
                                        bool sameOrder = true;
                                        foreach (JsonProperty property in parsedObj.EnumerateObject())
                                        {
                                            if (propertyIndex >= outputHeaders.Length || !property.NameEquals(outputHeaders[propertyIndex++]))
                                            {
                                                sameOrder = false;
                                                break;
                                            }
                                        }
                                        if (!sameOrder || propertyIndex != outputHeaders.Length)
                                        {
                                            responsePropertyNames.Clear();
                                            foreach (JsonProperty property in parsedObj.EnumerateObject())
                                            {
                                                if (!responsePropertyNames.Add(property.Name))
                                                    throw new JsonException($"Duplicate property '{property.Name}' in model output.");
                                            }
                                        }
                                    }

                                    var rowValues = new string[outputHeaders.Length];
                                    for (int colIndex = 0; colIndex < outputHeaders.Length; colIndex++)
                                    {
                                        rowValues[colIndex] = parsedObj.TryGetProperty(outputHeaders[colIndex], out JsonElement value)
                                            ? value.ValueKind switch
                                            {
                                                JsonValueKind.True => "true",
                                                JsonValueKind.False => "false",
                                                _ => value.ToString()
                                            }
                                            : "";
                                    }
                                    fileWriter.WriteRow(rowValues);
                                    acceptedRows++;
                                }
                                catch (Exception lineEx)
                                {
                                    AnsiConsole.MarkupLine($"[yellow]⚠ Failed to parse output line: {Markup.Escape(line)}. Error: {Markup.Escape(lineEx.Message)}[/]");
                                }
                            }

                            if (acceptedRows != batch.Count)
                                throw new InvalidDataException($"Model returned {acceptedRows} valid records for a batch of {batch.Count} rows.");

                            progressTask.Increment(batch.Count);
                        }

                        if ((await source.ReadBatchAsync(1).ConfigureAwait(false)).Count > 0)
                            throw new IOException("Input changed while translating; additional rows appeared.");

                        progressTask.Description = $"[green]Processed all {totalRows} rows[/]";
                    });
            }

            if (File.Exists(outputPath))
                File.Replace(stagingPath, outputPath, destinationBackupFileName: null);
            else
                File.Move(stagingPath, outputPath);
            stagingPath = null;
            console.Success($"Translation/transformation completed successfully. Saved to: {outputPath}");
            return true;
        }
        catch (Exception ex)
        {
            console.Error($"Translation pipeline failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (stagingPath is not null)
                File.Delete(stagingPath);
        }
    }

    private static char DetectSchemaDelimiter(string path, byte[] sample, int length, bool utf16)
    {
        try
        {
            if (IsUtf32LittleEndian(sample, length) || IsUtf32BigEndian(sample, length))
            {
                int payloadBytes = length - 4;
                int alignedBytes = payloadBytes - (payloadBytes % 4);
                Encoding utf32 = IsUtf32LittleEndian(sample, length)
                    ? Encoding.UTF32
                    : new UTF32Encoding(bigEndian: true, byteOrderMark: true);
                return CsvDelimiterDetector.DetectDelimiter(utf32.GetString(sample, 4, alignedBytes));
            }
            if (utf16)
            {
                int payloadBytes = length - 2;
                int alignedBytes = payloadBytes - (payloadBytes % 2);
                string text = IsUtf16LittleEndian(sample, length)
                    ? Encoding.Unicode.GetString(sample, 2, alignedBytes)
                    : Encoding.BigEndianUnicode.GetString(sample, 2, alignedBytes);
                return CsvDelimiterDetector.DetectDelimiter(text);
            }
            return CsvDelimiterDetector.DetectDelimiter(sample.AsSpan(0, length));
        }
        catch (InvalidOperationException)
        {
            if (new FileInfo(path).Length > length)
                throw new InvalidOperationException("Cannot detect delimiter from the bounded sample; specify --delimiter explicitly.");
            return ',';
        }
    }

    private static async Task<(string[] Headers, List<string[]> Rows)> ReadSchemaContextAsync(
        string path, char delimiter, int maxColumns)
    {
        await using var source = await CsvRowBatchSource.OpenAsync(path, delimiter, maxColumns).ConfigureAwait(false);
        var rows = await source.ReadBatchAsync(10).ConfigureAwait(false);
        return (source.Headers, rows);
    }
}
