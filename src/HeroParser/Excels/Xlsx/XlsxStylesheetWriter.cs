using System.Globalization;
using System.Xml;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

/// <summary>Serialises an <see cref="XlsxStyleRegistry"/> into an OpenXML <c>xl/styles.xml</c> part.</summary>
internal sealed class XlsxStylesheetWriter
{
    private const string SPREADSHEET_ML_NS = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private readonly XlsxStyleRegistry styleRegistry;

    /// <summary>Initialises a stylesheet writer backed by the given registry.</summary>
    public XlsxStylesheetWriter(XlsxStyleRegistry styleRegistry)
    {
        ArgumentNullException.ThrowIfNull(styleRegistry);
        this.styleRegistry = styleRegistry;
    }

    /// <summary>Writes the complete <c>styleSheet</c> XML document to <paramref name="xmlWriter"/>.</summary>
    public void WriteTo(XmlWriter xmlWriter)
    {
        ArgumentNullException.ThrowIfNull(xmlWriter);

        xmlWriter.WriteStartDocument(standalone: true);
        xmlWriter.WriteStartElement("styleSheet", SPREADSHEET_ML_NS);

        WriteNumberFormats(xmlWriter);
        WriteFonts(xmlWriter);
        WriteFills(xmlWriter);
        WriteBorders(xmlWriter);
        WriteCellStyleXfs(xmlWriter);
        WriteCellXfs(xmlWriter);
        WriteCellStyles(xmlWriter);

        xmlWriter.WriteEndElement(); // styleSheet
        xmlWriter.WriteEndDocument();
    }

