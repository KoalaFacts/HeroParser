using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Xml;
using HeroParser.Excels.Core;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Streaming reader for a single Excel worksheet. Reads rows one at a time.
/// </summary>
internal sealed class XlsxSheetReader : IDisposable
{
    private readonly XlsxXmlReader reader;
    private readonly XlsxSharedStrings sharedStrings;
    private readonly XlsxStylesheet stylesheet;
    private readonly XlsxRowBuffer row = new();
    private readonly XlsxByteBuffer sharedIndexText = new(16);
    private byte[]? decimalSeparator;
    private bool forBinding;
    private bool inSheetData;
    private bool finished;

    /// <summary>
    /// Creates a new sheet reader for the given worksheet stream.
    /// </summary>
    public XlsxSheetReader(Stream sheetStream, XlsxSharedStrings sharedStrings, XlsxStylesheet stylesheet)
    {
        try
        {
            reader = new XlsxXmlReader(sheetStream, XlsxXml.MAX_WORKSHEET_CHARACTERS_IN_DOCUMENT);
        }
        catch (XmlException ex)
        {
            throw ReadError(ex);
        }

        this.sharedStrings = sharedStrings;
        this.stylesheet = stylesheet;
    }

    /// <summary>The 1-based Excel row number of the current row.</summary>
    public int CurrentRowNumber { get; private set; }

    /// <summary>
    /// Culture that typed record binding will parse cell text with, or <see langword="null"/> to return numeric
    /// cells as stored. The .xlsx format stores numeric cells in invariant notation ("1234.5"); when a binder parses
    /// with a culture whose separators differ (de-DE reads "1234.5" as 12345), numeric cells are re-formatted in that
    /// culture so the binder reads the stored value. Text cells are never changed.
    /// </summary>
    public CultureInfo? NumericCellCulture
    {
        get;
        set
        {
            field = value;
            // Stored numbers use only digits, '.', '-', '+' and 'E'. Replacing the decimal point keeps every stored digit
            // (no round trip through decimal or double); the ASCII minus stays because every binder accepts it.
            decimalSeparator = value is null || value.Name.Length == 0 || value.NumberFormat.NumberDecimalSeparator == "."
                ? null
                : Encoding.UTF8.GetBytes(value.NumberFormat.NumberDecimalSeparator);
        }
    }

    /// <summary>Reads the next row. Returns null when no more rows.</summary>
    public string[]? ReadNextRow() => MoveToNextRow(forBinding: false) ? row.ToStrings(sharedStrings) : null;

    /// <summary>
    /// The current row as UTF-8 text, after <see cref="MoveToNextRow"/> for binding. Valid until the next read.
    /// </summary>
    public CsvRow<byte> CurrentRow(int rowNumber) => row.ToCsvRow(rowNumber, sharedStrings);

    /// <inheritdoc />
    public void Dispose()
    {
        reader.Dispose();
        row.Dispose();
        sharedIndexText.Dispose();
    }

    /// <summary>Moves to the next row. Returns false when no more rows.</summary>
    /// <param name="forBinding">
    /// Whether to prepare the row for <see cref="CurrentRow"/>, which holds a copy of the shared strings and integers
    /// without the white space around them. Otherwise the row only refers to shared strings.
    /// </param>
    public bool MoveToNextRow(bool forBinding)
    {
        this.forBinding = forBinding;
        if (finished)
            return false;

        try
        {
            if (!inSheetData)
                inSheetData = AdvanceToSheetData();

            while (inSheetData && reader.ReadTag())
            {
                if (!reader.IsStart)
                {
                    if (reader.LocalName.SequenceEqual("sheetData"u8))
                        break;
                }
                else if (reader.LocalName.SequenceEqual("row"u8))
                {
                    CurrentRowNumber = reader.TryGetAttribute("r"u8, out var number) && TryParseInt(number, out int rowNumber)
                        ? rowNumber
                        : CurrentRowNumber + 1;
                    ReadRowCells();
                    return true;
                }
            }

            finished = true;
            return false;
        }
        catch (XmlException ex)
        {
            throw ReadError(ex);
        }
    }

