using System.Text;
using System.Xml;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

// Creates a valid .xlsx ZIP package by writing its XML parts as UTF-8.
// Usage:
//   using var writer = new XlsxWriter(stream);
//   var sheet = writer.StartSheet("Sheet1");
//   sheet.WriteHeaderRow(["Name", "Age"]);
//   sheet.StartRow(2);
//   sheet.WriteCellString(1, "Alice");
//   sheet.WriteCellNumber(2, 30);
//   sheet.EndRow();
//   sheet.Close();
//   // Dispose writes the workbook-level XML parts.
/// <summary>
/// Low-level writer for creating .xlsx packages. Manages ZIP archive entries and XML generation.
/// </summary>
/// <remarks>
/// This type is public to support source-generated direct writers that avoid boxing.
/// Prefer the higher-level <c>Excel.Write&lt;T&gt;()</c> API for general use.
/// </remarks>
public sealed partial class XlsxWriter : IDisposable
{
    // numFmtId 14 = "m/d/yyyy" (built-in Excel date format, always recognised as date by readers)
    private const int DATE_NUM_FMT_ID = 14;
    // Style index 0 = General (default), style index 1 = date format
    private const int DATE_STYLE_INDEX = 1;

    // Most workbooks register no style of their own.
    private static readonly Lazy<byte[]> defaultStyles = new(() => CreateStyles(new XlsxStyleRegistry()));

    private readonly XlsxPackageWriter package;
    private readonly XlsxSharedStringTable sharedStrings;
    private readonly XlsxStyleRegistry styleRegistry = new();
    private readonly List<string> sheetNames = [];
    private readonly ExcelInjectionProtection injectionProtection;
    private bool disposed;

    /// <summary>Opens a new .xlsx writer over the given stream in Create mode.</summary>
    /// <param name="stream">Writable stream to receive the .xlsx data.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream is not closed on Dispose.</param>
    /// <param name="injectionProtection">
    /// Controls how string cells beginning with formula-trigger characters are sanitised.
    /// Defaults to <see cref="ExcelInjectionProtection.EscapeWithApostrophe"/>.
    /// </param>
    public XlsxWriter(Stream stream, bool leaveOpen = false, ExcelInjectionProtection injectionProtection = ExcelInjectionProtection.EscapeWithApostrophe)
        : this(stream, leaveOpen, injectionProtection, new XlsxSharedStringTable())
    {
    }

    /// <summary>
    /// Opens a new .xlsx writer configured for streaming exports with a bounded shared string table
    /// that falls back to inline strings once the table budget is reached.
    /// </summary>
    /// <param name="stream">Writable stream to receive the .xlsx data.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream is not closed on Dispose.</param>
    /// <param name="injectionProtection">
    /// Controls how string cells beginning with formula-trigger characters are sanitised.
    /// Defaults to <see cref="ExcelInjectionProtection.EscapeWithApostrophe"/>.
    /// </param>
    /// <returns>A streaming-configured <see cref="XlsxWriter"/> instance.</returns>
    public static XlsxWriter CreateStreaming(
        Stream stream,
        bool leaveOpen = false,
        ExcelInjectionProtection injectionProtection = ExcelInjectionProtection.EscapeWithApostrophe)
        => new(
            stream,
            leaveOpen,
            injectionProtection,
            new XlsxSharedStringTable(
                XlsxSharedStringTable.STREAMING_MAX_ENTRIES,
                XlsxSharedStringTable.STREAMING_MAX_TOTAL_CHARS,
                XlsxSharedStringTable.STREAMING_MAX_SINGLE_STRING_CHARS));

    internal XlsxWriter(
        Stream stream,
        bool leaveOpen,
        ExcelInjectionProtection injectionProtection,
        XlsxSharedStringTable sharedStrings)
    {
        this.sharedStrings = sharedStrings ?? throw new ArgumentNullException(nameof(sharedStrings));
        package = new XlsxPackageWriter(stream, leaveOpen);
        this.injectionProtection = injectionProtection;
    }

