using ModelContextProtocol;

namespace HeroParser.Cli.Mcp;

/// <summary>Limits the MCP tools to files inside the directories the server was started with.</summary>
internal sealed class McpFileAccess
{
    private const int MAX_LINKS = 40;

    private static readonly StringComparison pathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly AllowedRoot[] roots;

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

    /// <summary>
    /// Relative paths start at the first allowed directory. The path, and the target of every link in it, is compared
    /// with the allowed directories as text before the file system sees it: on Windows, only looking at a path such as
    /// \\host\share\file.csv already connects to that host and can send it the user's credentials.
    /// </summary>
    private string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException("A file path is required.");

        string next = path;
        string parent = roots[0].Real;
        for (int links = 0; links <= MAX_LINKS; links++)
        {
            (string root, string relative) = Locate(next, parent)
                ?? throw new McpException($"Path is outside the allowed directories: {path}. Allowed: {string.Join(", ", roots.Select(r => r.Real))}");
            if (FindLink(root, relative) is not { } link)
                return Path.Join(root, relative);
            next = Path.Join(link.Target, link.Remaining);
            parent = link.Parent;
        }
        throw new McpException("Path has too many links.");
    }

    /// <summary>Finds the allowed directory that contains the path by comparing text only.</summary>
    private (string Root, string Relative)? Locate(string path, string parent)
    {
        // GetFullPath asks the file system to expand names that contain '~', so check network and device paths first.
        if (OperatingSystem.IsWindows() && path is ['\\' or '/', '\\' or '/', ..]
            && !Array.Exists(roots, root => root.Contains(path.Replace('/', '\\'))))
            return null;

        string fullPath = Path.GetFullPath(path, parent);
        foreach (AllowedRoot root in roots)
        {
            if (root.TryGetRelative(fullPath, out string relative))
                return (root.Real, relative);
        }
        return null;
    }

    private static (string Target, string Parent, string Remaining)? FindLink(string root, string relative)
    {
        string current = root;
        string[] parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string parent = current;
            current = Path.Join(current, parts[i]);
            if (new FileInfo(current).LinkTarget is { } target)
                return (target, parent, Path.Join(parts[(i + 1)..]));
        }
        return null;
    }

    /// <summary>The user chose these directories, so their own links are followed without a check.</summary>
    private static AllowedRoot OpenRoot(string directory)
    {
        string given = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(given))
            throw new DirectoryNotFoundException($"Directory not found: {directory}");

        string real = given;
        for (int links = 0; links <= MAX_LINKS; links++)
        {
            string volume = Path.GetPathRoot(real)!;
            if (FindLink(volume, real[volume.Length..]) is not { } link)
                return new AllowedRoot(given, real);
            real = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Join(Path.GetFullPath(link.Target, link.Parent), link.Remaining)));
        }
        throw new IOException($"Directory has too many links: {directory}");
    }

    /// <summary>An allowed directory as the user wrote it and with its links resolved.</summary>
    private sealed record AllowedRoot(string Given, string Real)
    {
        public bool Contains(string fullPath) => TryGetRelative(fullPath, out _);

        public bool TryGetRelative(string fullPath, out string relative)
        {
            foreach (string root in new[] { Real, Given })
            {
                string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(prefix, pathComparison))
                {
                    relative = fullPath[prefix.Length..];
                    return true;
                }
            }
            relative = "";
            return false;
        }
    }
}