    private static ExcelException ReadError(XmlException ex)
        => new("Failed to read Excel worksheet XML; it may be malformed or exceed the document-size limit.", ex);

    private bool AdvanceToSheetData()
    {
        while (reader.ReadTag())
        {
            if (reader.IsStart && reader.LocalName.SequenceEqual("sheetData"u8))
                return !reader.IsEmptyElement;
        }

        return false;
    }

    private void ReadRowCells()
    {
        row.Clear();
        if (reader.IsEmptyElement)
            return;

        int depth = reader.Depth;
        while (reader.ReadTag() && reader.Depth >= depth)
        {
            if (!reader.IsStart || !reader.LocalName.SequenceEqual("c"u8))
                continue;

            int columnIndex = reader.TryGetAttribute("r"u8, out var reference) ? ParseColumnIndex(reference) : row.CellCount;
            var cellType = reader.TryGetAttribute("t"u8, out var type) ? ParseCellType(type) : XlsxCellType.Number;
            bool isDate = cellType == XlsxCellType.Number && reader.TryGetAttribute("s"u8, out var style)
                && TryParseInt(style, out int styleIndex) && styleIndex >= 0 && stylesheet.IsDateFormat(styleIndex);

            row.StartCell(columnIndex);
            if (!reader.IsEmptyElement)
                ReadCell(cellType, isDate);
            if (forBinding)
                row.TrimInteger();
            row.EndCell();
        }

        row.Complete();
    }

    private void ReadCell(XlsxCellType cellType, bool isDate)
    {
        // A shared string cell's text is an index, which is resolved below and not part of the row.
        var target = cellType == XlsxCellType.SharedString ? sharedIndexText : row.Text;
        if (cellType == XlsxCellType.SharedString)
            sharedIndexText.Truncate(0);

        int start = target.Length;
        bool hasValue = false;
        int depth = reader.Depth;
        while (reader.ReadTag() && reader.Depth >= depth)
        {
            if (!reader.IsStart)
                continue;

            if (reader.LocalName.SequenceEqual("v"u8))
            {
                if (cellType == XlsxCellType.InlineString)
                    continue;
                hasValue = true;
                target.Truncate(start);
                if (!reader.IsEmptyElement)
                    reader.ReadText(target);
            }
            else if (cellType == XlsxCellType.InlineString && reader.LocalName.SequenceEqual("is"u8))
            {
                target.Truncate(start);
                if (!reader.IsEmptyElement)
                    ReadInlineString(target);
            }
        }

        if (!hasValue)
            return;

        switch (cellType)
        {
            case XlsxCellType.SharedString:
                if (TryParseInt(sharedIndexText.Written, out int index) && index >= 0 && index < sharedStrings.Count)
                {
                    if (forBinding)
                        row.Text.Append(sharedStrings.GetUtf8(index));
                    row.SetSharedString(index);
                }
                break;
            case XlsxCellType.Boolean:
                var value = target.Written[start..];
                bool isTrue = value.SequenceEqual("1"u8) || Ascii.EqualsIgnoreCase(value, "true"u8);
                target.Truncate(start);
                target.Append(isTrue ? "TRUE"u8 : "FALSE"u8);
                break;
            case XlsxCellType.Error:
                target.Truncate(start);
                break;
            case XlsxCellType.Number:
                ConvertNumber(target, start, isDate);
                break;
            case XlsxCellType.InlineString:
            case XlsxCellType.String:
            default:
                break;
        }
    }

    private void ReadInlineString(XlsxByteBuffer target)
    {
        // <is><t>text</t></is>, or one <t> per rich text run.
        int depth = reader.Depth;
        while (reader.ReadTag() && reader.Depth >= depth)
        {
            if (reader.IsStart && !reader.IsEmptyElement && reader.LocalName.SequenceEqual("t"u8))
                reader.ReadText(target);
        }
    }

    private void ConvertNumber(XlsxByteBuffer target, int start, bool isDate)
    {
        var number = target.Written[start..];
        if (isDate && double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double oleDate))
        {
            target.Truncate(start);
            AppendOleDate(target, oleDate);
            return;
        }

        if (decimalSeparator is null || !number.Contains((byte)'.'))
            return;

