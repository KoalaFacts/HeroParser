using ModelContextProtocol;

namespace HeroParser.Cli.Mcp;

/// <summary>Limits the MCP tools to files inside the directories the server was started with.</summary>
internal sealed class McpFileAccess
{
    private const int MAX_LINKS = 40;

    private static readonly StringComparison pathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string[] roots;

    public McpFileAccess(IReadOnlyCollection<string> directories)
    {
        ArgumentOutOfRangeException.ThrowIfZero(directories.Count);
        roots = [.. directories.Select(OpenRoot)];
    }

    public string ResolveInput(string path)
    {
        string resolved = Resolve(path);
        return File.Exists(resolved) ? resolved : throw new McpException($"File not found: {path}");
    }

    public string ResolveNewFile(string path)
    {
        string resolved = Resolve(path);
        if (Path.Exists(resolved))
            throw new McpException($"Output already exists and is never overwritten: {path}");
        return Directory.Exists(Path.GetDirectoryName(resolved))
            ? resolved
            : throw new McpException($"Output directory does not exist: {path}");
    }

    /// <summary>Relative paths start at the first allowed directory; links are followed before the check.</summary>
    private string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException("A file path is required.");

        string resolved = FollowLinks(Path.GetFullPath(path, roots[0]));
        return Array.Exists(roots, root => IsInside(resolved, root))
            ? resolved
            : throw new McpException($"Path is outside the allowed directories: {path}. Allowed: {string.Join(", ", roots)}");
    }

    private static string OpenRoot(string directory)
    {
        string fullPath = Path.GetFullPath(directory);
        return Directory.Exists(fullPath)
            ? Path.TrimEndingDirectorySeparator(FollowLinks(fullPath))
            : throw new DirectoryNotFoundException($"Directory not found: {directory}");
    }

    private static bool IsInside(string path, string root)
        => path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, pathComparison);

    /// <summary>Resolves links in every part of the path, not only the last one.</summary>
    private static string FollowLinks(string fullPath)
    {
        for (int links = 0; links < MAX_LINKS; links++)
        {
            string? redirected = FollowFirstLink(fullPath);
            if (redirected is null)
                return fullPath;
            fullPath = redirected;
        }
        throw new McpException("Path has too many links.");
    }

    private static string? FollowFirstLink(string fullPath)
    {
        string root = Path.GetPathRoot(fullPath)!;
        string current = root;
        string[] parts = fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string parent = current;
            current = Path.Join(current, parts[i]);
            string? target = new FileInfo(current).LinkTarget;
            if (target is not null)
                return Path.GetFullPath(Path.Join([Path.GetFullPath(target, parent), .. parts[(i + 1)..]]));
        }
        return null;
    }
}
