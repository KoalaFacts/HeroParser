using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Writing;
using Xunit;
using JsonlApi = HeroParser.Jsonl;

namespace HeroParser.Tests.JsonLines;

[GenerateBinder]
public class EdgeRecord
{
    public string? Padding { get; set; }
    public string? Text { get; set; }
    public int Id { get; set; }
}

[GenerateBinder]
public class UnsupportedPropertyRecord
{
    public int Id
    {
        get => throw new NotSupportedException("no value");
        set => throw new NotSupportedException("no value");
    }
}

[JsonSerializable(typeof(EdgeRecord))]
[JsonSerializable(typeof(UnsupportedPropertyRecord))]
internal partial class EdgeContext : JsonSerializerContext;

/// <summary>Buffer ends, failed streams and malformed lines, which random records rarely hit.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlGeneratedCodeEdgeTests
{
    // Several times the first buffer, so that text ends at every distance from a buffer end.
    private const int LONGEST_PADDING = 9000;

    public static TheoryData<string> Encoders => ["default", "relaxed", "all"];

    [Theory]
    [MemberData(nameof(Encoders))]
    public void Write_CharactersOutsideTheBasicPlane_FitAtEveryBufferPosition(string encoderName)
    {
        JavaScriptEncoder encoder = encoderName switch
        {
            "relaxed" => JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            "all" => JavaScriptEncoder.Create(UnicodeRanges.All),
            _ => JavaScriptEncoder.Default
        };
        var options = new JsonSerializerOptions { Encoder = encoder };
        string padding = new('x', LONGEST_PADDING);

        for (int length = 0; length <= LONGEST_PADDING; length++)
        {
            // Around the powers of two every length counts; elsewhere a sample is enough.
            int distance = (length + 100) % 1024;
            if (distance > 140 && length % 97 != 0)
                continue;
            var record = new EdgeRecord { Padding = padding[..length], Text = "😀é😀", Id = length };

            string text = JsonlApi.WriteToText([record], new JsonlWriteOptions { SerializerOptions = options });

            Assert.Equal(JsonSerializer.Serialize(record, options), text);
        }
    }

    [Theory]
    [InlineData("{\"x\":1{\"Padding\":\"a\"}")]
    [InlineData("{\"x\":[]{\"Padding\":\"a\"}")]
    [InlineData("{\"x\":1,{\"Padding\":\"a\"}")]
    [InlineData("{\"x\":1 \"Padding\":\"a\"}")]
    [InlineData("{\"Padding\":\"a\"{\"Text\":\"b\"}")]
    [InlineData("{{\"Padding\":\"a\"}")]
    [InlineData("{,\"Padding\":\"a\"}")]
    [InlineData("{\"Padding\":\"a\",}")]
    public void Read_MisplacedBraceOrComma_Fails(string line)
    {
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize(line, EdgeContext.Default.EdgeRecord));

        Assert.Throws<JsonlException>(() => JsonlApi.DeserializeRecords<EdgeRecord>(line).ToList());
        Assert.Throws<JsonlException>(() => JsonlApi.DeserializeRecords(line, EdgeContext.Default.EdgeRecord).ToList());
    }

    [Fact]
    public void Read_UnknownPropertyFirst_ReadsTheRest()
    {
        EdgeRecord record = Assert.Single(JsonlApi.DeserializeRecords("{\"x\":1,\"Padding\":\"a\",\"Text\":\"b\",\"Id\":3}", EdgeContext.Default.EdgeRecord).ToList());

        Assert.Equal(("a", "b", 3), (record.Padding, record.Text, record.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteRecord_AfterAFailedStreamWrite_CanBeRepeated(bool isAsync)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using var stream = new FailingStream();
        await using var writer = new JsonlStreamWriter(stream, new JsonlWriteOptions { MaxRowCount = 2 }, leaveOpen: true);

        for (int id = 1; id <= 2; id++)
        {
            var record = new EdgeRecord { Id = id };
            long bytesBefore = writer.BytesWritten;
            stream.Fails = true;
            if (isAsync)
                await Assert.ThrowsAsync<IOException>(async () => await writer.WriteRecordAsync(record, EdgeContext.Default.EdgeRecord, cancellationToken));
            else
                Assert.Throws<IOException>(() => writer.WriteRecord(record, EdgeContext.Default.EdgeRecord));
            Assert.Equal((id - 1, bytesBefore), (writer.RecordsWritten, writer.BytesWritten));

            stream.Fails = false;
            if (isAsync)
                await writer.WriteRecordAsync(record, EdgeContext.Default.EdgeRecord, cancellationToken);
            else
                writer.WriteRecord(record, EdgeContext.Default.EdgeRecord);
        }

        Assert.Equal(2, writer.RecordsWritten);
        Assert.Equal(stream.Length, writer.BytesWritten);
        Assert.Equal(
            "{\"Padding\":null,\"Text\":null,\"Id\":1}\n{\"Padding\":null,\"Text\":null,\"Id\":2}",
            Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task ReadFileAsync_FileThatGrowsMeanwhile_ReturnsTheNewLines()
    {
        const int LINES = 6;
        string path = Path.GetTempFileName();
        try
        {
            using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            target.Write("{\"Id\":1}\n"u8);
            target.Flush();
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
            var ids = new List<int>();

            await foreach (EdgeRecord record in JsonlApi.DeserializeRecordsAsync(
                source, EdgeContext.Default.EdgeRecord, cancellationToken: TestContext.Current.CancellationToken))
            {
                ids.Add(record.Id);
                if (record.Id == LINES)
                    continue;
                target.Write(Encoding.UTF8.GetBytes($"{{\"Id\":{record.Id + 1}}}\n"));
                target.Flush();
            }

            Assert.Equal(Enumerable.Range(1, LINES), ids);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PropertyThatThrowsNotSupported_IsReportedAsBySerializer()
    {
        var record = new UnsupportedPropertyRecord();
        var written = Assert.Throws<NotSupportedException>(() => JsonSerializer.Serialize(record, EdgeContext.Default.UnsupportedPropertyRecord));
        var read = Assert.Throws<NotSupportedException>(() => JsonSerializer.Deserialize("{\"Id\":1}", EdgeContext.Default.UnsupportedPropertyRecord));

        var writeError = Assert.Throws<JsonlException>(() => JsonlApi.WriteToText([record], EdgeContext.Default.UnsupportedPropertyRecord));
        var readError = Assert.Throws<JsonlException>(() => JsonlApi.DeserializeRecords("{\"Id\":1}", EdgeContext.Default.UnsupportedPropertyRecord).ToList());

        Assert.Contains(written.Message, writeError.Message);
        Assert.Contains(read.Message, readError.Message);
    }

    [Fact]
    public async Task ReadStreamAsync_BuilderChangedBeforeEnumeration_UsesTheNewSettings()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var builder = JsonlApi.Read<EdgeRecord>();
        IAsyncEnumerable<EdgeRecord> records = builder.FromStreamAsync(new MemoryStream("{\"Id\":1}\n{\"Id\":2}"u8.ToArray()), cancellationToken: cancellationToken);
        builder.SkipRows(1);
        var ids = new List<int>();

        await foreach (EdgeRecord record in records)
            ids.Add(record.Id);

        Assert.Equal([2], ids);
    }

    private sealed class FailingStream : MemoryStream
    {
        public bool Fails { get; set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Fails)
                throw new IOException("disk full");
            base.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => Fails ? ValueTask.FromException(new IOException("disk full")) : base.WriteAsync(buffer, cancellationToken);
    }
}
