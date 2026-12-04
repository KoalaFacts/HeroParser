using System.IO.Compression;
using System.Text;
using HeroParser.Cli;
using Xunit;

namespace HeroParser.Tests.Cli;

[Trait("Category", "Unit")]
public class CliIoComponentsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "hp-cli-io-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("data.csv", ".csv", true, false, nameof(CliCompressionFormat.None))]
    [InlineData("data.TSV.GZ", ".tsv", true, false, nameof(CliCompressionFormat.GZip))]
    [InlineData("data.csv.br", ".csv", true, false, nameof(CliCompressionFormat.Brotli))]
    [InlineData("out.jsonl.zst", ".jsonl", false, false, nameof(CliCompressionFormat.Zstandard))]
    [InlineData("out.jsonl.zstd", ".jsonl", false, false, nameof(CliCompressionFormat.Zstandard))]
    [InlineData("book.xlsx", ".xlsx", false, true, nameof(CliCompressionFormat.None))]
    public void CliFileFormat_InspectsExtensionAndCompression(
        string path,
        string expectedExt,
        bool expectedCsv,
        bool expectedExcel,
        string expectedCompression)
    {
        Assert.Equal(expectedExt, CliFileFormat.GetFormatExtension(path));
        Assert.Equal(expectedCsv, CliFileFormat.IsCsvInput(path));
        Assert.Equal(expectedExcel, CliFileFormat.IsExcelInput(path));
        Assert.Equal(Enum.Parse<CliCompressionFormat>(expectedCompression), CliFileFormat.DetectCompression(path));
    }

    [Fact]
    public async Task NonEmptyGZipWriteStream_EmptySyncAndAsync_EmitsValidEmptyGZipStream()
    {
        Directory.CreateDirectory(tempDir);
        string syncPath = Path.Combine(tempDir, "empty-sync.gz");
        string asyncPath = Path.Combine(tempDir, "empty-async.gz");

        using (var fs = new FileStream(syncPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (new NonEmptyGZipWriteStream(fs, CompressionLevel.Fastest))
        {
        }

        await using (var fs = new FileStream(asyncPath, FileMode.Create, FileAccess.Write, FileShare.None))
        await using (new NonEmptyGZipWriteStream(fs, CompressionLevel.Fastest))
        {
        }

        Assert.True(new FileInfo(syncPath).Length > 0);
        Assert.True(new FileInfo(asyncPath).Length > 0);

        string[] emptyPaths = [syncPath, asyncPath];
        foreach (string p in emptyPaths)
        {
            using var read = CliFileFormat.OpenReadStream(p);
            using var reader = new StreamReader(read, Encoding.UTF8);
            Assert.Equal(string.Empty, reader.ReadToEnd());
        }
    }

    [Fact]
    public void NonEmptyGZipWriteStream_WritesRoundTripThroughGZip()
    {
        Directory.CreateDirectory(tempDir);
        string gzPath = Path.Combine(tempDir, "payload.txt.gz");

        using (var fs = new FileStream(gzPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var gz = new NonEmptyGZipWriteStream(fs, CompressionLevel.Fastest))
        {
            gz.Write("hello "u8);
            byte[] tail = "world"u8.ToArray();
            gz.Write(tail, 0, tail.Length);
            gz.WriteByte((byte)'!');
        }

        using var read = CliFileFormat.OpenReadStream(gzPath);
        using var reader = new StreamReader(read, Encoding.UTF8);
        Assert.Equal("hello world!", reader.ReadToEnd());
    }

    [Fact]
    public void AtomicFileWriter_WritesReplacesAndCleansStagingOnError()
    {
        Directory.CreateDirectory(tempDir);
        string targetPath = Path.Combine(tempDir, "nested", "out.txt");

        AtomicFileWriter.Write(targetPath, staging => File.WriteAllText(staging, "v1"));
        Assert.Equal("v1", File.ReadAllText(targetPath));

        AtomicFileWriter.Write(targetPath, staging => File.WriteAllText(staging, "v2"));
        Assert.Equal("v2", File.ReadAllText(targetPath));

        Assert.Throws<InvalidOperationException>(() =>
            AtomicFileWriter.Write(targetPath, staging =>
            {
                File.WriteAllText(staging, "partial");
                throw new InvalidOperationException("boom");
            }));

        Assert.Equal("v2", File.ReadAllText(targetPath));
        string[] leftovers = Directory.GetFiles(Path.Combine(tempDir, "nested"), ".hp-*.tmp");
        Assert.Empty(leftovers);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }
}
