using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeroParser;
using HeroParser.AI;
using HeroParser.Conversion;
using HeroParser.Excels.Xlsx;
using HeroParser.FixedWidths;
using HeroParser.Htbs;
using HeroParser.Htbs.Reading;
using HeroParser.Htbs.Records;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Validation;
using HeroParser.SeparatedValues.Writing;

namespace HeroParser.Wasm;

public partial class HeroParserWasm
{
    /// <summary>
    /// Parses Excel (.xlsx) workbook bytes and returns the specified sheet data as a JSON string.
    /// </summary>
    /// <param name="excelBytes">The raw binary bytes of the Excel workbook.</param>
    /// <param name="sheetName">The name of the sheet to parse, or empty for the first sheet.</param>
    /// <param name="hasHeader">A value indicating whether the sheet has a header row.</param>
    /// <returns>A JSON string representing the parsed rows.</returns>
    [JSExport]
    public static string ParseExcelToJson(byte[] excelBytes, string sheetName, bool hasHeader)
    {
        using var stream = new MemoryStream(excelBytes);
        var builder = Excel.Read();
        if (!string.IsNullOrWhiteSpace(sheetName))
        {
            builder = builder.FromSheet(sheetName);
        }
        // The row-level reader skips the header row unless told otherwise; this method needs it
        // returned as the first row so it can key the records (hasHeader) or keep it as data.
        var rows = builder.WithoutHeader().FromStream(stream);

        if (hasHeader)
        {
            var list = new List<Dictionary<string, string>>();
            string[]? headers = null;
            foreach (var row in rows)
            {
                if (headers == null)
                {
                    headers = row;
                    continue;
                }

                var dict = new Dictionary<string, string>();
                for (int i = 0; i < Math.Min(row.Length, headers.Length); i++)
                {
                    dict[headers[i]] = row[i];
                }
                list.Add(dict);
            }
            return JsonSerializer.Serialize(list, WasmJsonContext.Default.ListDictionaryStringString);
        }
        else
        {
            return JsonSerializer.Serialize(rows, WasmJsonContext.Default.ListStringArray);
        }
    }

    /// <summary>
    /// Reads the worksheet names from an Excel (.xlsx) workbook in workbook order.
    /// </summary>
    /// <param name="excelBytes">The raw binary bytes of the Excel workbook.</param>
    /// <returns>A JSON array string of worksheet names.</returns>
    [JSExport]
    public static string GetExcelSheetNames(byte[] excelBytes)
    {
        if (excelBytes == null || excelBytes.Length == 0)
        {
            return "[]";
        }

        using var stream = new MemoryStream(excelBytes, writable: false);
        IReadOnlyList<string> names = Excel.GetSheetNames(stream);
        return JsonSerializer.Serialize([.. names], WasmJsonContext.Default.ListString);
    }

    /// <summary>
    /// Serializes a list of records (supporting strings, numbers, booleans, and nulls) to Excel (.xlsx) workbook bytes.
    /// </summary>
    /// <param name="recordsJson">JSON-serialized array of record objects or cell arrays.</param>
    /// <param name="sheetName">The name of the worksheet to write (defaulting to "Sheet1").</param>
    /// <param name="hasHeader">A value indicating whether to write a header row.</param>
    /// <returns>The binary bytes of the generated .xlsx workbook.</returns>
    [JSExport]
    public static byte[] WriteExcel(string recordsJson, string sheetName, bool hasHeader)
    {
        if (string.IsNullOrWhiteSpace(recordsJson)) return [];
        using JsonDocument doc = JsonDocument.Parse(recordsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(sheetName)) sheetName = "Sheet1";

        using var memoryStream = new MemoryStream();
        using (var xlsxWriter = new XlsxWriter(memoryStream, leaveOpen: true))
        {
            using var sheetWriter = xlsxWriter.StartSheet(sheetName);
            WriteSheetFromJsonArray(sheetWriter, doc.RootElement, hasHeader);
            sheetWriter.Close();
        }

        return memoryStream.ToArray();
    }

