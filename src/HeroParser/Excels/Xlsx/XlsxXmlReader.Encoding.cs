using System.Text;
using System.Xml;
using HeroParser.Internal;

namespace HeroParser.Excels.Xlsx;

internal sealed partial class XlsxXmlReader
{
    private Stream SkipByteOrderMarkAndTranscode(Stream source)
    {
        while (length < 256 && Fill())
        {
            // The byte order mark and the XML declaration decide the encoding, so they must be here in full.
        }

        ReadOnlySpan<byte> start = buffer.AsSpan(0, length);
        if (start.StartsWith("\uFEFF"u8))
        {
            position = 3;
            return source;
        }

        Encoding? encoding =
            start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) || start.StartsWith("<\0"u8) ? Encoding.Unicode
            : start.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) || start.StartsWith("\0<"u8) ? Encoding.BigEndianUnicode
            : DeclaredEncoding(start);
        if (encoding is null)
            return source;

        // Start over from the bytes already read, converted to UTF-8.
        var transcoded = Encoding.CreateTranscodingStream(new PrefixReadStream(source, start.ToArray()), encoding, Encoding.UTF8);
        length = 0;
        characters = 0;
        endOfStream = false;
        length = transcoded.Read(buffer, 0, buffer.Length);
        characters = length;
        if (buffer.AsSpan(0, length).StartsWith("\uFEFF"u8))
            position = 3;
        return transcoded;
    }

    // Returns null for UTF-8 and its subset ASCII, which need no conversion.
    private Encoding? DeclaredEncoding(ReadOnlySpan<byte> start)
    {
        if (!start.StartsWith("<?xml"u8))
            return null;

        int end = start.IndexOf("?>"u8);
        var declaration = end < 0 ? start : start[..end];
        int name = declaration.IndexOf("encoding"u8);
        if (name < 0)
            return null;

        declaration = declaration[(name + 8)..].TrimStart(" \t\r\n="u8);
        if (declaration.IsEmpty)
            return null;
        int close = declaration[1..].IndexOf(declaration[0]);
        if (close < 0)
            return null;

        string value = Encoding.ASCII.GetString(declaration.Slice(1, close));
        // Two-byte encodings were recognised above; a declaration readable as ASCII cannot be in one.
        if (value.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || value.Equals("us-ascii", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("utf-16", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return Encoding.GetEncoding(value);
        }
        catch (ArgumentException ex)
        {
            throw new XmlException($"The document uses the unsupported encoding '{value}'.", ex);
        }
    }
}
