using System.ComponentModel;
using ModelContextProtocol;

namespace HeroParser.Cli.Mcp;

/// <summary>MCP tool that converts a file into a new file and never overwrites an existing one.</summary>
internal sealed class McpConvertTool(McpFileAccess files)
{
    [Description("Converts a file to a new file; the extensions choose the formats. Supported: csv/tsv to jsonl, xlsx, htb or txt (fixed-width); jsonl to csv, tsv or xlsx; htb to csv or tsv; xlsx to csv or jsonl; txt (fixed-width, needs widths) to csv, tsv, jsonl or xlsx. Fails if the output file exists.")]
    public Task<McpConvertResult> ConvertFileAsync(
        [Description("Input file path; relative paths start at the first allowed directory")] string inputPath,
        [Description("Path of the new file; its directory must exist")] string outputPath,
        [Description("Delimiter of the CSV side: one character, or \\t for a tab. Default: tab for .tsv; otherwise detected for input and a comma for output")] string? delimiter = null,
        [Description("Excel sheet name. Default: the first sheet for input, Sheet1 for output")] string? sheet = null,
        [Description("Column widths in characters, for fixed-width .txt input only")] int[]? widths = null,
        [Description("JSONL layout for CSV input: openai (System, Question, Answer columns) or anthropic (Question, Answer columns). Default: one object per row")] string? shape = null,
        CancellationToken cancellationToken = default)
        => new McpToolGuard(cancellationToken).RunAsync(() =>
        {
            string input = files.ResolveInput(inputPath);
            string output = files.ResolveNewFile(outputPath);
            if (shape is not (null or "openai" or "anthropic"))
                throw new McpException("shape must be openai or anthropic.");
            if (widths is not null && (widths.Length is 0 or > CliFileFormat.EXCEL_MAX_COLUMNS
                || Array.Exists(widths, width => width <= 0) || widths.Sum(width => (long)width) > int.MaxValue))
                throw new McpException("widths must be a list of positive integers.");

            if (widths is null && CliFileFormat.GetFormatExtension(input) == ".txt")
                throw new McpException("Fixed-width .txt input needs widths, for example [6, 12, 4].");

            char? usedDelimiter = CliFileFormat.IsCsvInput(input)
                ? McpToolGuard.ResolveDelimiter(delimiter, input)
                : McpToolGuard.ParseDelimiter(delimiter);
            if (CliFileFormat.IsExcelInput(input))
                sheet ??= Excel.GetSheetNames(input).FirstOrDefault();

            return Task.FromResult(Convert(input, output, usedDelimiter, shape, sheet, widths));
        });

    /// <summary>Converts next to the output and then moves, so a failure leaves nothing behind and an existing file is kept.</summary>
    private static McpConvertResult Convert(string input, string output, char? delimiter, string? shape, string? sheet, int[]? widths)
    {
        // The conversion picks the format from the file name, so the staging name keeps the output's extensions.
        string staging = Path.Join(Path.GetDirectoryName(output), $".hp-{Guid.NewGuid():N}-{Path.GetFileName(output)}");
        try
        {
            var messages = new List<string>();
            if (!new CliConvertCommand(new CliConsole(messages)).Convert(input, staging, delimiter, shape, sheet, widths: widths))
                throw new McpException(messages.Count > 0 ? messages[^1].Replace(staging, output) : "Conversion failed.");

            File.Move(staging, output, overwrite: false);
            return new McpConvertResult(input, output, new FileInfo(output).Length);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