        byte[] stored = number.ToArray();
        target.Truncate(start);
        foreach (byte value in stored)
        {
            if (value == '.')
                target.Append(decimalSeparator);
            else
                target.Append(value);
        }
    }

    private static void AppendOleDate(XlsxByteBuffer target, double oleDate)
    {
        var span = target.GetSpan(64);
        int written;
        if (double.IsNaN(oleDate) || double.IsInfinity(oleDate) || oleDate < -657435.0 || oleDate >= 2958466.0)
        {
            // OLE Automation Date limits: -657435.0 (Jan 1, 0100) to 2958465.9999884 (Dec 31, 9999)
            // Degrade gracefully by returning the raw float string in invariant culture
            oleDate.TryFormat(span, out written, provider: CultureInfo.InvariantCulture);
        }
        else if (oleDate < 1.0 && oleDate >= 0.0)
        {
            // Time-only values (< 1.0) are converted to TimeSpan string
            TimeSpan.FromDays(oleDate).TryFormat(span, out written, @"hh\:mm\:ss", CultureInfo.InvariantCulture);
        }
        else
        {
            DateTime.FromOADate(oleDate).TryFormat(span, out written, "s", CultureInfo.InvariantCulture);
        }

        target.Advance(written);
    }

    private static bool TryParseInt(ReadOnlySpan<byte> text, out int value)
        => (Utf8Parser.TryParse(text, out value, out int consumed) && consumed == text.Length)
            // Also accepts surrounding white space, as XML integers allow.
            || int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static XlsxCellType ParseCellType(ReadOnlySpan<byte> type)
    {
        if (type.Length == 1)
        {
            return type[0] switch
            {
                (byte)'s' => XlsxCellType.SharedString,
                (byte)'b' => XlsxCellType.Boolean,
                (byte)'e' => XlsxCellType.Error,
                _ => XlsxCellType.Number // t="n"
            };
        }

        return type.SequenceEqual("inlineStr"u8) ? XlsxCellType.InlineString
            : type.SequenceEqual("str"u8) ? XlsxCellType.String
            : XlsxCellType.Number;
    }

    private static int ParseColumnIndex(ReadOnlySpan<byte> cellRef)
    {
        // One to three capital letters followed by a digit cover every reference Excel writes; XFD is the last.
        int index = 0;
        for (int i = 0; i < cellRef.Length && i < 4; i++)
        {
            int letter = cellRef[i] - 'A';
            if ((uint)letter < 26 && i < 3)
                index = index * 26 + letter + 1;
            else if (i > 0 && (uint)(cellRef[i] - '0') <= 9 && index <= XlsxWriter.SheetWriter.MAX_COLUMNS)
                return index - 1;
            else
                break;
        }

        return ParseColumnIndex(Encoding.UTF8.GetString(cellRef));
    }

    /// <summary>
    /// Parses the column index from a cell reference like "A1", "B3", "AA26".
    /// Returns 0-based column index (A=0, B=1, ..., Z=25, AA=26, etc.).
    /// </summary>
    internal static int ParseColumnIndex(string cellRef)
    {
        // Excel's maximum column is XFD (1-based 16384 / 0-based 16383). Cap the loop
        // so an attacker-crafted cellRef like "ZZZZZZZZZZZZ1" can't overflow the int
        // multiplication and bypass downstream bounds checks.
        const int MAX_ONE_BASED_COLUMN = 16384;

        int columnIndex = 0;
        int i = 0;

        while (i < cellRef.Length && char.IsLetter(cellRef[i]))
        {
            columnIndex = columnIndex * 26 + (char.ToUpperInvariant(cellRef[i]) - 'A' + 1);
            if (columnIndex > MAX_ONE_BASED_COLUMN)
            {
                throw new ExcelException(
                    $"Cell reference '{cellRef}' exceeds Excel's maximum column 'XFD' ({MAX_ONE_BASED_COLUMN}).");
            }
            i++;
        }

        if (i == 0)
        {
            throw new ExcelException($"Cell reference '{cellRef}' is invalid: it does not start with any letters.");
        }

        return columnIndex - 1; // Convert from 1-based to 0-based
    }
}
