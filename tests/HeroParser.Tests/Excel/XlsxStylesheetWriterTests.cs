using System.Text;
using System.Xml;
using System.Xml.Linq;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using Xunit;

namespace HeroParser.Tests.Excel;

[Trait("Category", "Unit")]
public class XlsxStylesheetWriterTests
{
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public void WriteTo_DefaultRegistry_WritesRequiredOpenXmlStructureWithoutCustomNumFmts()
    {
        var registry = new XlsxStyleRegistry();
        var doc = RenderStylesheet(registry);

        var root = doc.Root!;
        Assert.Equal(Ns + "styleSheet", root.Name);
        Assert.Null(root.Element(Ns + "numFmts"));
        Assert.Equal("1", root.Element(Ns + "fonts")?.Attribute("count")?.Value);
        Assert.Equal("2", root.Element(Ns + "fills")?.Attribute("count")?.Value);
        Assert.Equal("1", root.Element(Ns + "borders")?.Attribute("count")?.Value);
        Assert.Equal("2", root.Element(Ns + "cellXfs")?.Attribute("count")?.Value);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting)));
        var parsed = XlsxStylesheet.Parse(ms);
        Assert.False(parsed.IsDateFormat(0));
        Assert.True(parsed.IsDateFormat(1));
    }

    [Fact]
    public void WriteTo_CustomStyles_WritesFontsFillsBordersAlignmentsAndNumberFormats()
    {
        var registry = new XlsxStyleRegistry();
        int customDateIdx = registry.RegisterStyle(new ExcelStyle
        {
            NumberFormat = "yyyy-mm-dd hh:mm",
            Font = new ExcelFont { Name = "Segoe UI", Size = 11.5, Bold = true, Italic = true, Color = "112233" },
            Fill = new ExcelFill { PatternType = "solid", ForegroundColor = "AA112233", BackgroundColor = "FFFFFF" },
            Border = new ExcelBorder
            {
                Left = new ExcelBorderItem { Style = ExcelBorderStyle.Thin, Color = "000000" },
                Bottom = new ExcelBorderItem { Style = ExcelBorderStyle.Double, Color = "FF445566" }
            },
            Alignment = new ExcelAlignment
            {
                Horizontal = ExcelHorizontalAlignment.Center,
                Vertical = ExcelVerticalAlignment.Top,
                WrapText = true
            }
        });

        Assert.Equal(2, customDateIdx);

        var doc = RenderStylesheet(registry);
        var root = doc.Root!;

        var numFmt = root.Element(Ns + "numFmts")?.Element(Ns + "numFmt");
        Assert.NotNull(numFmt);
        Assert.Equal("164", numFmt.Attribute("numFmtId")?.Value);
        Assert.Equal("yyyy-mm-dd hh:mm", numFmt.Attribute("formatCode")?.Value);

        var customFont = root.Element(Ns + "fonts")!.Elements(Ns + "font").ElementAt(1);
        Assert.NotNull(customFont.Element(Ns + "b"));
        Assert.NotNull(customFont.Element(Ns + "i"));
        Assert.Equal("11.5", customFont.Element(Ns + "sz")?.Attribute("val")?.Value);
        Assert.Equal("Segoe UI", customFont.Element(Ns + "name")?.Attribute("val")?.Value);
        Assert.Equal("FF112233", customFont.Element(Ns + "color")?.Attribute("rgb")?.Value);

        var patternFill = root.Element(Ns + "fills")!.Elements(Ns + "fill").ElementAt(2).Element(Ns + "patternFill")!;
        Assert.Equal("solid", patternFill.Attribute("patternType")?.Value);
        Assert.Equal("AA112233", patternFill.Element(Ns + "fgColor")?.Attribute("rgb")?.Value);
        Assert.Equal("FFFFFFFF", patternFill.Element(Ns + "bgColor")?.Attribute("rgb")?.Value);

        var customBorder = root.Element(Ns + "borders")!.Elements(Ns + "border").ElementAt(1);
        Assert.Equal("thin", customBorder.Element(Ns + "left")?.Attribute("style")?.Value);
        Assert.Equal("FF000000", customBorder.Element(Ns + "left")?.Element(Ns + "color")?.Attribute("rgb")?.Value);
        Assert.Equal("double", customBorder.Element(Ns + "bottom")?.Attribute("style")?.Value);
        Assert.Equal("FF445566", customBorder.Element(Ns + "bottom")?.Element(Ns + "color")?.Attribute("rgb")?.Value);

        var customXf = root.Element(Ns + "cellXfs")!.Elements(Ns + "xf").ElementAt(2);
        Assert.Equal("164", customXf.Attribute("numFmtId")?.Value);
        Assert.Equal("1", customXf.Attribute("applyNumberFormat")?.Value);
        Assert.Equal("1", customXf.Attribute("applyFont")?.Value);
        Assert.Equal("1", customXf.Attribute("applyFill")?.Value);
        Assert.Equal("1", customXf.Attribute("applyBorder")?.Value);
        Assert.Equal("1", customXf.Attribute("applyAlignment")?.Value);

        var alignment = customXf.Element(Ns + "alignment")!;
        Assert.Equal("center", alignment.Attribute("horizontal")?.Value);
        Assert.Equal("top", alignment.Attribute("vertical")?.Value);
        Assert.Equal("1", alignment.Attribute("wrapText")?.Value);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting)));
        var parsed = XlsxStylesheet.Parse(ms);
        Assert.True(parsed.IsDateFormat(customDateIdx));
    }

    private static XDocument RenderStylesheet(XlsxStyleRegistry registry)
    {
        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false
        };
        using (var xmlWriter = XmlWriter.Create(ms, settings))
        {
            new XlsxStylesheetWriter(registry).WriteTo(xmlWriter);
        }

        ms.Position = 0;
        return XDocument.Load(ms);
    }
}
