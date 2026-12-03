using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

public sealed partial class XlsxWriter
{
    private void WriteStyles()
    {
        using var xmlWriter = OpenXmlWriter("xl/styles.xml");
        const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        xmlWriter.WriteStartDocument(standalone: true);
        xmlWriter.WriteStartElement("styleSheet", ns);

        // 1. Custom Number Formats
        var numFmts = styleRegistry.NumberFormats;
        if (numFmts.Count > 0)
        {
            xmlWriter.WriteStartElement("numFmts", ns);
            xmlWriter.WriteAttributeString("count", numFmts.Count.ToString());
            for (int i = 0; i < numFmts.Count; i++)
            {
                xmlWriter.WriteStartElement("numFmt", ns);
                xmlWriter.WriteAttributeString("numFmtId", (164 + i).ToString());
                xmlWriter.WriteAttributeString("formatCode", numFmts[i]);
                xmlWriter.WriteEndElement();
            }
            xmlWriter.WriteEndElement(); // numFmts
        }

        // 2. Fonts
        var fonts = styleRegistry.Fonts;
        xmlWriter.WriteStartElement("fonts", ns);
        xmlWriter.WriteAttributeString("count", fonts.Count.ToString());
        foreach (var font in fonts)
        {
            xmlWriter.WriteStartElement("font", ns);

            if (font.Bold)
            {
                xmlWriter.WriteStartElement("b", ns);
                xmlWriter.WriteEndElement();
            }
            if (font.Italic)
            {
                xmlWriter.WriteStartElement("i", ns);
                xmlWriter.WriteEndElement();
            }

            if (font.Size.HasValue)
            {
                xmlWriter.WriteStartElement("sz", ns);
                xmlWriter.WriteAttributeString("val", font.Size.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                xmlWriter.WriteEndElement();
            }

            if (!string.IsNullOrEmpty(font.Name))
            {
                xmlWriter.WriteStartElement("name", ns);
                xmlWriter.WriteAttributeString("val", font.Name);
                xmlWriter.WriteEndElement();
            }

            if (!string.IsNullOrEmpty(font.Color))
            {
                var colorHex = font.Color;
                if (colorHex.Length == 6)
                    colorHex = "FF" + colorHex; // Prepend alpha channel
                xmlWriter.WriteStartElement("color", ns);
                xmlWriter.WriteAttributeString("rgb", colorHex);
                xmlWriter.WriteEndElement();
            }

            xmlWriter.WriteEndElement(); // font
        }
        xmlWriter.WriteEndElement(); // fonts

        // 3. Fills
        var fills = styleRegistry.Fills;
        xmlWriter.WriteStartElement("fills", ns);
        xmlWriter.WriteAttributeString("count", fills.Count.ToString());
        foreach (var fill in fills)
        {
            xmlWriter.WriteStartElement("fill", ns);
            xmlWriter.WriteStartElement("patternFill", ns);
            xmlWriter.WriteAttributeString("patternType", fill.PatternType);

            if (!string.IsNullOrEmpty(fill.ForegroundColor))
            {
                var colorHex = fill.ForegroundColor;
                if (colorHex.Length == 6)
                    colorHex = "FF" + colorHex;
                xmlWriter.WriteStartElement("fgColor", ns);
                xmlWriter.WriteAttributeString("rgb", colorHex);
                xmlWriter.WriteEndElement();
            }

            if (!string.IsNullOrEmpty(fill.BackgroundColor))
            {
                var colorHex = fill.BackgroundColor;
                if (colorHex.Length == 6)
                    colorHex = "FF" + colorHex;
                xmlWriter.WriteStartElement("bgColor", ns);
                xmlWriter.WriteAttributeString("rgb", colorHex);
                xmlWriter.WriteEndElement();
            }

            xmlWriter.WriteEndElement(); // patternFill
            xmlWriter.WriteEndElement(); // fill
        }
        xmlWriter.WriteEndElement(); // fills

        // 4. Borders
        var borders = styleRegistry.Borders;
        xmlWriter.WriteStartElement("borders", ns);
        xmlWriter.WriteAttributeString("count", borders.Count.ToString());
        foreach (var border in borders)
        {
            xmlWriter.WriteStartElement("border", ns);

            WriteBorderSide(xmlWriter, ns, "left", border.Left);
            WriteBorderSide(xmlWriter, ns, "right", border.Right);
            WriteBorderSide(xmlWriter, ns, "top", border.Top);
            WriteBorderSide(xmlWriter, ns, "bottom", border.Bottom);
            xmlWriter.WriteStartElement("diagonal", ns);
            xmlWriter.WriteEndElement();

            xmlWriter.WriteEndElement(); // border
        }
        xmlWriter.WriteEndElement(); // borders

        // 5. cellStyleXfs (default Normal style xf)
        xmlWriter.WriteStartElement("cellStyleXfs", ns);
        xmlWriter.WriteAttributeString("count", "1");
        xmlWriter.WriteStartElement("xf", ns);
        xmlWriter.WriteAttributeString("numFmtId", "0");
        xmlWriter.WriteAttributeString("fontId", "0");
        xmlWriter.WriteAttributeString("fillId", "0");
        xmlWriter.WriteAttributeString("borderId", "0");
        xmlWriter.WriteEndElement();
        xmlWriter.WriteEndElement(); // cellStyleXfs

        // 6. cellXfs
        var xfs = styleRegistry.Xfs;
        xmlWriter.WriteStartElement("cellXfs", ns);
        xmlWriter.WriteAttributeString("count", xfs.Count.ToString());
        foreach (var xf in xfs)
        {
            xmlWriter.WriteStartElement("xf", ns);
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
            {
                xmlWriter.WriteAttributeString("applyAlignment", "1");
                xmlWriter.WriteStartElement("alignment", ns);

                if (xf.Alignment.Horizontal.HasValue && xf.Alignment.Horizontal.Value != ExcelHorizontalAlignment.General)
                {
                    var horizStr = xf.Alignment.Horizontal.Value switch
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

                if (xf.Alignment.Vertical.HasValue && xf.Alignment.Vertical.Value != ExcelVerticalAlignment.Bottom)
                {
                    var vertStr = xf.Alignment.Vertical.Value switch
                    {
                        ExcelVerticalAlignment.Top => "top",
                        ExcelVerticalAlignment.Center => "center",
                        ExcelVerticalAlignment.Justify => "justify",
                        ExcelVerticalAlignment.Distributed => "distributed",
                        _ => "bottom"
                    };
                    xmlWriter.WriteAttributeString("vertical", vertStr);
                }

                if (xf.Alignment.WrapText.HasValue)
                {
                    xmlWriter.WriteAttributeString("wrapText", xf.Alignment.WrapText.Value ? "1" : "0");
                }

                xmlWriter.WriteEndElement(); // alignment
            }

            xmlWriter.WriteEndElement(); // xf
        }
        xmlWriter.WriteEndElement(); // cellXfs

        // 7. cellStyles
        xmlWriter.WriteStartElement("cellStyles", ns);
        xmlWriter.WriteAttributeString("count", "1");
        xmlWriter.WriteStartElement("cellStyle", ns);
        xmlWriter.WriteAttributeString("name", "Normal");
        xmlWriter.WriteAttributeString("xfId", "0");
        xmlWriter.WriteAttributeString("builtinId", "0");
        xmlWriter.WriteEndElement();
        xmlWriter.WriteEndElement(); // cellStyles

        xmlWriter.WriteEndElement(); // styleSheet
        xmlWriter.WriteEndDocument();
    }

    private static void WriteBorderSide(XmlWriter w, string ns, string name, ExcelBorderItem? borderItem)
    {
        w.WriteStartElement(name, ns);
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
            w.WriteAttributeString("style", styleStr);

            if (!string.IsNullOrEmpty(borderItem.Color))
            {
                var colorHex = borderItem.Color;
                if (colorHex.Length == 6)
                    colorHex = "FF" + colorHex;
                w.WriteStartElement("color", ns);
                w.WriteAttributeString("rgb", colorHex);
                w.WriteEndElement();
            }
        }
        w.WriteEndElement();
    }
}
