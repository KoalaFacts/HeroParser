using System.Text;
using System.Xml;
using HeroParser.Excels.Xlsx;
using Xunit;

namespace HeroParser.Tests.Excel;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class XlsxXmlReaderTests
{
    private const string DOCUMENT = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!-- before --><x:worksheet xmlns:x="urn:x" a='1 "q" &amp; &#x41;'>
          <x:row r="1" ><t>a&amp;b&lt;&gt;&quot;&apos;&#65;&#x1F600;漢字 é</t><t> </t><t xml:space="preserve"> </t><t xml:space=" preserve "> </t></x:row>
          <?pi data?><empty/><empty a="b" /><t>one<!-- < > -->two<![CDATA[<three> & ]]>four</t><t></t>
        </x:worksheet>
        <!-- after -->
        """;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(1000)]
    public void Read_AnyChunkSize_MatchesXmlReader(int chunkSize)
        => Assert.Equal(ReadWithXmlReader(DOCUMENT), ReadAll(Encoding.UTF8.GetBytes(DOCUMENT), chunkSize));

    [Fact]
    public void Read_TagsAcrossTheBufferEnd_MatchesXmlReader()
    {
        var text = new StringBuilder("<sheet>");
        for (int i = 0; i < 20_000; i++)
            text.Append("<c r=\"B").Append(i).Append("\" t='str'><t>v&amp;").Append(i).Append("</t></c>");
        string document = text.Append("</sheet>").ToString();

        Assert.Equal(ReadWithXmlReader(document), ReadAll(Encoding.UTF8.GetBytes(document), int.MaxValue));
    }

    [Theory]
    [InlineData("utf-8", true)]
    [InlineData("utf-16", true)]
    [InlineData("utf-16", false)]
    [InlineData("utf-16BE", true)]
    [InlineData("iso-8859-1", false)]
    public void Read_OtherEncodings_AreConverted(string name, bool byteOrderMark)
    {
        var encoding = Encoding.GetEncoding(name);
        string document = $"<?xml version=\"1.0\" encoding=\"{name}\"?><t>é &amp; ü</t>";
        byte[] bytes = [.. byteOrderMark ? encoding.GetPreamble() : [], .. encoding.GetBytes(document)];

        Assert.Equal(["+t", "é & ü", "-t"], ReadAll(bytes, 3));
    }

    [Theory]
    [InlineData("a\r\nb\rc\n\r\nd", "a\nb\nc\n\nd")]
    [InlineData("a&#xD;&#10;b", "a\r\nb")]
    [InlineData("<![CDATA[a\r\nb\rc]]>", "a\nb\nc")]
    public void ReadText_LineBreaks_AreNormalisedUnlessEscaped(string content, string expected)
        => Assert.Equal(["+t", expected, "-t"], ReadAll(Encoding.UTF8.GetBytes($"<t>{content}</t>"), 1));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("<a>")]
    [InlineData("<a><b></a></b>")]
    [InlineData("<a></b>")]
    [InlineData("</a>")]
    [InlineData("<a/><b/>")]
    [InlineData("<a/>text")]
    [InlineData("text<a/>")]
    [InlineData("<a b></a>")]
    [InlineData("<a b=c></a>")]
    [InlineData("<a b=\"<\"></a>")]
    [InlineData("<a b=\"1\"c=\"2\"></a>")]
    [InlineData("<1a></1a>")]
    [InlineData("< a></a>")]
    [InlineData("<t>&unknown;</t>")]
    [InlineData("<t>&#0;</t>")]
    [InlineData("<t>&#xD800;</t>")]
    [InlineData("<t>&amp</t>")]
    [InlineData("<t>\u0001</t>")]
    [InlineData("<t><![CDATA[x</t>")]
    [InlineData("<t><!-- x</t>")]
    [InlineData("<!DOCTYPE a [<!ENTITY e \"x\">]><a/>")]
    public void Read_MalformedDocument_ThrowsLikeXmlReader(string document)
    {
        Assert.ThrowsAny<XmlException>(() => ReadWithXmlReader(document));
        Assert.Throws<XmlException>(() => ReadAll(Encoding.UTF8.GetBytes(document), int.MaxValue));
        Assert.Throws<XmlException>(() => ReadAll(Encoding.UTF8.GetBytes(document), 1));
    }

    [Fact]
    public void ReadText_InvalidUtf8_Throws()
        => Assert.Throws<XmlException>(() => ReadAll([.. "<t>"u8, 0xC3, 0x28, .. "</t>"u8], int.MaxValue));

    [Fact]
    public void Read_DocumentOverTheCharacterLimit_Throws()
    {
        byte[] document = Encoding.UTF8.GetBytes("<t>" + new string('x', 200_000) + "</t>");

        Assert.Equal(3, ReadAll(document, int.MaxValue, maxCharacters: document.Length).Count);
        Assert.Throws<XmlException>(() => ReadAll(document, int.MaxValue, maxCharacters: document.Length - 1));
    }

    // One line per tag with its attributes, and one per text of a <t> element.
    private static List<string> ReadAll(byte[] document, int chunkSize, long maxCharacters = long.MaxValue)
    {
        var result = new List<string>();
        var text = new XlsxByteBuffer(16);
        using var source = new ChunkedStream(document, chunkSize);
        using var reader = new XlsxXmlReader(source, maxCharacters);
        while (reader.ReadTag())
        {
            string name = Encoding.UTF8.GetString(reader.LocalName);
            string line = (reader.IsStart ? "+" : "-") + name;
            foreach (string attribute in new[] { "a", "r", "t" })
            {
                if (reader.TryGetAttribute(Encoding.UTF8.GetBytes(attribute), out var value))
                    line += $" {attribute}={Encoding.UTF8.GetString(value)}";
            }
            result.Add(line);
            if (reader.IsStart && reader.IsEmptyElement)
            {
                result.Add("-" + name);
            }
            else if (reader.IsStart && name == "t")
            {
                text.Truncate(0);
                reader.ReadText(text);
                result.Add(Encoding.UTF8.GetString(text.Written));
                result.Add("-t");
            }
        }

        return result;
    }

    private static List<string> ReadWithXmlReader(string document)
    {
        var result = new List<string>();
        var settings = new XmlReaderSettings { IgnoreWhitespace = true, IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit };
        using var source = new StringReader(document);
        using var reader = XmlReader.Create(source, settings);
        string? text = null;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                string line = "+" + reader.LocalName;
                foreach (string attribute in new[] { "a", "r", "t" })
                {
                    if (reader.GetAttribute(attribute) is { } value)
                        line += $" {attribute}={value}";
                }
                result.Add(line);
                if (reader.IsEmptyElement)
                    result.Add("-" + reader.LocalName);
                else
                    text = reader.LocalName == "t" ? "" : null;
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (text is not null)
                    result.Add(text);
                text = null;
                result.Add("-" + reader.LocalName);
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
            {
                text += reader.Value;
            }
        }

        return result;
    }

    private sealed class ChunkedStream(byte[] data, int chunkSize) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunkSize));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, chunkSize)]);
    }
}
