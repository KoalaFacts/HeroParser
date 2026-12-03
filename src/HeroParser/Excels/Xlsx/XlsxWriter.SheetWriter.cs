using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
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
        // Pre-encoded XML fragments as UTF-8 byte literals
        private static readonly byte[] xmlHeader = "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"u8.ToArray();
        private static readonly byte[] xmlFooterSheetDataClose = "</sheetData>"u8.ToArray();
        private static readonly byte[] xmlFooterWorksheetClose = "</worksheet>"u8.ToArray();
        private static readonly byte[] rowOpen = "<row r=\""u8.ToArray();
        private static readonly byte[] rowClose = "</row>"u8.ToArray();
        private static readonly byte[] cellStringOpen = "<c r=\""u8.ToArray();
        private static readonly byte[] cellStringTypeAttr = "\" t=\"s\"><v>"u8.ToArray();
        private static readonly byte[] cellInlineStringTypeAttr = "\" t=\"inlineStr\"><is><t"u8.ToArray();
        private static readonly byte[] inlinePreserveAttr = " xml:space=\"preserve\">"u8.ToArray();
        private static readonly byte[] cellInlineStringClose = "</t></is></c>"u8.ToArray();
        private static readonly byte[] xmlAmp = "&amp;"u8.ToArray();
        private static readonly byte[] xmlLt = "&lt;"u8.ToArray();
        private static readonly byte[] xmlGt = "&gt;"u8.ToArray();
        private static readonly byte[] xmlCr = "&#xD;"u8.ToArray();
        private static readonly byte[] cellNumOpen = "\" ><v>"u8.ToArray(); // no t attr for numeric
        private static readonly byte[] cellBoolOpen = "\" t=\"b\"><v>"u8.ToArray();
        private static readonly byte[] cellDateOpen = "\" s=\"1\"><v>"u8.ToArray();
        private static readonly byte[] cellValueClose = "</v></c>"u8.ToArray();
        private static readonly byte[] cellEmptyClose = "\" />"u8.ToArray();
        private static readonly byte[] quoteClose = "\">"u8.ToArray();

        private const int BUFFER_SIZE = 65536; // 64 KB output buffer
        internal const int MAX_ROWS = 1_048_576;
        internal const int MAX_COLUMNS = 16_384;
        internal const int MAX_CELL_TEXT_LENGTH = 32_767;

        private readonly Stream stream;
        private readonly XlsxSharedStringTable sharedStrings;
        private readonly ExcelInjectionProtection injectionProtection;
        private readonly byte[] buffer;
        private int bufferPos;
        private long totalBytesWritten;
        private bool rowIsOpen;
        private bool closed;
        private int currentRowNumber;
        private List<string>? mergedCells;

        /// <summary>Gets the total number of uncompressed bytes written to the worksheet stream so far.</summary>
        public long BytesWritten => totalBytesWritten + bufferPos;

        // Pre-formatted column letter bytes (cached per column, lazily built)
        private static readonly byte[][] columnLetterBytes = new byte[16384][];

        internal SheetWriter(Stream stream, XlsxSharedStringTable sharedStrings, ExcelInjectionProtection injectionProtection = ExcelInjectionProtection.EscapeWithApostrophe)
        {
            this.stream = stream;
            this.sharedStrings = sharedStrings;
            this.injectionProtection = injectionProtection;
            buffer = ArrayPool<byte>.Shared.Rent(BUFFER_SIZE);
            bufferPos = 0;

            WriteRaw(xmlHeader);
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

            currentRowNumber = rowNumber;
            WriteRaw(rowOpen);                     // <row r="
            WriteInt(rowNumber);                   // 123
            if (outlineLevel > 0)
            {
                WriteRaw(" outlineLevel=\""u8);
                WriteInt(outlineLevel);
                WriteRaw("\""u8);
            }
            WriteRaw(quoteClose);                  // ">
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

            WriteRaw(rowClose);                    // </row>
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

            WriteRaw(xmlFooterSheetDataClose);

            if (mergedCells is not null && mergedCells.Count > 0)
            {
                WriteRaw("<mergeCells count=\""u8);
                WriteInt(mergedCells.Count);
                WriteRaw("\">"u8);

                Span<byte> rangeBytes = stackalloc byte[32];

                foreach (var range in mergedCells)
                {
                    WriteRaw("<mergeCell ref=\""u8);

                    var len = range.Length;
                    if (len <= rangeBytes.Length)
                    {
                        for (int i = 0; i < len; i++)
                            rangeBytes[i] = (byte)range[i];
                        WriteRaw(rangeBytes[..len]);
                    }
                    else
                    {
                        var bytes = Encoding.UTF8.GetBytes(range);
                        WriteRaw(bytes);
                    }

                    WriteRaw("\"/>"u8);
                }

                WriteRaw("</mergeCells>"u8);
            }

            WriteRaw(xmlFooterWorksheetClose);
            Flush();
        }

        /// <summary>Calls <see cref="Close"/> if not already done and disposes the underlying writer.</summary>
        public void Dispose()
        {
            Close();
            ArrayPool<byte>.Shared.Return(buffer);
            stream.Dispose();
        }

        // --- zero-alloc formatting helpers ---

        private void WriteRaw(ReadOnlySpan<byte> data)
        {
            if (bufferPos + data.Length > buffer.Length)
                Flush();

            // Handle data larger than buffer (unlikely but safe)
            if (data.Length > buffer.Length)
            {
                stream.Write(data);
                totalBytesWritten += data.Length;
                return;
            }

            data.CopyTo(buffer.AsSpan(bufferPos));
            bufferPos += data.Length;
        }

        private void WriteInt(int value)
        {
            EnsureSpace(11); // max int digits + sign
            value.TryFormat(buffer.AsSpan(bufferPos), out int written);
            bufferPos += written;
        }

        private void WriteDouble(double value)
        {
            EnsureSpace(32);
            value.TryFormat(buffer.AsSpan(bufferPos), out int written, provider: System.Globalization.CultureInfo.InvariantCulture);
            bufferPos += written;
        }

        private static void ValidateColumnIndex(int columnIndex)
        {
            if (columnIndex < 1 || columnIndex > MAX_COLUMNS)
            {
                throw new ExcelException(
                    string.Create(CultureInfo.InvariantCulture, $"Column index {columnIndex} is outside the valid Excel worksheet range of 1 to {MAX_COLUMNS:N0}."));
            }
        }

        private void WriteCellRef(int columnIndex)
        {
            ValidateColumnIndex(columnIndex);

            // Column letter bytes (cached)
            int col0 = columnIndex - 1;
            var colBytes = GetColumnLetterBytes(col0);
            EnsureSpace(colBytes.Length + 7); // col letters + max row digits
            colBytes.AsSpan().CopyTo(buffer.AsSpan(bufferPos));
            bufferPos += colBytes.Length;

            // Row number (direct format into buffer)
            currentRowNumber.TryFormat(buffer.AsSpan(bufferPos), out int written);
            bufferPos += written;
        }

        private static byte[] GetColumnLetterBytes(int columnIndex)
        {
            if ((uint)columnIndex < (uint)columnLetterBytes.Length)
            {
                // Benign race: concurrent threads may both compute and write the same value.
                var cached = Volatile.Read(ref columnLetterBytes[columnIndex]);
                if (cached is not null)
                    return cached;
                var value = Encoding.UTF8.GetBytes(GetColumnLetter(columnIndex));
                Volatile.Write(ref columnLetterBytes[columnIndex], value);
                return value;
            }

            return Encoding.UTF8.GetBytes(GetColumnLetter(columnIndex));
        }

        private void EnsureSpace(int needed)
        {
            if (bufferPos + needed > buffer.Length)
                Flush();
        }

        private void Flush()
        {
            if (bufferPos > 0)
            {
                stream.Write(buffer, 0, bufferPos);
                totalBytesWritten += bufferPos;
                bufferPos = 0;
            }
        }
    }
}
