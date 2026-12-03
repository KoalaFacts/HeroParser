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
        var cellWriter = new XlsxJsonCellWriter(sheetWriter);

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
                        cellWriter.WriteCell(i + 1, propVal);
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
                cellWriter.WriteCell(colIndex++, cell);
            }
            sheetWriter.EndRow();
        }
    }
}
