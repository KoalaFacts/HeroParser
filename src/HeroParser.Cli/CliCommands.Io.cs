using System;
using System.IO;

namespace HeroParser.Cli;

internal sealed partial class CliCommands
{
    private static string GetFormatExtension(string path)
        => CliFileFormat.GetFormatExtension(path);

    private static bool IsCsvInput(string path)
        => CliFileFormat.IsCsvInput(path);

    private static bool IsExcelInput(string path)
        => CliFileFormat.IsExcelInput(path);

    private static CliCompressionFormat DetectCompressionFormat(string path)
        => CliFileFormat.DetectCompression(path);

    private static Stream OpenReadStream(string path, int bufferSize = 4096, FileOptions options = FileOptions.SequentialScan)
        => CliFileFormat.OpenReadStream(path, bufferSize, options);

    private static void WriteEmptyOutputFile(string outputPath)
        => AtomicFileWriter.WriteEmptyFile(outputPath);

    private static void WriteAtomically(string outputPath, Action<string> writeToStaging)
        => AtomicFileWriter.Write(outputPath, writeToStaging);

    private static Stream OpenWriteStream(string path, int bufferSize = 4096, FileOptions options = FileOptions.None)
        => CliFileFormat.OpenWriteStream(path, bufferSize, options);

    private static Stream OpenWriteStream(string path, CliCompressionFormat format, int bufferSize = 4096, FileOptions options = FileOptions.None)
        => CliFileFormat.OpenWriteStream(path, format, bufferSize, options);

    private static (byte[] Bytes, int Length) ReadCsvSample(string path)
    {
        var sample = new byte[64 * 1024];
        using var stream = OpenReadStream(path, bufferSize: 4096, FileOptions.SequentialScan);
        int length = 0;
        while (length < sample.Length)
        {
            int read = stream.Read(sample, length, sample.Length - length);
            if (read == 0)
                break;
            length += read;
        }
        return (sample, length);
    }
}
