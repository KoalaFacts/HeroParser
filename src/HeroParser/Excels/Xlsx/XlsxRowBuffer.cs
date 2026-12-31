using System.Runtime.InteropServices;
using System.Text;
using HeroParser.Excels.Core;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// The cells of one worksheet row as UTF-8 text in the layout of <see cref="CsvRow{T}"/>, reused across rows.
/// </summary>
/// <remarks>
/// Cells are separated by one byte and columns without a cell are empty. A row whose cells are out of order or
/// repeat a column is rearranged when it is complete; the last cell of a column wins.
/// </remarks>
internal sealed class XlsxRowBuffer : CsvRowStrings, IDisposable
{
    /// <summary>
    /// Most text a row may hold. A small file can point thousands of cells at one long shared string.
    /// </summary>
    internal const int MAX_ROW_BYTES = 256_000_000;

    private const byte DELIMITER = 0x01;

    private readonly List<Cell> cells = [];
    // The whole text of trimmed cells that are not shared strings, by column.
    private readonly Dictionary<int, string> untrimmed = [];
    private XlsxByteBuffer spare = new(0);
    private int[] columnEnds = new int[32];
    private Cell current;
    private XlsxSharedStrings? shared;
    private bool ordered = true;
    private int columnCount;

    /// <summary>The text of the row so far; the current cell appends its value here.</summary>
    public XlsxByteBuffer Text { get; private set; } = new(1024);

    /// <summary>The number of cells read so far, which can be lower than the column count.</summary>
    public int CellCount => cells.Count;

    /// <summary>Throws when the text of a row, in bytes or characters, is over <see cref="MAX_ROW_BYTES"/>.</summary>
    internal static void CheckRowSize(long size)
    {
        if (size > MAX_ROW_BYTES)
            throw new ExcelException($"A worksheet row holds more than {MAX_ROW_BYTES} bytes of text.");
    }

    public void Clear()
    {
        cells.Clear();
        Text.Truncate(0);
        columnEnds[0] = -1;
        columnCount = 0;
        ordered = true;
        if (untrimmed.Count > 0)
            untrimmed.Clear();
    }

    public void StartCell(int column)
    {
        if (column < columnCount)
        {
            ordered = false;
        }
        else if (ordered)
        {
            // Close every column before this one; all but the last of them have no cell.
            EnsureColumns(column + 1);
            for (; columnCount < column; columnCount++)
                EndColumn(columnCount);
            if (column > 0)
                Text.Append(DELIMITER);
        }

        columnCount = Math.Max(columnCount, column + 1);
        if (!ordered)
            untrimmed.Remove(column);
        current = new Cell { Column = column, Start = Text.Length, SharedString = -1 };
    }

    public void SetSharedString(int index) => current.SharedString = index;

    /// <summary>
    /// Removes white space around an integer in the current cell, which text cells may have and UTF-8 parsing rejects.
    /// <see cref="Get"/> still returns the whole text.
    /// </summary>
    public void TrimInteger()
    {
        var text = Text.Written[current.Start..];
        if (text.IsEmpty || (text[0] > ' ' && text[^1] > ' '))
            return;

        var integer = text.Trim(" \t\r\n"u8);
        var digits = integer.StartsWith("\u2212"u8) ? integer[3..]
            : integer.StartsWith("-"u8) || integer.StartsWith("+"u8) ? integer[1..]
            : integer;
        if (digits.IsEmpty || digits.IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0)
            return;

        if (current.SharedString < 0)
            untrimmed[current.Column] = Encoding.UTF8.GetString(text);
        // The integer moves towards the start of the same array.
        Text.Truncate(current.Start);
        Text.Append(integer);
    }

    public void EndCell()
    {
        current.End = Text.Length;
        CheckRowSize(current.End);
        cells.Add(current);
        if (ordered)
            columnEnds[current.Column + 1] = Text.Length;
    }

    /// <summary>Completes the row after its last cell.</summary>
    public void Complete()
    {
        if (ordered)
            return;

        EnsureColumns(columnCount);
        // Holds the index of each column's cell until its end replaces it.
        var cellOfColumn = columnEnds.AsSpan(1, columnCount);
        cellOfColumn.Fill(-1);
        for (int i = 0; i < cells.Count; i++)
            cellOfColumn[cells[i].Column] = i;

        spare.Truncate(0);
        var ordinal = CollectionsMarshal.AsSpan(cells);
        for (int column = 0; column < columnCount; column++)
        {
            if (column > 0)
                spare.Append(DELIMITER);
            if (cellOfColumn[column] >= 0)
            {
                ref readonly var cell = ref ordinal[cellOfColumn[column]];
                spare.Append(Text.Written[cell.Start..cell.End]);
            }
            cellOfColumn[column] = spare.Length;
        }

        (Text, spare) = (spare, Text);
    }

    /// <summary>Returns the row, whose shared strings come from <paramref name="sharedStrings"/> as one instance each.</summary>
    public CsvRow<byte> ToCsvRow(int rowNumber, XlsxSharedStrings sharedStrings)
    {
        shared = sharedStrings;
        return new(Text.Written, columnEnds, columnCount, rowNumber, rowNumber, strings: this);
    }

    /// <inheritdoc />
    public override string? Get(int index)
    {
        if (untrimmed.Count > 0 && untrimmed.TryGetValue(index, out string? text))
            return text;

        // Most rows have a cell in every column. Otherwise earlier columns without a cell put this one further left.
        // The last cell of a column wins.
        var ordinal = CollectionsMarshal.AsSpan(cells);
        int at = ordered ? Math.Min(index, ordinal.Length - 1) : ordinal.Length - 1;
        while (at >= 0 && (ordered ? ordinal[at].Column > index : ordinal[at].Column != index))
            at--;
        return shared is not null && at >= 0 && ordinal[at].Column == index && ordinal[at].SharedString >= 0
            ? shared[ordinal[at].SharedString]
            : null;
    }

    public string[] ToStrings(XlsxSharedStrings sharedStrings)
    {
        if (columnCount == 0)
            return [];

        var result = new string[columnCount];
        Array.Fill(result, "");
        foreach (ref readonly var cell in CollectionsMarshal.AsSpan(cells))
        {
            // Repeated shared strings stay one instance.
            result[cell.Column] = cell.SharedString >= 0
                ? sharedStrings[cell.SharedString]
                : Encoding.UTF8.GetString(ColumnText(cell.Column));
        }

        return result;
    }

    private ReadOnlySpan<byte> ColumnText(int column)
        => Text.Written[(columnEnds[column] + 1)..columnEnds[column + 1]];

    /// <summary>Returns the pooled buffers.</summary>
    public void Dispose()
    {
        Text.Dispose();
        spare.Dispose();
    }

    // The previous column's end was set by its cell. A column without a cell ends where it starts.
    private void EndColumn(int column)
    {
        if (column > 0)
            Text.Append(DELIMITER);
        columnEnds[column + 1] = Text.Length;
    }

    private void EnsureColumns(int count)
    {
        if (columnEnds.Length < count + 1)
            Array.Resize(ref columnEnds, Math.Max(columnEnds.Length * 2, count + 1));
    }

    private struct Cell
    {
        public int Column;
        public int Start;
        public int End;
        // Index into the shared string table, or -1.
        public int SharedString;
    }
}
