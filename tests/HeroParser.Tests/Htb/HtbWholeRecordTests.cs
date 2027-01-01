// See HtbStreamWriterBufferTests for why the gateway is aliased.
using System.Buffers.Binary;
using System.Text;
using HeroParser.Htbs;
using HtbApi = HeroParser.Htb;
using Xunit;

namespace HeroParser.Tests.Htb;

/// <summary>
/// Covers the paths that read a whole record in one call, and the shortcuts for short strings, against
/// <see cref="Encoding.UTF8"/> and against files with other layouts, short reads and missing bytes.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class HtbWholeRecordTests
{
    // Bytes written by HeroParser 3.1.0 before whole-record reading existed:
    // { Amount = 12.50, Count = null, Id = 7, Name = "Zoë" }, { Amount = -1, Count = 3, Id = 8, Name = null }.
    private const string RELEASED_FILE =
        "48544201040000000506000000416D6F756E740105000000436F756E740102000000496408040000004E616D65"
        + "02E204000000000000000000000000020007000000040000005A6FC3AB"
        + "08010000000000000000000000000000800300000008000000";

    private static readonly WholeRecordRow[] releasedRows =
    [
        new WholeRecordRow { Amount = 12.50m, Count = null, Id = 7, Name = "Zoë" },
        new WholeRecordRow { Amount = -1m, Count = 3, Id = 8, Name = null }
    ];

    [Fact]
    public void FileFromReleasedVersion_ReadsAndIsWrittenIdentically()
    {
        byte[] file = Convert.FromHexString(RELEASED_FILE);

        Assert.Equal(releasedRows, HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(file)));
        Assert.Equal(file, HtbApi.WriteToBytes(releasedRows));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(1 << 20)]
    public async Task EveryStringLength_SurvivesTheRoundTrip(int bytesPerRead)
    {
        var rows = new List<WholeRecordRow>();
        foreach (char last in (char[])['z', '\u007F', '\u0080', 'é', '日', '\uD800'])
        {
            for (int length = 0; length <= 300; length += length < 100 ? 1 : 13)
            {
                string text = length == 0 ? "" : string.Concat(new string('a', length - 1), last);
                rows.Add(new WholeRecordRow { Id = length, Name = text });
                rows.Add(new WholeRecordRow { Id = length, Name = new string([.. text.Reverse()]) });
            }
        }

        byte[] file = HtbApi.WriteToBytes(rows);
        var expected = rows.ConvertAll(r => r with { Name = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(r.Name!)) });

        Assert.Equal(expected, HtbApi.Read<WholeRecordRow>().FromStream(new ShortReadStream(file, bytesPerRead)));
        Assert.Equal(expected, await ReadAsync<WholeRecordRow>(new ShortReadStream(file, bytesPerRead)));
    }

    [Fact]
    public void LongText_IsReadLikeTheFrameworkDecoder()
    {
        string[] endings = ["a", "é", "中", "😀", "\uD800"];
        for (int length = 250; length < 2_300; length += length is > 300 and < 1_000 or > 1_100 ? 97 : 1)
        {
            foreach (string ending in endings)
            {
                // One character that is not ASCII, at the end, in the middle, and regularly.
                string ascii = new('a', length);
                string[] texts = [ascii + ending, ascii[..100] + ending + ascii, string.Concat(Enumerable.Repeat(ascii[..20] + ending, length / 20))];
                foreach (string text in texts)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(text);
                    byte[] file = HtbApi.WriteToBytes([new WholeRecordRow { Name = text }]);
                    Assert.Equal(Encoding.UTF8.GetString(bytes), HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(file)).Single().Name);

                    bytes[^(length / 3)] = 0xFF;
                    bytes.CopyTo(file, file.Length - bytes.Length);
                    Assert.Equal(Encoding.UTF8.GetString(bytes), HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(file)).Single().Name);
                }
            }
        }
    }

    [Theory]
    [InlineData(300, 5_000)]
    [InlineData(70_000, 40)]
    [InlineData(400_000, 5)]
    public async Task ByteArrayOutputOfSeveralBlocks_EqualsStreamOutput(int length, int count)
    {
        // Short values between the long ones, so that blocks end at different places.
        var rows = Enumerable.Range(0, count * 2)
            .Select(i => new WholeRecordRow { Id = i, Name = new string((char)('a' + i % 26), i % 2 == 0 ? length + i % 7 : i % 50) })
            .ToList();
        using var stream = new WriteOnlyStream();
        HtbApi.Write<WholeRecordRow>().ToStream(stream, rows);
        byte[] expected = stream.Written.ToArray();

        Assert.Equal(expected, HtbApi.WriteToBytes(rows));
        Assert.Equal(expected, await HtbApi.WriteToBytesAsync(rows, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(rows, HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(expected)));

        var limit = new HtbWriteOptions { MaxOutputSize = expected.Length };
        Assert.Equal(expected, HtbApi.WriteToBytes(rows, limit));
        var exception = Assert.Throws<HtbException>(() => HtbApi.WriteToBytes(rows, limit with { MaxOutputSize = expected.Length - 1 }));
        Assert.Equal(HtbErrorCode.LimitExceeded, exception.ErrorCode);
    }

    /// <summary>Not a <see cref="MemoryStream"/>, for which the writer collects the output differently.</summary>
    private sealed class WriteOnlyStream : Stream
    {
        public MemoryStream Written { get; } = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);
    }

    [Fact]
    public async Task MixedAndDamagedText_IsReadLikeTheFrameworkDecoder()
    {
        string[] parts = ["a", "plain ASCII text", "é", "ß", "中", "上海市浦东新区", "€", "한국어", "😀", "\u0800", "\uFFFF"];
        byte[][] damaged = [[0xFF], [0x80], [0xC0, 0x80], [0xC3], [0xE0, 0x80, 0x80], [0xE4, 0xB8], [0xED, 0xA0, 0x80], [0xF0, 0x9F, 0x98]];
        var random = new Random(7);
        for (int i = 0; i < 4_000; i++)
        {
            List<byte> text = [];
            for (int count = random.Next(1, 14); count > 0; count--)
            {
                bool damage = i % 2 == 1 && random.Next(6) == 0;
                text.AddRange(damage ? damaged[random.Next(damaged.Length)] : Encoding.UTF8.GetBytes(parts[random.Next(parts.Length)]));
            }

            byte[] bytes = [.. text];
            byte[] file = HtbApi.WriteToBytes([new WholeRecordRow { Name = new string('a', bytes.Length) }]);
            bytes.CopyTo(file, file.Length - bytes.Length);

            string expected = Encoding.UTF8.GetString(bytes);
            Assert.Equal(expected, HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(file)).Single().Name);
            if (i % 100 == 0)
                Assert.Equal(expected, (await ReadAsync<WholeRecordRow>(new ShortReadStream(file, 7))).Single().Name);
        }
    }

    [Fact]
    public async Task InvalidUtf8_IsReadLikeTheFrameworkDecoder()
    {
        for (int length = 4; length <= 40; length++)
        {
            for (int position = 0; position < length; position += 3)
            {
                byte[] text = [.. Enumerable.Repeat((byte)'a', length)];
                byte[] file = HtbApi.WriteToBytes([new WholeRecordRow { Name = Encoding.UTF8.GetString(text) }]);
                text[position] = 0xFF;
                text.CopyTo(file, file.Length - length);

                string expected = Encoding.UTF8.GetString(text);
                Assert.Equal(expected, Assert.Single(HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(file))).Name);
                Assert.Equal(expected, Assert.Single(await ReadAsync<WholeRecordRow>(new MemoryStream(file))).Name);
            }
        }
    }

    [Fact]
    public async Task FileWithOtherColumns_BindsByName()
    {
        // OtherLayout adds a column and orders the shared ones differently.
        var source = Enumerable.Range(0, 2_000)
            .Select(i => new WholeRecordOtherLayout { Id = i, Name = i % 3 == 0 ? null : "name" + i, Extra = "extra" + i, Amount = i })
            .ToList();
        byte[] file = HtbApi.WriteToBytes(source);
        var expected = source.ConvertAll(r => new WholeRecordRow { Id = r.Id, Name = r.Name, Amount = r.Amount });

        Assert.Equal(expected, HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(file)));
        Assert.Equal(expected, await ReadAsync<WholeRecordRow>(new ShortReadStream(file, 100)));
    }

    [Fact]
    public async Task FileCutInsideARecord_ReportsCorruptData()
    {
        byte[] file = Convert.FromHexString(RELEASED_FILE);
        int header = HtbApi.WriteToBytes<WholeRecordRow>([]).Length;
        int firstRecordEnd = HtbApi.WriteToBytes(releasedRows[..1]).Length;

        for (int length = header + 1; length < file.Length; length++)
        {
            if (length == firstRecordEnd)
                continue;

            byte[] cut = file[..length];
            var sync = Assert.Throws<HtbException>(() => HtbApi.Read<WholeRecordRow>().FromStream(new MemoryStream(cut)).ToList());
            var async = await Assert.ThrowsAsync<HtbException>(() => ReadAsync<WholeRecordRow>(new MemoryStream(cut)));
            Assert.Equal(HtbErrorCode.CorruptData, sync.ErrorCode);
            Assert.Equal(sync.Message, async.Message);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task LiveStream_YieldsARecordWithoutWaitingForTheNext()
    {
        byte[] file = Convert.FromHexString(RELEASED_FILE);
        int firstRecordEnd = HtbApi.WriteToBytes(releasedRows[..1]).Length;

        // Once these bytes are used up, a further read throws instead of blocking.
        using var stream = new ShortReadStream(file[..firstRecordEnd], 5) { ThrowsAtEnd = true };
        await using var records = HtbApi.Read<WholeRecordRow>().FromStreamAsync(stream, cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        Assert.True(await records.MoveNextAsync());
        Assert.Equal(releasedRows[0], records.Current);
    }

    [Fact]
    public async Task OutputPastTheGrownBuffer_IsTheSameForEveryDestination()
    {
        // About 3 MB, so the 1 MB pooled buffer fills more than once.
        var rows = Enumerable.Range(0, 60_000).Select(i => new WholeRecordRow { Id = i, Name = "customer" + i, Amount = i }).ToList();
        using var plain = new BufferedStream(new MemoryStream());
        HtbApi.Write<WholeRecordRow>().ToStream(plain, rows);
        plain.Position = 0;
        using var copy = new MemoryStream();
        plain.CopyTo(copy);
        byte[] expected = copy.ToArray();

        using var memory = new MemoryStream();
        memory.WriteByte(1);
        HtbApi.Write<WholeRecordRow>().ToStream(memory, rows);

        Assert.Equal(expected, memory.ToArray()[1..]);
        Assert.Equal(expected, HtbApi.WriteToBytes(rows));
        Assert.Equal(expected, HtbApi.Write<WholeRecordRow>().ToBytes(rows.Select(r => r)));
        Assert.Equal(expected, await HtbApi.WriteToBytesAsync(rows, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void OutputLimit_AppliesToTheExactByte()
    {
        long size = HtbApi.WriteToBytes(releasedRows).Length;

        Assert.Equal(size, HtbApi.WriteToBytes(releasedRows, new HtbWriteOptions { MaxOutputSize = size }).Length);
        var error = Assert.Throws<HtbException>(
            () => HtbApi.WriteToBytes(releasedRows, new HtbWriteOptions { MaxOutputSize = size - 1 }));
        Assert.Equal(HtbErrorCode.LimitExceeded, error.ErrorCode);
    }

    [Fact]
    public void DecimalWithInvalidFlags_IsRejected()
    {
        byte[] file = HtbApi.WriteToBytes([new WholeRecordDecimal { Value = 1.5m }]);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(file.Length - 4), 29 << 16);

        Assert.Throws<ArgumentException>(() => HtbApi.Read<WholeRecordDecimal>().FromStream(new MemoryStream(file)).ToList());
    }

    private static async Task<List<T>> ReadAsync<T>(Stream stream) where T : new()
    {
        var read = new List<T>();
        await foreach (var record in HtbApi.Read<T>().FromStreamAsync(stream))
            read.Add(record);
        return read;
    }

    private sealed class ShortReadStream(byte[] data, int bytesPerRead) : MemoryStream(data)
    {
        public bool ThrowsAtEnd { get; init; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (ThrowsAtEnd && Position == Length)
                throw new InvalidOperationException("Read past the bytes that have arrived.");
            return base.Read(buffer, offset, Math.Min(count, bytesPerRead));
        }

        // A derived MemoryStream sends span reads through the array overload above.
        public override int Read(Span<byte> buffer) => base.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Read(buffer.Span));
    }
}

[GenerateBinder]
public partial record WholeRecordRow
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public decimal Amount { get; set; }
    public int? Count { get; set; }
}

[GenerateBinder]
public partial record WholeRecordOtherLayout
{
    [TabularMap(Index = 0)] public string? Name { get; set; }
    [TabularMap(Index = 1)] public string? Extra { get; set; }
    [TabularMap(Index = 2)] public int Id { get; set; }
    [TabularMap(Index = 3)] public decimal Amount { get; set; }
}

[GenerateBinder]
public partial record WholeRecordDecimal
{
    public decimal Value { get; set; }
}
