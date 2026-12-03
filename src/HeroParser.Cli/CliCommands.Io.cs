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
    private enum CliCompressionFormat
    {
        None,
        GZip,
        Brotli,
        Zstandard
    }

    private static string GetFormatExtension(string path)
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

    private static bool IsCsvInput(string path)
        => GetFormatExtension(path) is ".csv" or ".tsv";

    private static bool IsExcelInput(string path)
        => Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase);

    private static CliCompressionFormat DetectCompressionFormat(string path)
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

    private static void EnsureCompressionSupported(CliCompressionFormat format)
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

    private static Stream OpenReadStream(string path, int bufferSize = 4096, FileOptions options = FileOptions.SequentialScan)
    {
        CliCompressionFormat format = DetectCompressionFormat(path);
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

    private static void WriteEmptyOutputFile(string outputPath)
    {
        CliCompressionFormat format = DetectCompressionFormat(outputPath);
        EnsureCompressionSupported(format);

        WriteAtomically(outputPath, stagingPath =>
        {
            using (OpenWriteStream(stagingPath, format)) { }
        });
    }

    private static void WriteAtomically(string outputPath, Action<string> writeToStaging)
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
            }
        }

        string? stagingPath = Path.Combine(dir, $".hp-{Guid.NewGuid():N}.tmp");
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
                catch
                {
                    // Best-effort cleanup of temp file
                }
            }
        }
    }

    private static Stream OpenWriteStream(string path, int bufferSize = 4096, FileOptions options = FileOptions.None)
        => OpenWriteStream(path, DetectCompressionFormat(path), bufferSize, options);

    private static Stream OpenWriteStream(string path, CliCompressionFormat format, int bufferSize = 4096, FileOptions options = FileOptions.None)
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

    private static bool IsUtf32LittleEndian(byte[] data, int length)
        => length >= 4 && data[0] == 0xFF && data[1] == 0xFE && data[2] == 0x00 && data[3] == 0x00;

    private static bool IsUtf32BigEndian(byte[] data, int length)
        => length >= 4 && data[0] == 0x00 && data[1] == 0x00 && data[2] == 0xFE && data[3] == 0xFF;

    private static bool IsUtf16LittleEndian(byte[] data, int length)
        => !IsUtf32LittleEndian(data, length) && length >= 2 && data[0] == 0xFF && data[1] == 0xFE;

    private static bool IsUtf16BigEndian(byte[] data, int length)
        => length >= 2 && data[0] == 0xFE && data[1] == 0xFF;

    private sealed class NonEmptyGZipWriteStream(FileStream inner, CompressionLevel level) : Stream
    {
        private static readonly byte[] emptyGzipMember =
            [0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

        private GZipStream? gzip;
        private bool disposed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !disposed && inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        private GZipStream EnsureGzip() => gzip ??= new GZipStream(inner, level, leaveOpen: true);

        public override void Flush()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            gzip?.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            return gzip is not null ? gzip.FlushAsync(cancellationToken) : Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            ObjectDisposedException.ThrowIf(disposed, this);
            if (count == 0)
                return;

            EnsureGzip().Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (buffer.IsEmpty)
                return;

            EnsureGzip().Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            EnsureGzip().WriteByte(value);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);
            if (count == 0)
                return Task.CompletedTask;

            return EnsureGzip().WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled(cancellationToken);
            if (buffer.IsEmpty)
                return ValueTask.CompletedTask;

            return EnsureGzip().WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                try
                {
                    if (gzip is not null)
                        gzip.Dispose();
                    else
                        inner.Write(emptyGzipMember);
                }
                finally
                {
                    inner.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (disposed)
                return;

            disposed = true;
            try
            {
                if (gzip is not null)
                    await gzip.DisposeAsync().ConfigureAwait(false);
                else
                    await inner.WriteAsync(emptyGzipMember).ConfigureAwait(false);
            }
            finally
            {
                await inner.DisposeAsync().ConfigureAwait(false);
            }

            GC.SuppressFinalize(this);
        }
    }
}
