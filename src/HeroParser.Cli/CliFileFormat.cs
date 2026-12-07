using System;
using System.IO;
using System.IO.Compression;
using HeroParser.SeparatedValues.Detection;

namespace HeroParser.Cli;

/// <summary>Supported transparent compression formats for CLI file I/O.</summary>
internal enum CliCompressionFormat
{
    None,
    GZip,
    Brotli,
    Zstandard
}

/// <summary>Resolves file formats and transparent compression streams for CLI file operations.</summary>
internal readonly struct CliFileFormat
{
    internal const int EXCEL_MAX_COLUMNS = 16_384;

    public static string GetFormatExtension(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".gz", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".br", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zst", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zstd", StringComparison.OrdinalIgnoreCase))
        {
            ext = Path.GetExtension(path[..^ext.Length]);
        }

        return ext.ToLowerInvariant();
    }

    public static bool IsCsvInput(string path)
        => GetFormatExtension(path) is ".csv" or ".tsv";

    public static bool IsExcelInput(string path)
        => Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase);

    public static CliCompressionFormat DetectCompression(string path)
    {
        if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            return CliCompressionFormat.GZip;
        if (path.EndsWith(".br", StringComparison.OrdinalIgnoreCase))
            return CliCompressionFormat.Brotli;
        if (path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase))
            return CliCompressionFormat.Zstandard;

        return CliCompressionFormat.None;
    }

    public static void EnsureCompressionSupported(CliCompressionFormat format)
    {
        if (format != CliCompressionFormat.Zstandard)
            return;

#if NET11_0_OR_GREATER
        if (OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
            throw new PlatformNotSupportedException("Transparent Zstandard (.zst) compression is not supported on browser or WASI platforms.");
#else
        throw new PlatformNotSupportedException("Transparent Zstandard (.zst) compression requires .NET 11 or later.");
#endif
    }

    public static Stream OpenReadStream(string path, int bufferSize = 4096, FileOptions options = FileOptions.SequentialScan)
    {
        CliCompressionFormat format = DetectCompression(path);
        EnsureCompressionSupported(format);

        var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, options);
        if (format == CliCompressionFormat.None)
            return fileStream;

        try
        {
            return format switch
            {
                CliCompressionFormat.GZip => new GZipStream(fileStream, CompressionMode.Decompress, leaveOpen: false),
                CliCompressionFormat.Brotli => new BrotliStream(fileStream, CompressionMode.Decompress, leaveOpen: false),
#if NET11_0_OR_GREATER
                CliCompressionFormat.Zstandard => (OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
                    ? throw new PlatformNotSupportedException("Transparent Zstandard (.zst) compression is not supported on browser or WASI platforms.")
                    : new ZstandardStream(fileStream, CompressionMode.Decompress, leaveOpen: false),
#endif
                _ => throw new NotSupportedException($"Compression format '{format}' is not supported.")
            };
        }
        catch
        {
            fileStream.Dispose();
            throw;
        }
    }

    public static Stream OpenWriteStream(string path, int bufferSize = 4096, FileOptions options = FileOptions.None)
        => OpenWriteStream(path, DetectCompression(path), bufferSize, options);

    public static Stream OpenWriteStream(string path, CliCompressionFormat format, int bufferSize = 4096, FileOptions options = FileOptions.None)
    {
        EnsureCompressionSupported(format);

        var fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, options);
        if (format == CliCompressionFormat.None)
            return fileStream;

        try
        {
            return format switch
            {
                CliCompressionFormat.GZip => new NonEmptyGZipWriteStream(fileStream, CompressionLevel.Fastest),
                CliCompressionFormat.Brotli => new BrotliStream(fileStream, CompressionLevel.Fastest, leaveOpen: false),
#if NET11_0_OR_GREATER
                CliCompressionFormat.Zstandard => (OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
                    ? throw new PlatformNotSupportedException("Transparent Zstandard (.zst) compression is not supported on browser or WASI platforms.")
                    : new ZstandardStream(fileStream, CompressionLevel.Fastest, leaveOpen: false),
#endif
                _ => throw new NotSupportedException($"Compression format '{format}' is not supported.")
            };
        }
        catch
        {
            fileStream.Dispose();
            throw;
        }
    }

    public static (byte[] Bytes, int Length) ReadCsvSample(string path)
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

    public static char DetectSchemaDelimiter(string path, byte[] sample, int length)
    {
        try
        {
            if (EncodingBomSniffer.Detect(sample.AsSpan(0, length)).IsMultiByte)
                return CsvDelimiterDetector.DetectDelimiter(EncodingBomSniffer.DecodeSample(sample.AsSpan(0, length)));

            return CsvDelimiterDetector.DetectDelimiter(sample.AsSpan(0, length));
        }
        catch (InvalidOperationException)
        {
            if (new FileInfo(path).Length > length)
                throw new InvalidOperationException("Cannot detect delimiter from the bounded sample; specify --delimiter explicitly.");
            return ',';
        }
    }
}
