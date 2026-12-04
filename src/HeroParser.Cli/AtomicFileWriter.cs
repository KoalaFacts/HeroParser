using System;
using System.IO;

namespace HeroParser.Cli;

/// <summary>Writes output files atomically via a same-directory staging file with cleanup on failure.</summary>
internal sealed class AtomicFileWriter
{
    public static void WriteEmptyFile(string outputPath)
    {
        CliCompressionFormat format = CliFileFormat.DetectCompression(outputPath);
        CliFileFormat.EnsureCompressionSupported(format);

        Write(outputPath, stagingPath =>
        {
            using (CliFileFormat.OpenWriteStream(stagingPath, format)) { }
        });
    }

    public static void Write(string outputPath, Action<string> writeToStaging)
    {
        string fullOutputPath = Path.GetFullPath(outputPath);
        string dir = Path.GetDirectoryName(fullOutputPath) ?? Directory.GetCurrentDirectory();
        if (dir.Length > 0)
            Directory.CreateDirectory(dir);

        UnixFileMode? existingMode = null;
        if (!OperatingSystem.IsWindows() && File.Exists(fullOutputPath))
        {
            try
            {
                existingMode = File.GetUnixFileMode(fullOutputPath);
            }
            catch (FileNotFoundException)
            {
                existingMode = null;
            }
        }

        string? stagingPath = Path.Join(dir, $".hp-{Guid.NewGuid():N}.tmp");
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                using var restrictedStaging = new FileStream(stagingPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }

            writeToStaging(stagingPath);

            if (!OperatingSystem.IsWindows() && existingMode is { } mode)
            {
                File.SetUnixFileMode(stagingPath, mode);
            }

            if (File.Exists(fullOutputPath))
                File.Replace(stagingPath, fullOutputPath, destinationBackupFileName: null);
            else
                File.Move(stagingPath, fullOutputPath);

            stagingPath = null;
        }
        finally
        {
            if (stagingPath is not null && File.Exists(stagingPath))
            {
                try
                {
                    File.Delete(stagingPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
            }
        }
    }
}
