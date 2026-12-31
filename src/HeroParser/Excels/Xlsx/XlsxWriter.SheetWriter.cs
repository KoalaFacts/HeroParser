using System.Globalization;
using System.Text;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

public sealed partial class XlsxWriter
{
    // SheetWriter — writes a single xl/worksheets/sheetN.xml entry
    // =========================================================================

    // Writes cells into a single worksheet.
    // Call WriteHeaderRow (optional), then for each data row:
    //   StartRow → WriteCellXxx (one per column) → EndRow
    // Call Close() when all rows are written.
    /// <summary>
    /// Writes cells into a single Excel worksheet within an <see cref="XlsxWriter"/>.
    /// Uses direct UTF-8 byte output instead of XmlWriter for zero per-cell allocations.
    /// </summary>
    public sealed partial class SheetWriter : IDisposable
    {
        internal const int MAX_ROWS = 1_048_576;
        internal const int MAX_COLUMNS = 16_384;
        internal const int MAX_CELL_TEXT_LENGTH = 32_767;

        private readonly XlsxPartWriter output;
        private readonly XlsxSharedStringTable sharedStrings;
        private readonly ExcelInjectionProtection injectionProtection;
        // The current row number as UTF-8 digits, which every cell reference in the row repeats.
        private readonly byte[] rowNumberText = new byte[PADDED_LENGTH];
        private int rowNumberLength;
        private bool rowIsOpen;
        private bool closed;
        private List<string>? mergedCells;

        /// <summary>Gets the total number of uncompressed bytes written to the worksheet stream so far.</summary>
        public long BytesWritten => output.BytesWritten;

        // Short text is kept in arrays of this length, so that copying it is one fixed-size move.
        private const int PADDED_LENGTH = 16;

        // <c r=" followed by the column letters and padding, built lazily per column.
        private static readonly byte[][] cellPrefixes = new byte[MAX_COLUMNS][];

        internal SheetWriter(XlsxPartWriter output, XlsxSharedStringTable sharedStrings, ExcelInjectionProtection injectionProtection = ExcelInjectionProtection.EscapeWithApostrophe)
        {
            this.output = output;
            this.sharedStrings = sharedStrings;
            this.injectionProtection = injectionProtection;

            output.Write("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"u8);
        }

        /// <summary>Writes row 1 as a header row using shared string cells.</summary>
        /// <param name="headers">Column header names.</param>
        public void WriteHeaderRow(string[] headers)
        {
            StartRow(1);
            for (int col = 0; col < headers.Length; col++)
                WriteCellString(col + 1, headers[col]);
            EndRow();
        }

        /// <summary>Opens a new row element with an optional outline level.</summary>
        /// <param name="rowNumber">The 1-based row number.</param>
        /// <param name="outlineLevel">The outline level (group nesting depth) for this row, 0 to 7. Defaults to 0 (no outlining).</param>
        public void StartRow(int rowNumber, int outlineLevel = 0)
        {
            if (rowNumber < 1 || rowNumber > MAX_ROWS)
            {
                throw new ExcelException(
                    string.Create(CultureInfo.InvariantCulture, $"Row number {rowNumber} is outside the valid Excel worksheet range of 1 to {MAX_ROWS:N0}."));
            }

            if (rowIsOpen)
                EndRow();

            rowNumber.TryFormat(rowNumberText, out rowNumberLength, provider: CultureInfo.InvariantCulture);
            output.Write("<row r=\""u8);
            output.Write(rowNumberText.AsSpan(0, rowNumberLength));
            output.MarkRepeat(0);
            if (outlineLevel > 0)
            {
                output.Write("\" outlineLevel=\""u8);
                output.Write(outlineLevel);
            }
            output.Write("\">"u8);
            rowIsOpen = true;
        }

        /// <summary>Merges a range of cells (e.g., "A1:B2").</summary>
        /// <param name="range">The cell range in A1 notation.</param>
        public void MergeCells(string range)
        {
            ArgumentException.ThrowIfNullOrEmpty(range);
            mergedCells ??= [];
            mergedCells.Add(range);
        }

        /// <summary>Merges a range of cells specified by 1-based start/end columns and rows.</summary>
        /// <param name="startColumn">The 1-based starting column index.</param>
        /// <param name="startRow">The 1-based starting row number.</param>
        /// <param name="endColumn">The 1-based ending column index.</param>
        /// <param name="endRow">The 1-based ending row number.</param>
        public void MergeCells(int startColumn, int startRow, int endColumn, int endRow)
        {
            if (startColumn <= 0 || startRow <= 0 || endColumn <= 0 || endRow <= 0)
                throw new ArgumentException("Column and row numbers must be 1-based and positive.");

            Span<char> startBuf = stackalloc char[15];
            int startLen = FormatCellRef(startBuf, startColumn - 1, startRow);

            Span<char> endBuf = stackalloc char[15];
            int endLen = FormatCellRef(endBuf, endColumn - 1, endRow);

            var range = $"{startBuf[..startLen]}:{endBuf[..endLen]}";
            MergeCells(range);
        }

        /// <summary>Closes the current row element.</summary>
        public void EndRow()
        {
            if (!rowIsOpen)
                return;

            output.Write("</row>"u8);
            rowIsOpen = false;
        }

        /// <summary>Finalises the worksheet XML. Must be called after all rows are written.</summary>
        public void Close()
        {
            if (closed)
                return;

            closed = true;

            if (rowIsOpen)
                EndRow();

            output.Write("</sheetData>"u8);

            if (mergedCells is not null && mergedCells.Count > 0)
            {
                output.Write("<mergeCells count=\""u8);
                output.Write(mergedCells.Count);
                output.Write("\">"u8);

                Span<byte> rangeBytes = stackalloc byte[32];

                foreach (var range in mergedCells)
                {
                    output.Write("<mergeCell ref=\""u8);

                    var len = range.Length;
                    if (len <= rangeBytes.Length)
                    {
                        for (int i = 0; i < len; i++)
                            rangeBytes[i] = (byte)range[i];
                        output.Write(rangeBytes[..len]);
                    }
                    else
                    {
                        var bytes = Encoding.UTF8.GetBytes(range);
                        output.Write(bytes);
                    }

                    output.Write("\"/>"u8);
                }

                output.Write("</mergeCells>"u8);
            }

            output.Write("</worksheet>"u8);
            output.Complete();
        }

        /// <summary>Calls <see cref="Close"/> if not already done and disposes the underlying writer.</summary>
        public void Dispose()
        {
            Close();
            output.Dispose();
        }

        private static void ValidateColumnIndex(int columnIndex)
        {
            if (columnIndex < 1 || columnIndex > MAX_COLUMNS)
            {
                throw new ExcelException(
                    string.Create(CultureInfo.InvariantCulture, $"Column index {columnIndex} is outside the valid Excel worksheet range of 1 to {MAX_COLUMNS:N0}."));
            }
        }

        private static byte[] GetCellPrefix(int columnIndex)
            // Benign race: concurrent threads may both build and store the same value.
            => Volatile.Read(ref cellPrefixes[columnIndex - 1]) ?? BuildCellPrefix(columnIndex);

        private static byte[] BuildCellPrefix(int columnIndex)
        {
            byte[] prefix = new byte[PADDED_LENGTH];
            CellStart.CopyTo(prefix);
            Encoding.ASCII.GetBytes(GetColumnLetter(columnIndex - 1), prefix.AsSpan(CellStart.Length));
            Volatile.Write(ref cellPrefixes[columnIndex - 1], prefix);
            return prefix;
        }
    }
}
