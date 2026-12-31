using HeroParser.Excels.Xlsx;
using Xunit;

namespace HeroParser.Tests.Excel;

/// <summary>
/// Security tests for <see cref="XlsxSharedStrings"/> covering finding H1
/// (zip-bomb / unbounded memory consumption via crafted sharedStrings.xml).
/// </summary>
[Trait("Category", "Unit")]
public class XlsxSharedStringsSecurityTests
{
    // A maliciously large uniqueCount must not cause a List<string>(int.MaxValue)-sized
    // pre-allocation. The parse should succeed and report the actual string count.
    [Fact]
    public void Parse_OversizedUniqueCountAttribute_ClampsPreallocationAndSucceeds()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" count="2" uniqueCount="2147483647">
              <si><t>Hello</t></si>
              <si><t>World</t></si>
            </sst>
            """;

        var strings = XlsxSharedStrings.Parse(CreateStream(xml));

        Assert.Equal(2, strings.Count);
        Assert.Equal("Hello", strings[0]);
        Assert.Equal("World", strings[1]);
    }

    // XlsxXmlReaderTests covers that a document over its cap is rejected.
    [Fact]
    public void DocumentCaps_AreFiniteAndHigherOnlyForWorksheets()
    {
        Assert.Equal(100_000_000, XlsxXml.MAX_CHARACTERS_IN_DOCUMENT);
        Assert.Equal(256_000_000, XlsxXml.MAX_WORKSHEET_CHARACTERS_IN_DOCUMENT);
    }

    private static Stream CreateStream(string xml)
        => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
}