    /// <summary>
    /// Serializes multiple named sheets to a single Excel (.xlsx) workbook.
    /// </summary>
    /// <param name="sheetsJson">JSON array of <c>{ name: string, records: any[] }</c> sheet definitions.</param>
    /// <param name="hasHeader">Whether each object-based sheet emits a header row.</param>
    /// <returns>The binary bytes of the generated multi-sheet .xlsx workbook.</returns>
    [JSExport]
    public static byte[] WriteExcelMultiSheet(string sheetsJson, bool hasHeader)
    {
        if (string.IsNullOrWhiteSpace(sheetsJson)) return [];
        using JsonDocument doc = JsonDocument.Parse(sheetsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return [];
        }

        var usedSheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement sheetEl in doc.RootElement.EnumerateArray())
        {
            if (sheetEl.ValueKind != JsonValueKind.Object) continue;
            if (!sheetEl.TryGetProperty("records", out JsonElement recordsEl) || recordsEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            if (sheetEl.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
            {
                string? explicitName = nameEl.GetString();
                if (!string.IsNullOrWhiteSpace(explicitName))
                    usedSheetNames.Add(explicitName);
            }
        }

        using var memoryStream = new MemoryStream();
        int writtenSheets = 0;
        using (var xlsxWriter = new XlsxWriter(memoryStream, leaveOpen: true))
        {
            int fallbackIndex = 1;
            foreach (JsonElement sheetEl in doc.RootElement.EnumerateArray())
            {
                if (sheetEl.ValueKind != JsonValueKind.Object) continue;

                if (!sheetEl.TryGetProperty("records", out JsonElement recordsEl) || recordsEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                string sheetName = sheetEl.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? (nameEl.GetString() ?? string.Empty)
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(sheetName))
                {
                    do
                    {
                        sheetName = $"Sheet{fallbackIndex}";
                        fallbackIndex++;
                    }
                    while (!usedSheetNames.Add(sheetName));
                }

                using var sheetWriter = xlsxWriter.StartSheet(sheetName);
                WriteSheetFromJsonArray(sheetWriter, recordsEl, hasHeader);
                sheetWriter.Close();
                writtenSheets++;
            }
        }

        return writtenSheets > 0 ? memoryStream.ToArray() : [];
    }

    private static void WriteSheetFromJsonArray(XlsxWriter.SheetWriter sheetWriter, JsonElement rowsArray, bool hasHeader)
    {
        if (rowsArray.GetArrayLength() == 0)
        {
            return;
        }

        bool isObjectRows = ValidateUniformRowShape(rowsArray);
        if (isObjectRows)
        {
            List<string> headers = CollectRecordHeaders(rowsArray);
            if (headers.Count == 0)
            {
                throw new ArgumentException("Object record rows must contain at least one property.");
            }

            if (hasHeader)
            {
                sheetWriter.WriteHeaderRow([.. headers]);
            }

            int rowIndex = hasHeader ? 2 : 1;
            foreach (JsonElement item in rowsArray.EnumerateArray())
            {
                sheetWriter.StartRow(rowIndex++);
                for (int i = 0; i < headers.Count; i++)
                {
                    if (item.TryGetProperty(headers[i], out JsonElement propVal))
                    {
                        WriteExcelCellFromJson(sheetWriter, i + 1, propVal);
                    }
                    else
                    {
                        sheetWriter.WriteCellEmpty(i + 1);
                    }
                }
                sheetWriter.EndRow();
            }
            return;
        }

        int arrayRowIndex = 1;
        foreach (JsonElement row in rowsArray.EnumerateArray())
        {
            sheetWriter.StartRow(arrayRowIndex++);
            int colIndex = 1;
            foreach (JsonElement cell in row.EnumerateArray())
            {
                WriteExcelCellFromJson(sheetWriter, colIndex++, cell);
            }
            sheetWriter.EndRow();
        }
    }

    private static void WriteExcelCellFromJson(XlsxWriter.SheetWriter sheetWriter, int columnIndex, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when TryGetLosslessExcelNumber(value, out double num):
                sheetWriter.WriteCellNumber(columnIndex, num);
                break;
            case JsonValueKind.True:
                sheetWriter.WriteCellBoolean(columnIndex, true);
                break;
            case JsonValueKind.False:
                sheetWriter.WriteCellBoolean(columnIndex, false);
                break;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                sheetWriter.WriteCellEmpty(columnIndex);
                break;
            case JsonValueKind.String:
                sheetWriter.WriteCellString(columnIndex, value.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Object:
            case JsonValueKind.Array:
            case JsonValueKind.Number:
            default:
                sheetWriter.WriteCellString(columnIndex, value.GetRawText());
                break;
        }
    }

    private static bool TryGetLosslessExcelNumber(JsonElement value, out double number)
    {
        const long MAX_EXCEL_EXACT_INTEGER = 999_999_999_999_999L;
        const double MIN_NORMAL_DOUBLE = 2.2250738585072014e-308;

        string raw = value.GetRawText();
        if (!raw.AsSpan().ContainsAny('.', 'e', 'E'))
        {
            if (!(raw.Length >= 2 && raw[0] == '-' && raw[1] == '0') &&
                value.TryGetInt64(out long intVal) &&
                intVal is >= -MAX_EXCEL_EXACT_INTEGER and <= MAX_EXCEL_EXACT_INTEGER)
            {
                number = intVal;
                return true;
            }

            number = 0;
            return false;
        }

        if (!value.TryGetDouble(out double d) || !double.IsFinite(d))
        {
            number = 0;
            return false;
        }

        if (d != 0d && Math.Abs(d) < MIN_NORMAL_DOUBLE)
        {
            number = 0;
            return false;
        }

        Span<char> formatted = stackalloc char[64];
        if (!d.TryFormat(formatted, out int written, provider: CultureInfo.InvariantCulture))
        {
            number = 0;
            return false;
        }

        Span<char> rawSig = stackalloc char[15];
        Span<char> fmtSig = stackalloc char[15];
        if (!TryCanonicalizeDecimalNumber(raw.AsSpan(), rawSig, out int rawSigLen, out long rawExp10, out bool rawIsZero, out bool rawIsNeg) ||
            !TryCanonicalizeDecimalNumber(formatted[..written], fmtSig, out int fmtSigLen, out long fmtExp10, out bool fmtIsZero, out bool fmtIsNeg))
        {
            number = 0;
            return false;
        }

        if (rawIsZero != fmtIsZero || rawIsNeg != fmtIsNeg)
        {
            number = 0;
            return false;
        }

        if (!rawIsZero && (rawExp10 != fmtExp10 || !rawSig[..rawSigLen].SequenceEqual(fmtSig[..fmtSigLen])))
        {
            number = 0;
            return false;
        }

        number = d;
        return true;
    }

    private static bool TryCanonicalizeDecimalNumber(
        ReadOnlySpan<char> text,
        Span<char> sigDigits,
        out int sigLen,
        out long exp10,
        out bool isZero,
        out bool isNegative)
    {
        sigLen = 0;
        exp10 = 0;
        isZero = false;
        isNegative = false;

        if (text.IsEmpty)
            return false;

        int i = 0;
        if (text[i] == '-')
        {
            isNegative = true;
            i++;
        }
        else if (text[i] == '+')
        {
            i++;
        }

        bool seenDot = false;
        bool anyDigit = false;
        int firstNonZeroIdx = -1;
        int digitsBeforeDot = 0;
        int totalDigits = 0;
        int pendingZeros = 0;

        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c is 'e' or 'E')
            {
                i++;
                break;
            }

            if (c == '.')
            {
                if (seenDot)
                    return false;
                seenDot = true;
                continue;
            }

            if (c < '0' || c > '9')
                return false;

            anyDigit = true;
            if (!seenDot)
                digitsBeforeDot++;

            if (firstNonZeroIdx < 0)
            {
                if (c != '0')
                {
                    if (sigDigits.Length == 0)
                        return false;
                    firstNonZeroIdx = totalDigits;
                    sigDigits[0] = c;
                    sigLen = 1;
                }
            }
            else if (c == '0')
            {
                pendingZeros++;
            }
            else
            {
                if (sigLen + pendingZeros + 1 > sigDigits.Length)
                    return false;
                for (int z = 0; z < pendingZeros; z++)
                    sigDigits[sigLen++] = '0';
                pendingZeros = 0;
                sigDigits[sigLen++] = c;
            }

            totalDigits++;
        }

        if (!anyDigit)
            return false;

        long explicitExp = 0;
        if (i < text.Length)
        {
            if (!long.TryParse(text[i..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out explicitExp))
                return false;
        }
        else if (text[^1] is 'e' or 'E')
        {
            return false;
        }

        if (firstNonZeroIdx < 0)
        {
            isZero = true;
            sigLen = 0;
            exp10 = 0;
            return true;
        }

        long baseExp = (long)digitsBeforeDot - 1 - firstNonZeroIdx;
        try
        {
            exp10 = checked(baseExp + explicitExp);
        }
        catch (OverflowException)
        {
            return false;
        }

        return true;
    }
}