    // Maximum sheet name length per Excel specification.
    private const int MAX_SHEET_NAME_LENGTH = 31;

    // Characters not allowed in Excel sheet names.
    private static ReadOnlySpan<char> IllegalSheetNameChars => ['\\', '/', '?', '*', '[', ']', ':'];

    /// <summary>Registers a style in the stylesheet registry and returns its index.</summary>
    /// <param name="style">The cell style to register.</param>
    /// <returns>The resolved 0-based style index.</returns>
    public int RegisterStyle(ExcelStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return styleRegistry.RegisterStyle(style);
    }

    /// <summary>Starts a new sheet and returns a writer for it.</summary>
    /// <param name="name">The worksheet name (max 31 chars, no illegal characters).</param>
    /// <returns>A <see cref="SheetWriter"/> for writing rows and cells.</returns>
    public SheetWriter StartSheet(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateSheetName(name);

        int sheetIndex = sheetNames.Count + 1;
        sheetNames.Add(name);

        return new SheetWriter(package.OpenPart($"xl/worksheets/sheet{sheetIndex}.xml"), sharedStrings, injectionProtection);
    }

    /// <summary>Finalises the workbook by writing package-level XML parts and disposes the archive.</summary>
    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;

        try
        {
            WriteContentTypes();
            WriteRootRels();
            WriteWorkbook();
            WriteWorkbookRels();
            WriteSharedStrings();
            WriteStyles();
        }
        finally
        {
            sharedStrings.Dispose();
            package.Dispose();
        }
    }

    // --- zip part writers ---

    private void WriteContentTypes()
    {
        using var part = package.OpenPart("[Content_Types].xml");
        part.Write("""
            <?xml version="1.0" encoding="utf-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" /><Default Extension="xml" ContentType="application/xml" /><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml" /><Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml" /><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml" />
            """u8);
        for (int i = 1; i <= sheetNames.Count; i++)
        {
            part.Write("<Override PartName=\"/xl/worksheets/sheet"u8);
            part.Write(i);
            part.Write(".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\" />"u8);
        }
        part.Write("</Types>"u8);
    }

    private void WriteRootRels()
    {
        using var part = package.OpenPart("_rels/.rels");
        part.Write("""
            <?xml version="1.0" encoding="utf-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml" /></Relationships>
            """u8);
    }

    private void WriteWorkbook()
    {
        using var part = package.OpenPart("xl/workbook.xml");
        part.Write("""
            <?xml version="1.0" encoding="utf-8" standalone="yes"?><workbook xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheets>
            """u8);
        for (int i = 1; i <= sheetNames.Count; i++)
        {
            part.Write("<sheet name=\""u8);
            part.WriteEscapedAttribute(sheetNames[i - 1]);
            part.Write("\" sheetId=\""u8);
            part.Write(i);
            part.Write("\" r:id=\"rId"u8);
            part.Write(i);
            part.Write("\" />"u8);
        }
        part.Write("</sheets></workbook>"u8);
    }

    private void WriteWorkbookRels()
    {
        using var part = package.OpenPart("xl/_rels/workbook.xml.rels");
        part.Write("""
            <?xml version="1.0" encoding="utf-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
            """u8);
        for (int i = 1; i <= sheetNames.Count; i++)
        {
            part.Write("<Relationship Id=\"rId"u8);
            part.Write(i);
            part.Write("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet"u8);
            part.Write(i);
            part.Write(".xml\" />"u8);
        }
        part.Write("<Relationship Id=\"rId"u8);
        part.Write(sheetNames.Count + 1);
        part.Write("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings\" Target=\"sharedStrings.xml\" /><Relationship Id=\"rId"u8);
        part.Write(sheetNames.Count + 2);
        part.Write("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\" /></Relationships>"u8);
    }

    private void WriteSharedStrings()
    {
        using var part = package.OpenPart("xl/sharedStrings.xml");
        var strings = sharedStrings.Strings;

        part.Write("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?><sst count=\""u8);
        part.Write(strings.Count);
        part.Write("\" uniqueCount=\""u8);
        part.Write(strings.Count);
        part.Write("\" xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"u8);

        foreach (var text in strings)
        {
            part.Write("<si><t"u8);
            part.WriteTextTagEnd(text);
            part.WriteEscaped(text);
            part.MarkRepeat(0);
            part.Write("</t></si>"u8);
        }

        part.Write("</sst>"u8);
    }

    private void WriteStyles()
    {
        byte[] styles = styleRegistry.IsDefault ? defaultStyles.Value : CreateStyles(styleRegistry);
        using var part = package.OpenPart("xl/styles.xml");
        part.Write(styles);
    }

    private static byte[] CreateStyles(XlsxStyleRegistry styleRegistry)
    {
        using var xml = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false,
            NewLineHandling = NewLineHandling.Entitize
        };
        using (var xmlWriter = XmlWriter.Create(xml, settings))
            new XlsxStylesheetWriter(styleRegistry).WriteTo(xmlWriter);

        return xml.ToArray();
    }

    // --- sheet name validation ---

    private void ValidateSheetName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        if (name.Length > MAX_SHEET_NAME_LENGTH)
            throw new ExcelException($"Sheet name '{name}' exceeds the maximum length of {MAX_SHEET_NAME_LENGTH} characters.");

        if (name.AsSpan().IndexOfAny(IllegalSheetNameChars) >= 0)
            throw new ExcelException($"Sheet name '{name}' contains illegal characters. The characters \\, /, ?, *, [, ], : are not allowed.");

        if (name[0] == '\'' || name[^1] == '\'')
            throw new ExcelException($"Sheet name '{name}' must not start or end with an apostrophe.");

        foreach (var existing in sheetNames)
        {
            if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                throw new ExcelException($"A sheet named '{name}' already exists. Sheet names must be unique (case-insensitive).");
        }
    }

    // --- column letter helper ---

    // Cache for column letters A..XFD (max 16384 columns in Excel).
    // Built lazily on first use per column index. Common columns (A-Z) avoid all allocation after first call.
    private static readonly string[] columnLetterCache = new string[16384];

    // Converts a 0-based column index to an Excel column letter (A, B, …, Z, AA, AB, …).
    internal static string GetColumnLetter(int columnIndex)
    {
        if ((uint)columnIndex < (uint)columnLetterCache.Length)
        {
            // Benign race: concurrent threads may both compute and write the same value.
            // Reference writes are atomic in .NET; Volatile.Read prevents stale cache reads.
            var cached = Volatile.Read(ref columnLetterCache[columnIndex]);
            if (cached is not null)
                return cached;
            var value = BuildColumnLetter(columnIndex);
            Volatile.Write(ref columnLetterCache[columnIndex], value);
            return value;
        }

        return BuildColumnLetter(columnIndex);
    }

    private static string BuildColumnLetter(int columnIndex)
    {
        // Max 3 chars for Excel columns (A..XFD)
        Span<char> buf = stackalloc char[3];
        int pos = 3;
        int index = columnIndex;
        do
        {
            buf[--pos] = (char)('A' + index % 26);
            index = index / 26 - 1;
        }
        while (index >= 0);
        return new string(buf[pos..]);
    }

    // Builds a cell reference (e.g. "B3") into the provided buffer and returns the length written.
    // Buffer must be at least 10 chars (3 for column + 7 for row number up to 1048576).
    internal static int FormatCellRef(Span<char> buffer, int columnIndex0Based, int rowNumber)
    {
        var colLetter = GetColumnLetter(columnIndex0Based);
        colLetter.AsSpan().CopyTo(buffer);
        int pos = colLetter.Length;
        rowNumber.TryFormat(buffer[pos..], out int written);
        return pos + written;
    }
}
