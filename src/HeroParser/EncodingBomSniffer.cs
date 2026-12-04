using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Streaming;

namespace HeroParser;

/// <summary>Identifies a detected Unicode byte-order mark.</summary>
internal enum BomKind : byte
{
    None = 0,
    Utf8 = 1,
    Utf16LittleEndian = 2,
    Utf16BigEndian = 3,
    Utf32LittleEndian = 4,
    Utf32BigEndian = 5
}

/// <summary>Represents the encoding metadata resolved from a leading byte-order mark.</summary>
internal readonly record struct DetectedBom(
    BomKind Kind,
    Encoding? Encoding,
    int BomLength,
    int CharUnitSize)
{
    public bool IsUtf16 => Kind is BomKind.Utf16LittleEndian or BomKind.Utf16BigEndian;
    public bool IsUtf32 => Kind is BomKind.Utf32LittleEndian or BomKind.Utf32BigEndian;
    public bool IsMultiByte => IsUtf16 || IsUtf32;
}

/// <summary>Detects Unicode byte-order marks, decodes bounded samples, and wraps non-UTF-8 BOM streams for UTF-8 parsing.</summary>
internal readonly struct EncodingBomSniffer
{
    private static readonly Encoding utf32BigEndian = new UTF32Encoding(bigEndian: true, byteOrderMark: true);

    /// <summary>Inspects the leading bytes of <paramref name="data"/> for a Unicode BOM.</summary>
    public static DetectedBom Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4)
        {
            if (data[0] == 0xFF && data[1] == 0xFE && data[2] == 0x00 && data[3] == 0x00)
                return new DetectedBom(BomKind.Utf32LittleEndian, Encoding.UTF32, BomLength: 4, CharUnitSize: 4);

            if (data[0] == 0x00 && data[1] == 0x00 && data[2] == 0xFE && data[3] == 0xFF)
                return new DetectedBom(BomKind.Utf32BigEndian, utf32BigEndian, BomLength: 4, CharUnitSize: 4);
        }

        if (data.Length >= 2)
        {
            if (data[0] == 0xFF && data[1] == 0xFE)
                return new DetectedBom(BomKind.Utf16LittleEndian, Encoding.Unicode, BomLength: 2, CharUnitSize: 2);

            if (data[0] == 0xFE && data[1] == 0xFF)
                return new DetectedBom(BomKind.Utf16BigEndian, Encoding.BigEndianUnicode, BomLength: 2, CharUnitSize: 2);
        }

        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return new DetectedBom(BomKind.Utf8, Encoding.UTF8, BomLength: 3, CharUnitSize: 1);

        return new DetectedBom(BomKind.None, null, BomLength: 0, CharUnitSize: 1);
    }

    /// <summary>Decodes a sample buffer according to its BOM (defaulting to UTF-8) while trimming incomplete trailing code units.</summary>
    public static string DecodeSample(ReadOnlySpan<byte> data)
    {
        DetectedBom bom = Detect(data);
        ReadOnlySpan<byte> payload = data[bom.BomLength..];
        if (bom.Encoding is null || bom.Kind == BomKind.Utf8)
            return Encoding.UTF8.GetString(payload);

        int alignedBytes = payload.Length - (payload.Length % bom.CharUnitSize);
        return bom.Encoding.GetString(payload[..alignedBytes]);
    }

    /// <summary>
    /// Wraps <paramref name="stream"/> in a <see cref="Utf16ToUtf8ReadStream"/> when a UTF-16 or UTF-32 BOM is present,
    /// or rewinds/replays <paramref name="headerBytes"/> when no transcoding is required.
    /// </summary>
    public static Stream WrapStreamAsUtf8(
        Stream stream,
        ReadOnlySpan<byte> headerBytes,
        bool leaveOpen,
        out bool wrappedNewStream)
    {
        DetectedBom bom = Detect(headerBytes);

        if (bom.IsUtf32)
        {
            wrappedNewStream = true;
            return new Utf16ToUtf8ReadStream(stream, bom.Encoding!, leaveOpen);
        }

        if (bom.IsUtf16)
        {
            wrappedNewStream = true;
            if (headerBytes.Length > 2)
            {
                if (leaveOpen && stream.CanSeek)
                {
                    stream.Seek(-(headerBytes.Length - 2), SeekOrigin.Current);
                    return new Utf16ToUtf8ReadStream(stream, bom.Encoding!, leaveOpen: true);
                }

                var remainder = new PrefixReadStream(stream, headerBytes[2..].ToArray(), leaveOpen);
                return new Utf16ToUtf8ReadStream(remainder, bom.Encoding!, leaveOpen: false);
            }

            return new Utf16ToUtf8ReadStream(stream, bom.Encoding!, leaveOpen);
        }

        if (headerBytes.IsEmpty)
        {
            wrappedNewStream = false;
            return stream;
        }

        if (stream.CanSeek)
        {
            if (leaveOpen)
                stream.Seek(-headerBytes.Length, SeekOrigin.Current);
            else
                stream.Position = 0;

            wrappedNewStream = false;
            return stream;
        }

        wrappedNewStream = true;
        return new PrefixReadStream(stream, headerBytes.ToArray(), leaveOpen);
    }
}
