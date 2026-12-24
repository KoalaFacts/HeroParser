using ModelContextProtocol;

namespace HeroParser.Cli.Mcp;

/// <summary>Runs one tool call and turns failures into messages the client can act on.</summary>
/// <remarks>The SDK hides the message of any exception other than <see cref="McpException"/>.</remarks>
internal readonly struct McpToolGuard(CancellationToken cancellationToken)
{
    public async Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        try
        {
            // File work is mostly synchronous; keep it off the protocol's message loop.
            return await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (McpException or OperationCanceledException))
        {
            throw new McpException(ex.Message, ex);
        }
    }

    /// <summary>Uses the requested delimiter, a tab for .tsv files, or the one detected from the start of the file.</summary>
    public static char ResolveDelimiter(string? requested, string file)
    {
        if (ParseDelimiter(requested) is { } delimiter)
            return delimiter;
        if (CliFileFormat.GetFormatExtension(file) == ".tsv")
            return '\t';
        var (sample, length) = CliFileFormat.ReadCsvSample(file);
        return CliFileFormat.DetectSchemaDelimiter(file, sample, length);
    }

    public static char? ParseDelimiter(string? delimiter) => delimiter switch
    {
        null or "" => null,
        "\\t" => '\t',
        [var single] => single,
        _ => throw new McpException("delimiter must be one character, or \\t for a tab.")
    };
}
