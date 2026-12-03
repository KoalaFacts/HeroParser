using System.Text;
using HeroParser;
using Xunit;

namespace HeroParser.Tests;

[Trait("Category", "Unit")]
public class EncodingBomSnifferTests
{
    [Fact]
    public void Detect_EmptyAndShortBuffers_HandlesBoundariesWithoutMisclassification()
    {
        Assert.Equal(BomKind.None, EncodingBomSniffer.Detect([]).Kind);
        Assert.Equal(BomKind.None, EncodingBomSniffer.Detect([0xEF]).Kind);
        Assert.Equal(BomKind.None, EncodingBomSniffer.Detect([0xEF, 0xBB]).Kind);

        DetectedBom utf16Le3Bytes = EncodingBomSniffer.Detect([0xFF, 0xFE, 0x00]);
        Assert.Equal(BomKind.Utf16LittleEndian, utf16Le3Bytes.Kind);
        Assert.Equal(2, utf16Le3Bytes.BomLength);
        Assert.Equal(2, utf16Le3Bytes.CharUnitSize);
        Assert.True(utf16Le3Bytes.IsUtf16);
        Assert.False(utf16Le3Bytes.IsUtf32);

        DetectedBom utf32Le = EncodingBomSniffer.Detect([0xFF, 0xFE, 0x00, 0x00]);
        Assert.Equal(BomKind.Utf32LittleEndian, utf32Le.Kind);
        Assert.Equal(4, utf32Le.BomLength);
        Assert.Equal(4, utf32Le.CharUnitSize);
        Assert.True(utf32Le.IsUtf32);
        Assert.True(utf32Le.IsMultiByte);
    }

    [Fact]
    public void Detect_AllSupportedBoms_ReturnsExpectedMetadata()
    {
        Assert.Equal(BomKind.Utf8, EncodingBomSniffer.Detect([0xEF, 0xBB, 0xBF, (byte)'a']).Kind);
        Assert.Equal(BomKind.Utf16LittleEndian, EncodingBomSniffer.Detect([0xFF, 0xFE, (byte)'a', 0x00]).Kind);
        Assert.Equal(BomKind.Utf16BigEndian, EncodingBomSniffer.Detect([0xFE, 0xFF, 0x00, (byte)'a']).Kind);
        Assert.Equal(BomKind.Utf32LittleEndian, EncodingBomSniffer.Detect([0xFF, 0xFE, 0x00, 0x00, (byte)'a']).Kind);
        Assert.Equal(BomKind.Utf32BigEndian, EncodingBomSniffer.Detect([0x00, 0x00, 0xFE, 0xFF, 0x00]).Kind);
        Assert.Equal(BomKind.None, EncodingBomSniffer.Detect("name,age"u8).Kind);
    }

    [Fact]
    public void DecodeSample_TrimsIncompleteTrailingMultiByteCodeUnits()
    {
        byte[] utf16Payload = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("a,b"), 0x41];
        Assert.Equal("a,b", EncodingBomSniffer.DecodeSample(utf16Payload));

        var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
        byte[] utf32Payload = [.. utf32Be.GetPreamble(), .. utf32Be.GetBytes("x;y"), 0x00, 0x01];
        Assert.Equal("x;y", EncodingBomSniffer.DecodeSample(utf32Payload));

        byte[] utf8WithBom = [.. Encoding.UTF8.GetPreamble(), .. "h1,h2"u8];
        Assert.Equal("h1,h2", EncodingBomSniffer.DecodeSample(utf8WithBom));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WrapStreamAsUtf8_Utf16WithExtraLookaheadBytes_PreservesFullContent(bool seekable)
    {
        byte[] bytes = [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("id,name\n1,Alice")];
        using Stream source = seekable
            ? new MemoryStream(bytes)
            : new NonSeekableMemoryStream(bytes);

        byte[] header = new byte[4];
        int read = ReadHeader(source, header);
        Assert.Equal(4, read);

        using Stream wrapped = EncodingBomSniffer.WrapStreamAsUtf8(source, header.AsSpan(0, read), leaveOpen: true, out bool wrappedNew);
        Assert.True(wrappedNew);

        using var reader = new StreamReader(wrapped, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Assert.Equal("id,name\n1,Alice", reader.ReadToEnd());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WrapStreamAsUtf8_NoBom_ReplaysOrRewindsHeader(bool seekable)
    {
        byte[] bytes = "col1,col2\n10,20"u8.ToArray();
        using Stream source = seekable
            ? new MemoryStream(bytes)
            : new NonSeekableMemoryStream(bytes);

        byte[] header = new byte[4];
        int read = ReadHeader(source, header);

        using Stream wrapped = EncodingBomSniffer.WrapStreamAsUtf8(source, header.AsSpan(0, read), leaveOpen: true, out bool wrappedNew);
        Assert.Equal(!seekable, wrappedNew);

        using var reader = new StreamReader(wrapped, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Assert.Equal("col1,col2\n10,20", reader.ReadToEnd());
    }

    private static int ReadHeader(Stream source, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = source.Read(buffer, total, buffer.Length - total);
            if (n == 0)
                break;
            total += n;
        }
        return total;
    }

    private sealed class NonSeekableMemoryStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    }
}
