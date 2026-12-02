using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Excels.Reading.Data;
using HeroParser.Htbs;
using HeroParser.SeparatedValues.Writing;
using Xunit;
using ExcelApi = global::HeroParser.Excel;
using HtbApi = global::HeroParser.Htb;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class V3Phase1ApiUnificationTests
{
    [GenerateBinder]
    public sealed class SampleRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    [GenerateBinder]
    public sealed class CsvHeaderRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private static SampleRow[] CreateSampleRows() =>
    [
        new() { Id = 1, Name = "Alpha" },
        new() { Id = 2, Name = "Beta" }
    ];

    private static async IAsyncEnumerable<SampleRow> CreateSampleRowsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var row in CreateSampleRows())
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return row;
        }
    }

    private static async IAsyncEnumerable<CsvHeaderRow> CreateCsvHeaderRowsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return new CsvHeaderRow { Id = 10, Name = "NoHeaderOne" };
        yield return new CsvHeaderRow { Id = 20, Name = "NoHeaderTwo" };
    }

    [Fact]
    public void Htb_ReadFromStream_DefaultsLeaveOpenTrue_AndHonorsLeaveOpenFalse()
    {
        byte[] bytes = HtbApi.WriteToBytes(CreateSampleRows());

        using var defaultStream = new MemoryStream(bytes);
        var defaultRead = HtbApi.Read<SampleRow>().FromStream(defaultStream).ToList();
        Assert.Equal(2, defaultRead.Count);
        Assert.True(defaultStream.CanRead);

        using var closingStream = new MemoryStream(bytes);
        var closedRead = HtbApi.Read<SampleRow>().FromStream(closingStream, leaveOpen: false).ToList();
        Assert.Equal(2, closedRead.Count);
        Assert.False(closingStream.CanRead);
    }

    [Fact]
    public async Task Htb_ReadFromStreamAsync_DefaultsLeaveOpenTrue_AndHonorsLeaveOpenFalse()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] bytes = HtbApi.WriteToBytes(CreateSampleRows());

        using var defaultStream = new MemoryStream(bytes);
        var defaultRead = new List<SampleRow>();
        await foreach (var item in HtbApi.Read<SampleRow>().FromStreamAsync(defaultStream, cancellationToken: ct))
        {
            defaultRead.Add(item);
        }
        Assert.Equal(2, defaultRead.Count);
        Assert.True(defaultStream.CanRead);

        using var closingStream = new MemoryStream(bytes);
        var closedRead = new List<SampleRow>();
        await foreach (var item in HtbApi.Read<SampleRow>().FromStreamAsync(closingStream, leaveOpen: false, cancellationToken: ct))
        {
            closedRead.Add(item);
        }
        Assert.Equal(2, closedRead.Count);
        Assert.False(closingStream.CanRead);
    }

    [Fact]
    public void Htb_WriteToStream_DefaultsLeaveOpenTrue_AndHonorsLeaveOpenFalse()
    {
        using var defaultStream = new MemoryStream();
        HtbApi.Write<SampleRow>().ToStream(defaultStream, CreateSampleRows());
        Assert.True(defaultStream.CanWrite);
        Assert.True(defaultStream.Length > 0);

        using var closingStream = new MemoryStream();
        HtbApi.Write<SampleRow>().ToStream(closingStream, CreateSampleRows(), leaveOpen: false);
        Assert.False(closingStream.CanWrite);
    }

    [Fact]
    public async Task Htb_WriteToStreamAsync_DefaultsLeaveOpenTrue_AndHonorsLeaveOpenFalse()
    {
        var ct = TestContext.Current.CancellationToken;

        using var defaultSyncStream = new MemoryStream();
        ValueTask syncTask = HtbApi.Write<SampleRow>().ToStreamAsync(defaultSyncStream, CreateSampleRows(), cancellationToken: ct);
        await syncTask;
        Assert.True(defaultSyncStream.CanWrite);

        using var closingSyncStream = new MemoryStream();
        await HtbApi.Write<SampleRow>().ToStreamAsync(closingSyncStream, CreateSampleRows(), leaveOpen: false, cancellationToken: ct);
        Assert.False(closingSyncStream.CanWrite);

        using var defaultAsyncStream = new MemoryStream();
        await HtbApi.Write<SampleRow>().ToStreamAsync(defaultAsyncStream, CreateSampleRowsAsync(ct), cancellationToken: ct);
        Assert.True(defaultAsyncStream.CanWrite);

        using var closingAsyncStream = new MemoryStream();
        await HtbApi.Write<SampleRow>().ToStreamAsync(closingAsyncStream, CreateSampleRowsAsync(ct), leaveOpen: false, cancellationToken: ct);
        Assert.False(closingAsyncStream.CanWrite);
    }

    [Fact]
    public async Task Htb_StaticWriteHelpers_AndBuilderToBytes_RoundTrip()
    {
        var ct = TestContext.Current.CancellationToken;
        var rows = CreateSampleRows();

        byte[] viaBuilderSync = HtbApi.Write<SampleRow>().ToBytes(rows);
        ValueTask<byte[]> builderAsyncEnumTask = HtbApi.Write<SampleRow>().ToBytesAsync(rows, ct);
        byte[] viaBuilderAsyncEnum = await builderAsyncEnumTask;
        byte[] viaBuilderAsyncSeq = await HtbApi.Write<SampleRow>().ToBytesAsync(CreateSampleRowsAsync(ct), ct);
        byte[] viaStaticSync = HtbApi.WriteToBytes(rows);
        byte[] viaStaticAsyncEnum = await HtbApi.WriteToBytesAsync(rows, cancellationToken: ct);
        byte[] viaStaticAsyncSeq = await HtbApi.WriteToBytesAsync(CreateSampleRowsAsync(ct), cancellationToken: ct);

        Assert.Equal(viaStaticSync, viaBuilderSync);
        Assert.Equal(viaStaticSync, viaBuilderAsyncEnum);
        Assert.Equal(viaStaticSync, viaBuilderAsyncSeq);
        Assert.Equal(viaStaticSync, viaStaticAsyncEnum);
        Assert.Equal(viaStaticSync, viaStaticAsyncSeq);

        using var stream1 = new MemoryStream();
        HtbApi.WriteToStream(stream1, rows);
        Assert.True(stream1.CanWrite);
        Assert.Equal(viaStaticSync, stream1.ToArray());

        using var stream2 = new MemoryStream();
        await HtbApi.WriteToStreamAsync(stream2, rows, cancellationToken: ct);
        Assert.True(stream2.CanWrite);
        Assert.Equal(viaStaticSync, stream2.ToArray());

        using var stream3 = new MemoryStream();
        await HtbApi.WriteToStreamAsync(stream3, CreateSampleRowsAsync(ct), cancellationToken: ct);
        Assert.True(stream3.CanWrite);
        Assert.Equal(viaStaticSync, stream3.ToArray());

        string dir = Path.Combine(Path.GetTempPath(), $"hero-v3-htb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string f1 = Path.Combine(dir, "sync.htb");
            string f2 = Path.Combine(dir, "async-enum.htb.gz");
            string f3 = Path.Combine(dir, "async-seq.htb.br");

            HtbApi.WriteToFile(f1, rows);
            await HtbApi.WriteToFileAsync(f2, rows, cancellationToken: ct);
            await HtbApi.WriteToFileAsync(f3, CreateSampleRowsAsync(ct), cancellationToken: ct);

            foreach (string path in (string[])[f1, f2, f3])
            {
                var readBack = HtbApi.Read<SampleRow>().FromFile(path).ToList();
                Assert.Equal(2, readBack.Count);
                Assert.Equal("Alpha", readBack[0].Name);
                Assert.Equal(2, readBack[1].Id);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CsvMultiSchema_FromStream_DefaultsLeaveOpenTrue_AndHonorsLeaveOpenFalse()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] csvBytes = "Kind,Id,Name\nrow,1,Alice\n"u8.ToArray();

        using var defaultStream = new MemoryStream(csvBytes);
        await using (var reader = Csv.Read().WithMultiSchema().WithDiscriminator("Kind").MapRecord<SampleRow>("row").FromStream(defaultStream))
        {
            Assert.True(await reader.MoveNextAsync(ct));
        }
        Assert.True(defaultStream.CanRead);

        using var closingStream = new MemoryStream(csvBytes);
        await using (var reader = Csv.Read().WithMultiSchema().WithDiscriminator("Kind").MapRecord<SampleRow>("row").FromStream(closingStream, leaveOpen: false))
        {
            Assert.True(await reader.MoveNextAsync(ct));
        }
        Assert.False(closingStream.CanRead);
    }

    [Fact]
    public async Task Excel_StreamReadersAndDataReaders_DefaultLeaveOpenTrue_AndHonorLeaveOpenFalse()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] xlsxBytes = ExcelApi.WriteToBytes(CreateSampleRows(), sheetName: "Items");

        // 1. Excel.Read<T>().FromStream / FromStreamAsync
        using (var s = new MemoryStream(xlsxBytes))
        {
            Assert.Equal(2, ExcelApi.Read<SampleRow>().FromStream(s).Count);
            Assert.True(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            Assert.Equal(2, ExcelApi.Read<SampleRow>().FromStream(s, leaveOpen: false).Count);
            Assert.False(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            var items = new List<SampleRow>();
            await foreach (var item in ExcelApi.Read<SampleRow>().FromStreamAsync(s, cancellationToken: ct))
                items.Add(item);
            Assert.Equal(2, items.Count);
            Assert.True(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            var items = new List<SampleRow>();
            await foreach (var item in ExcelApi.Read<SampleRow>().FromStreamAsync(s, leaveOpen: false, cancellationToken: ct))
                items.Add(item);
            Assert.Equal(2, items.Count);
            Assert.False(s.CanRead);
        }

        // 2. Excel.Read().FromStream
        using (var s = new MemoryStream(xlsxBytes))
        {
            Assert.Equal(2, ExcelApi.Read().FromStream(s).Count);
            Assert.True(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            Assert.Equal(2, ExcelApi.Read().FromStream(s, leaveOpen: false).Count);
            Assert.False(s.CanRead);
        }

        // 3. Excel.Read<T>().AllSheets().FromStream
        using (var s = new MemoryStream(xlsxBytes))
        {
            Assert.Single(ExcelApi.Read<SampleRow>().AllSheets().FromStream(s));
            Assert.True(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            Assert.Single(ExcelApi.Read<SampleRow>().AllSheets().FromStream(s, leaveOpen: false));
            Assert.False(s.CanRead);
        }

        // 4. Excel.Read().WithSheet<T>(...).FromStream
        using (var s = new MemoryStream(xlsxBytes))
        {
            var multi = ExcelApi.Read().WithSheet<SampleRow>("Items").FromStream(s);
            Assert.Equal(2, multi.Get<SampleRow>().Count);
            Assert.True(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            var multi = ExcelApi.Read().WithSheet<SampleRow>("Items").FromStream(s, leaveOpen: false);
            Assert.Equal(2, multi.Get<SampleRow>().Count);
            Assert.False(s.CanRead);
        }

        // 5. Excel.CreateDataReader(Stream) (both overloads)
        using (var s = new MemoryStream(xlsxBytes))
        {
            using (var dr = ExcelApi.CreateDataReader(s))
                Assert.True(dr.Read());
            Assert.True(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            using (var dr = ExcelApi.CreateDataReader(s, leaveOpen: false))
                Assert.True(dr.Read());
            Assert.False(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            using (var dr = ExcelApi.CreateDataReader(s, new ExcelDataReaderOptions()))
                Assert.True(dr.Read());
            Assert.True(s.CanRead);
        }
        using (var s = new MemoryStream(xlsxBytes))
        {
            using (var dr = ExcelApi.CreateDataReader(s, new ExcelDataReaderOptions(), leaveOpen: false))
                Assert.True(dr.Read());
            Assert.False(s.CanRead);
        }

        // 6. Excel.CreateDataReader(string path) disposes the owned FileStream on Dispose
        string tempFile = Path.Combine(Path.GetTempPath(), $"hero-v3-excel-dr-{Guid.NewGuid():N}.xlsx");
        try
        {
            await File.WriteAllBytesAsync(tempFile, xlsxBytes, ct);
            {
                using var dr1 = ExcelApi.CreateDataReader(tempFile);
                Assert.True(dr1.Read());
            }
            {
                using var dr2 = ExcelApi.CreateDataReader(tempFile, new ExcelDataReaderOptions());
                Assert.True(dr2.Read());
            }
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Excel_WriteToBytesAsync_ReturnsValueTask_WithCancellationTokenParameter()
    {
        var ct = TestContext.Current.CancellationToken;
        ValueTask<byte[]> bytesTask = ExcelApi.WriteToBytesAsync(CreateSampleRows(), sheetName: "Orders", cancellationToken: ct);
        byte[] bytes = await bytesTask;

        using var ms = new MemoryStream(bytes);
        var readBack = ExcelApi.Read<SampleRow>().FromSheet("Orders").FromStream(ms);
        Assert.Equal(2, readBack.Count);
        Assert.Equal("Beta", readBack[1].Name);
    }

    [Fact]
    public async Task CsvWriterBuilder_AsyncTerminals_HonorWithoutHeader_ViaAsyncStreamWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        CsvHeaderRow[] rows =
        [
            new() { Id = 10, Name = "NoHeaderOne" },
            new() { Id = 20, Name = "NoHeaderTwo" }
        ];

        using var msSyncEnum = new MemoryStream();
        await Csv.Write<CsvHeaderRow>().WithoutHeader().ToStreamAsync(msSyncEnum, rows, cancellationToken: ct);
        string text1 = Encoding.UTF8.GetString(msSyncEnum.ToArray());
        Assert.DoesNotContain("Id,Name", text1, StringComparison.Ordinal);
        Assert.Contains("10,NoHeaderOne", text1, StringComparison.Ordinal);

        using var msAsyncEnum = new MemoryStream();
        await Csv.Write<CsvHeaderRow>().WithoutHeader().ToStreamAsync(msAsyncEnum, CreateCsvHeaderRowsAsync(ct), cancellationToken: ct);
        string text2 = Encoding.UTF8.GetString(msAsyncEnum.ToArray());
        Assert.DoesNotContain("Id,Name", text2, StringComparison.Ordinal);
        Assert.Contains("20,NoHeaderTwo", text2, StringComparison.Ordinal);

        string tempFile = Path.Combine(Path.GetTempPath(), $"hero-v3-csv-nohdr-{Guid.NewGuid():N}.csv");
        try
        {
            await Csv.Write<CsvHeaderRow>().WithoutHeader().ToFileAsync(tempFile, CreateCsvHeaderRowsAsync(ct), ct);
            string fileText = await File.ReadAllTextAsync(tempFile, ct);
            Assert.DoesNotContain("Id,Name", fileText, StringComparison.Ordinal);
            Assert.Contains("10,NoHeaderOne", fileText, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
