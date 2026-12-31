using System.IO.Compression;
using System.Text;
using System.Xml;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Parses workbook metadata (sheet names, indices, paths) from an .xlsx file.
/// </summary>
internal sealed class XlsxWorkbook
{
    private const string WORKSHEET_REL_TYPE_TRANSITIONAL = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet";
    private const string WORKSHEET_REL_TYPE_STRICT = "http://purl.oclc.org/ooxml/officeDocument/relationships/worksheet";

    private static ReadOnlySpan<byte> RelationshipsTransitional => "http://schemas.openxmlformats.org/officeDocument/2006/relationships"u8;
    private static ReadOnlySpan<byte> RelationshipsStrict => "http://purl.oclc.org/ooxml/officeDocument/relationships"u8;

    /// <summary>Information about a sheet in the workbook.</summary>
    public record SheetInfo(string Name, int Index, string Path);

    private readonly SheetInfo[] sheets;

    private XlsxWorkbook(SheetInfo[] sheets)
    {
        this.sheets = sheets;
    }

    /// <summary>All sheets in order.</summary>
    public IReadOnlyList<SheetInfo> Sheets => sheets;

    /// <summary>Gets a sheet by name.</summary>
    /// <exception cref="ExcelException">Thrown if no sheet with the given name exists.</exception>
    public SheetInfo GetSheetByName(string name)
    {
        for (int i = 0; i < sheets.Length; i++)
        {
            if (string.Equals(sheets[i].Name, name, StringComparison.Ordinal))
                return sheets[i];
        }

        throw new ExcelException($"Sheet '{name}' not found in workbook.");
    }

    /// <summary>Gets a sheet by zero-based index.</summary>
    /// <exception cref="ExcelException">Thrown if the index is out of range.</exception>
    public SheetInfo GetSheetByIndex(int index)
    {
        if ((uint)index >= (uint)sheets.Length)
            throw new ExcelException($"Sheet index {index} is out of range. Workbook contains {sheets.Length} sheet(s).");

        return sheets[index];
    }

    /// <summary>Gets the first sheet in the workbook.</summary>
    /// <exception cref="ExcelException">Thrown if the workbook has no sheets.</exception>
    public SheetInfo GetFirstSheet()
    {
        if (sheets.Length == 0)
            throw new ExcelException("Workbook contains no sheets.");

        return sheets[0];
    }

    /// <summary>
    /// Parses workbook.xml and workbook.xml.rels from the given ZIP archive.
    /// </summary>
    public static XlsxWorkbook Parse(ZipArchive archive)
    {
        // Step 1: Parse relationships to map rId -> target path
        var relationships = ParseRelationships(archive);

        // Step 2: Parse workbook.xml to get sheet definitions
        var sheetEntries = ParseWorkbookSheets(archive);

        // Step 3: Filter to worksheets and combine with resolved paths while preserving workbook order
        var sheets = new List<SheetInfo>(sheetEntries.Count);
        for (int i = 0; i < sheetEntries.Count; i++)
        {
            var (name, rId) = sheetEntries[i];
            if (!relationships.TryGetValue(rId, out var rel))
                throw new ExcelException($"Relationship '{rId}' for sheet '{name}' not found.");

            if (!IsWorksheetRelationshipType(rel.Type))
                continue;

            var path = NormalizePath(rel.Target);
            sheets.Add(new SheetInfo(name, sheets.Count, path));
        }

        return new XlsxWorkbook([.. sheets]);
    }

    private static bool IsWorksheetRelationshipType(string? relationshipType)
        => string.Equals(relationshipType, WORKSHEET_REL_TYPE_TRANSITIONAL, StringComparison.Ordinal)
            || string.Equals(relationshipType, WORKSHEET_REL_TYPE_STRICT, StringComparison.Ordinal);

    private static Dictionary<string, (string Target, string? Type)> ParseRelationships(ZipArchive archive)
    {
        var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels");
        if (relsEntry is null)
            return [];

        new XlsxXml().ValidateEntrySize(relsEntry);
        var relationships = new Dictionary<string, (string Target, string? Type)>(StringComparer.Ordinal);

        using var stream = relsEntry.Open();
        using var reader = new XlsxXmlReader(stream, XlsxXml.MAX_CHARACTERS_IN_DOCUMENT);

        while (reader.ReadTag())
        {
            if (reader.IsStart && reader.LocalName.SequenceEqual("Relationship"u8)
                && GetAttribute(reader, "Id"u8) is { } id && GetAttribute(reader, "Target"u8) is { } target)
            {
                relationships[id] = (target, GetAttribute(reader, "Type"u8));
            }
        }

        return relationships;
    }

    private static List<(string Name, string RId)> ParseWorkbookSheets(ZipArchive archive)
    {
        var workbookEntry = archive.GetEntry("xl/workbook.xml")
            ?? throw new ExcelException("Missing xl/workbook.xml in .xlsx archive.");

        new XlsxXml().ValidateEntrySize(workbookEntry);
        var sheets = new List<(string Name, string RId)>();

        using (var stream = workbookEntry.Open())
        using (var reader = new XlsxXmlReader(stream, XlsxXml.MAX_CHARACTERS_IN_DOCUMENT))
        {
            if (TryParseSheets(reader, sheets))
                return sheets;
        }

        sheets.Clear();
        using var unusualStream = workbookEntry.Open();
        ParseSheetsWithNamespaces(unusualStream, sheets);
        return sheets;
    }

    // Reads workbooks that declare the namespace of the relationship ids once, on the root element, as Excel does.
    // Returns false for any other, because XlsxXmlReader does not resolve namespaces.
    private static bool TryParseSheets(XlsxXmlReader reader, List<(string Name, string RId)> sheets)
    {
        byte[]? declaration = null;
        byte[] idAttribute = [];
        while (reader.ReadTag())
        {
            if (!reader.IsStart)
                continue;

            if (declaration is null)
            {
                if (!reader.TryGetDeclaredPrefix(RelationshipsTransitional, out var prefix)
                    && !reader.TryGetDeclaredPrefix(RelationshipsStrict, out prefix))
                {
                    return false;
                }

                declaration = [.. "xmlns:"u8, .. prefix];
                idAttribute = [.. prefix, .. ":id"u8];
            }
            else if (reader.TryGetAttribute(declaration, out _))
            {
                return false;
            }

            if (!reader.LocalName.SequenceEqual("sheet"u8))
                continue;
            if (GetAttribute(reader, "name"u8) is not { } name || GetAttribute(reader, idAttribute) is not { } rId)
                return false;
            sheets.Add((name, rId));
        }

        return true;
    }

    private static void ParseSheetsWithNamespaces(Stream stream, List<(string Name, string RId)> sheets)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = XlsxXml.MAX_CHARACTERS_IN_DOCUMENT
        });
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "sheet"
                && reader.GetAttribute("name") is { } name
                && (reader.GetAttribute("id", Encoding.UTF8.GetString(RelationshipsTransitional))
                    ?? reader.GetAttribute("id", Encoding.UTF8.GetString(RelationshipsStrict))) is { } rId)
            {
                sheets.Add((name, rId));
            }
        }
    }

    private static string? GetAttribute(XlsxXmlReader reader, ReadOnlySpan<byte> name)
        => reader.TryGetAttribute(name, out var value) ? Encoding.UTF8.GetString(value) : null;

    private static string NormalizePath(string target)
    {
        // Targets in rels are relative to the xl/ directory
        // e.g., "worksheets/sheet1.xml" → "xl/worksheets/sheet1.xml"
        if (target.StartsWith('/'))
            return target[1..]; // absolute path from package root

        return "xl/" + target;
    }
}