    private void WriteNumberFormats(XmlWriter xmlWriter)
    {
        var numFmts = styleRegistry.NumberFormats;
        if (numFmts.Count == 0)
            return;

        xmlWriter.WriteStartElement("numFmts", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("count", numFmts.Count.ToString());
        for (int i = 0; i < numFmts.Count; i++)
        {
            xmlWriter.WriteStartElement("numFmt", SPREADSHEET_ML_NS);
            xmlWriter.WriteAttributeString("numFmtId", (164 + i).ToString());
            xmlWriter.WriteAttributeString("formatCode", numFmts[i]);
            xmlWriter.WriteEndElement();
        }
        xmlWriter.WriteEndElement(); // numFmts
    }

    private void WriteFonts(XmlWriter xmlWriter)
    {
        var fonts = styleRegistry.Fonts;
        xmlWriter.WriteStartElement("fonts", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("count", fonts.Count.ToString());
        foreach (var font in fonts)
        {
            xmlWriter.WriteStartElement("font", SPREADSHEET_ML_NS);

            if (font.Bold)
            {
                xmlWriter.WriteStartElement("b", SPREADSHEET_ML_NS);
                xmlWriter.WriteEndElement();
            }
            if (font.Italic)
            {
                xmlWriter.WriteStartElement("i", SPREADSHEET_ML_NS);
                xmlWriter.WriteEndElement();
            }
            if (font.Size.HasValue)
            {
                xmlWriter.WriteStartElement("sz", SPREADSHEET_ML_NS);
                xmlWriter.WriteAttributeString("val", font.Size.Value.ToString(CultureInfo.InvariantCulture));
                xmlWriter.WriteEndElement();
            }
            if (!string.IsNullOrEmpty(font.Name))
            {
                xmlWriter.WriteStartElement("name", SPREADSHEET_ML_NS);
                xmlWriter.WriteAttributeString("val", font.Name);
                xmlWriter.WriteEndElement();
            }
            if (!string.IsNullOrEmpty(font.Color))
            {
                xmlWriter.WriteStartElement("color", SPREADSHEET_ML_NS);
                xmlWriter.WriteAttributeString("rgb", NormalizeArgbColor(font.Color));
                xmlWriter.WriteEndElement();
            }

            xmlWriter.WriteEndElement(); // font
        }
        xmlWriter.WriteEndElement(); // fonts
    }

    private void WriteFills(XmlWriter xmlWriter)
    {
        var fills = styleRegistry.Fills;
        xmlWriter.WriteStartElement("fills", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("count", fills.Count.ToString());
        foreach (var fill in fills)
        {
            xmlWriter.WriteStartElement("fill", SPREADSHEET_ML_NS);
            xmlWriter.WriteStartElement("patternFill", SPREADSHEET_ML_NS);
            xmlWriter.WriteAttributeString("patternType", fill.PatternType);

            if (!string.IsNullOrEmpty(fill.ForegroundColor))
            {
                xmlWriter.WriteStartElement("fgColor", SPREADSHEET_ML_NS);
                xmlWriter.WriteAttributeString("rgb", NormalizeArgbColor(fill.ForegroundColor));
                xmlWriter.WriteEndElement();
            }
            if (!string.IsNullOrEmpty(fill.BackgroundColor))
            {
                xmlWriter.WriteStartElement("bgColor", SPREADSHEET_ML_NS);
                xmlWriter.WriteAttributeString("rgb", NormalizeArgbColor(fill.BackgroundColor));
                xmlWriter.WriteEndElement();
            }

            xmlWriter.WriteEndElement(); // patternFill
            xmlWriter.WriteEndElement(); // fill
        }
        xmlWriter.WriteEndElement(); // fills
    }

    private void WriteBorders(XmlWriter xmlWriter)
    {
        var borders = styleRegistry.Borders;
        xmlWriter.WriteStartElement("borders", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("count", borders.Count.ToString());
        foreach (var border in borders)
        {
            xmlWriter.WriteStartElement("border", SPREADSHEET_ML_NS);
            WriteBorderSide(xmlWriter, "left", border.Left);
            WriteBorderSide(xmlWriter, "right", border.Right);
            WriteBorderSide(xmlWriter, "top", border.Top);
            WriteBorderSide(xmlWriter, "bottom", border.Bottom);
            xmlWriter.WriteStartElement("diagonal", SPREADSHEET_ML_NS);
            xmlWriter.WriteEndElement();
            xmlWriter.WriteEndElement(); // border
        }
        xmlWriter.WriteEndElement(); // borders
    }

    private static void WriteCellStyleXfs(XmlWriter xmlWriter)
    {
        xmlWriter.WriteStartElement("cellStyleXfs", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("count", "1");
        xmlWriter.WriteStartElement("xf", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("numFmtId", "0");
        xmlWriter.WriteAttributeString("fontId", "0");
        xmlWriter.WriteAttributeString("fillId", "0");
        xmlWriter.WriteAttributeString("borderId", "0");
        xmlWriter.WriteEndElement();
        xmlWriter.WriteEndElement(); // cellStyleXfs
    }

    private void WriteCellXfs(XmlWriter xmlWriter)
    {
        var xfs = styleRegistry.Xfs;
        xmlWriter.WriteStartElement("cellXfs", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("count", xfs.Count.ToString());
        foreach (var xf in xfs)
        {
            xmlWriter.WriteStartElement("xf", SPREADSHEET_ML_NS);
            xmlWriter.WriteAttributeString("numFmtId", xf.NumFmtId.ToString());
            xmlWriter.WriteAttributeString("fontId", xf.FontId.ToString());
            xmlWriter.WriteAttributeString("fillId", xf.FillId.ToString());
            xmlWriter.WriteAttributeString("borderId", xf.BorderId.ToString());
            xmlWriter.WriteAttributeString("xfId", "0");

            if (xf.NumFmtId > 0)
                xmlWriter.WriteAttributeString("applyNumberFormat", "1");
            if (xf.FontId > 0)
                xmlWriter.WriteAttributeString("applyFont", "1");
            if (xf.FillId > 0)
                xmlWriter.WriteAttributeString("applyFill", "1");
            if (xf.BorderId > 0)
                xmlWriter.WriteAttributeString("applyBorder", "1");

            if (xf.Alignment is not null)
                WriteAlignment(xmlWriter, xf.Alignment);

            xmlWriter.WriteEndElement(); // xf
        }
        xmlWriter.WriteEndElement(); // cellXfs
    }

    private static void WriteAlignment(XmlWriter xmlWriter, ExcelAlignment alignment)
    {
        xmlWriter.WriteAttributeString("applyAlignment", "1");
        xmlWriter.WriteStartElement("alignment", SPREADSHEET_ML_NS);

        if (alignment.Horizontal.HasValue && alignment.Horizontal.Value != ExcelHorizontalAlignment.General)
        {
            var horizStr = alignment.Horizontal.Value switch
            {
                ExcelHorizontalAlignment.Left => "left",
                ExcelHorizontalAlignment.Center => "center",
                ExcelHorizontalAlignment.Right => "right",
                ExcelHorizontalAlignment.Fill => "fill",
                ExcelHorizontalAlignment.Justify => "justify",
                ExcelHorizontalAlignment.CenterContinuous => "centerContinuous",
                ExcelHorizontalAlignment.Distributed => "distributed",
                _ => "general"
            };
            xmlWriter.WriteAttributeString("horizontal", horizStr);
        }

        if (alignment.Vertical.HasValue && alignment.Vertical.Value != ExcelVerticalAlignment.Bottom)
        {
            var vertStr = alignment.Vertical.Value switch
            {
                ExcelVerticalAlignment.Top => "top",
                ExcelVerticalAlignment.Center => "center",
                ExcelVerticalAlignment.Justify => "justify",
                ExcelVerticalAlignment.Distributed => "distributed",
                _ => "bottom"
            };
            xmlWriter.WriteAttributeString("vertical", vertStr);
        }

        if (alignment.WrapText.HasValue)
            xmlWriter.WriteAttributeString("wrapText", alignment.WrapText.Value ? "1" : "0");

        xmlWriter.WriteEndElement(); // alignment
    }

    private static void WriteCellStyles(XmlWriter xmlWriter)
    {
        xmlWriter.WriteStartElement("cellStyles", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("count", "1");
        xmlWriter.WriteStartElement("cellStyle", SPREADSHEET_ML_NS);
        xmlWriter.WriteAttributeString("name", "Normal");
        xmlWriter.WriteAttributeString("xfId", "0");
        xmlWriter.WriteAttributeString("builtinId", "0");
        xmlWriter.WriteEndElement();
        xmlWriter.WriteEndElement(); // cellStyles
    }

    private static void WriteBorderSide(XmlWriter xmlWriter, string name, ExcelBorderItem? borderItem)
    {
        xmlWriter.WriteStartElement(name, SPREADSHEET_ML_NS);
        if (borderItem is not null && borderItem.Style != ExcelBorderStyle.None)
        {
            var styleStr = borderItem.Style switch
            {
                ExcelBorderStyle.Thin => "thin",
                ExcelBorderStyle.Medium => "medium",
                ExcelBorderStyle.Dashed => "dashed",
                ExcelBorderStyle.Dotted => "dotted",
                ExcelBorderStyle.Thick => "thick",
                ExcelBorderStyle.Double => "double",
                ExcelBorderStyle.Hair => "hair",
                ExcelBorderStyle.MediumDashed => "mediumDashed",
                ExcelBorderStyle.DashDot => "dashDot",
                ExcelBorderStyle.MediumDashDot => "mediumDashDot",
                ExcelBorderStyle.DashDotDot => "dashDotDot",
                ExcelBorderStyle.MediumDashDotDot => "mediumDashDotDot",
                ExcelBorderStyle.SlantedDashDot => "slantedDashDot",
                _ => "none"
            };
            xmlWriter.WriteAttributeString("style", styleStr);

            if (!string.IsNullOrEmpty(borderItem.Color))
            {
                xmlWriter.WriteStartElement("color", SPREADSHEET_ML_NS);
                xmlWriter.WriteAttributeString("rgb", NormalizeArgbColor(borderItem.Color));
                xmlWriter.WriteEndElement();
            }
        }
        xmlWriter.WriteEndElement();
    }

    private static string NormalizeArgbColor(string colorHex)
        => colorHex.Length == 6 ? "FF" + colorHex : colorHex;
}
