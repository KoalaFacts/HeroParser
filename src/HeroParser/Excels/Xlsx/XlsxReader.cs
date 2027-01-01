using System.IO.Compression;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Orchestrates reading of .xlsx files. Opens the ZIP archive, parses metadata,
/// and provides access to individual sheet readers.
/// </summary>
internal sealed class XlsxReader : IDisposable
{
    private readonly ZipArchive archive;
    private readonly XlsxSharedStrings sharedStrings;
    private readonly XlsxStylesheet stylesheet;

    /// <summary>
    /// Opens an .xlsx file from the given stream.
    /// </summary>
    /// <param name="stream">A seekable stream containing the .xlsx file data.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open when this reader is disposed.</param>
    public XlsxReader(Stream stream, bool leaveOpen = false)
    {
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: leaveOpen);
            Workbook = XlsxWorkbook.Parse(archive);
            sharedStrings = ParseSharedStrings(archive);
            stylesheet = ParseStylesheet(archive);
        }
        catch (ExcelException)
        {
            archive?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            archive?.Dispose();
            throw new ExcelException("Failed to open .xlsx file: " + ex.Message, ex);
        }
    }

    /// <summary>The parsed workbook metadata (sheet names and paths).</summary>
    public XlsxWorkbook Workbook { get; }

    internal static string[] ReadSheetNames(Stream stream)
    {
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var workbook = XlsxWorkbook.Parse(archive);
            var sheets = workbook.Sheets;
            var names = new string[sheets.Count];
            for (int i = 0; i < sheets.Count; i++)
            {
                names[i] = sheets[i].Name;
            }
            return names;
        }
        catch (ExcelException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ExcelException("Failed to open .xlsx file: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Opens a sheet reader for the specified sheet.
    /// </summary>
    public XlsxSheetReader OpenSheet(XlsxWorkbook.SheetInfo sheet)
    {
        var entry = archive.GetEntry(sheet.Path)
            ?? throw new ExcelException($"Sheet file '{sheet.Path}' not found in .xlsx archive.");

        new XlsxXml().ValidateEntrySize(entry);
        var stream = entry.Open();
        return new XlsxSheetReader(stream, sharedStrings, stylesheet);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        sharedStrings.Dispose();
        archive.Dispose();
    }

    private static XlsxSharedStrings ParseSharedStrings(ZipArchive archive)
    {
        // sharedStrings.xml may not exist (workbooks with only numbers/formulas)
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
            return XlsxSharedStrings.Empty;

        new XlsxXml().ValidateEntrySize(entry);
        using var stream = entry.Open();
        return XlsxSharedStrings.Parse(stream);
    }

    private static XlsxStylesheet ParseStylesheet(ZipArchive archive)
    {
        var entry = archive.GetEntry("xl/styles.xml");
        if (entry is null)
            return XlsxStylesheet.Parse(null);

        new XlsxXml().ValidateEntrySize(entry);
        using var stream = entry.Open();
        return XlsxStylesheet.Parse(stream);
    }
}
