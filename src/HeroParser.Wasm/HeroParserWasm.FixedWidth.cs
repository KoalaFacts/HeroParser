using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using System.Text.Json;
using HeroParser.FixedWidths;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Writing;

namespace HeroParser.Wasm;

public partial class HeroParserWasm
{
    /// <summary>
    /// Parses fixed-width text data using the specified column specifications and returns a JSON string.
    /// </summary>
    /// <param name="text">The raw fixed-width text content.</param>
    /// <param name="specsJson">JSON-serialized list of WasmColumnSpec ranges.</param>
    /// <returns>A JSON string representing the parsed records list.</returns>
    [JSExport]
    public static string ParseFixedWidthToJson(string text, string specsJson)
    {
        if (string.IsNullOrWhiteSpace(specsJson)) return "[]";
        var specs = JsonSerializer.Deserialize(specsJson, WasmJsonContext.Default.ListWasmColumnSpec);
        if (specs == null || specs.Count == 0) return "[]";

        ResolvedFixedWidthSpec[] resolved = WasmFixedWidthSpecResolver.Resolve(specs, rejectOverlaps: false, out _, out _);
        bool skipWhitespaceOnly = !WasmFixedWidthSpecResolver.HasAnyExplicitReadTrim(resolved);
        var reader = FixedWidth.ReadFromText(text ?? string.Empty, new FixedWidthReadOptions { AllowShortRows = true });
        var list = new List<Dictionary<string, string>>();
        foreach (var row in reader)
        {
            if (skipWhitespaceOnly ? row.RawRecord.IsWhiteSpace() : row.Length == 0) continue;

            var dict = new Dictionary<string, string>(resolved.Length, StringComparer.Ordinal);
            foreach (var spec in resolved)
            {
                dict[spec.Name] = WasmFixedWidthSpecResolver.ReadField(row, spec);
            }
            list.Add(dict);
        }
        return JsonSerializer.Serialize(list, WasmJsonContext.Default.ListDictionaryStringString);
    }

    /// <summary>
    /// Serializes a list of records to a fixed-width formatted string using the column specifications.
    /// </summary>
    /// <param name="recordsJson">JSON-serialized array of record objects.</param>
    /// <param name="specsJson">JSON-serialized list of WasmColumnSpec ranges.</param>
    /// <returns>The fixed-width content as a string.</returns>
    [JSExport]
    public static string WriteFixedWidth(string recordsJson, string specsJson)
    {
        if (string.IsNullOrWhiteSpace(recordsJson) || string.IsNullOrWhiteSpace(specsJson)) return string.Empty;
        using JsonDocument doc = JsonDocument.Parse(recordsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var specs = JsonSerializer.Deserialize(specsJson, WasmJsonContext.Default.ListWasmColumnSpec);
        if (specs == null || specs.Count == 0) return string.Empty;

        ValidateUniformRowShape(doc.RootElement, requireObjects: true);
        _ = WasmFixedWidthSpecResolver.Resolve(specs, rejectOverlaps: true, out ResolvedFixedWidthSpec[] sortedSpecs, out int rowWidth);

        var sb = new StringBuilder();
        char[] rowBuffer = new char[rowWidth];
        string[] values = new string[sortedSpecs.Length];

        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            for (int i = 0; i < sortedSpecs.Length; i++)
            {
                values[i] = item.TryGetProperty(sortedSpecs[i].Name, out JsonElement propVal)
                    ? JsonElementToString(propVal)
                    : string.Empty;
            }
            WasmFixedWidthSpecResolver.WritePositionedRow(sb, sortedSpecs, values, rowBuffer);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Converts CSV text directly to fixed-width format using the supplied column specifications.
    /// </summary>
    /// <param name="csvText">The CSV input text (header row mapped by column name).</param>
    /// <param name="specsJson">JSON-serialized list of WasmColumnSpec definitions.</param>
    /// <param name="delimiter">Optional CSV delimiter (defaults to comma when null or empty).</param>
    /// <param name="includeHeader">Whether to emit a fixed-width header row.</param>
    /// <returns>The fixed-width formatted text.</returns>
    [JSExport]
    public static string ConvertCsvToFixedWidth(string csvText, string specsJson, string? delimiter, bool includeHeader)
    {
        if (string.IsNullOrWhiteSpace(csvText) || string.IsNullOrWhiteSpace(specsJson)) return string.Empty;
        var specs = JsonSerializer.Deserialize(specsJson, WasmJsonContext.Default.ListWasmColumnSpec);
        if (specs == null || specs.Count == 0) return string.Empty;

        _ = WasmFixedWidthSpecResolver.Resolve(specs, rejectOverlaps: true, out ResolvedFixedWidthSpec[] sortedSpecs, out int rowWidth);
        char delim = string.IsNullOrEmpty(delimiter) ? ',' : delimiter[0];
        using var reader = Csv.ReadFromText(csvText, new CsvReadOptions { Delimiter = delim });
        var sb = new StringBuilder();
        char[] rowBuffer = new char[rowWidth];
        string[] values = new string[sortedSpecs.Length];

        if (!reader.MoveNext())
        {
            if (includeHeader)
            {
                for (int i = 0; i < sortedSpecs.Length; i++)
                    values[i] = sortedSpecs[i].Name;
                WasmFixedWidthSpecResolver.WritePositionedRow(sb, sortedSpecs, values, rowBuffer);
                return sb.ToString();
            }
            return string.Empty;
        }

        var headerRow = reader.Current;
        var headerNames = new string[headerRow.ColumnCount];
        for (int i = 0; i < headerRow.ColumnCount; i++)
            headerNames[i] = headerRow[i].UnquoteToString().Trim();

        var columnMap = new int[sortedSpecs.Length];
        for (int i = 0; i < sortedSpecs.Length; i++)
        {
            string targetName = sortedSpecs[i].Name.Trim();
            columnMap[i] = Array.FindIndex(headerNames, h => string.Equals(h, targetName, StringComparison.OrdinalIgnoreCase));
        }

        if (includeHeader)
        {
            for (int i = 0; i < sortedSpecs.Length; i++)
                values[i] = sortedSpecs[i].Name;
            WasmFixedWidthSpecResolver.WritePositionedRow(sb, sortedSpecs, values, rowBuffer);
        }

        bool hasData = false;
        while (reader.MoveNext())
        {
            hasData = true;
            var row = reader.Current;
            for (int i = 0; i < sortedSpecs.Length; i++)
            {
                int csvIndex = columnMap[i];
                values[i] = (csvIndex >= 0 && csvIndex < row.ColumnCount)
                    ? row[csvIndex].UnquoteToString()
                    : string.Empty;
            }
            WasmFixedWidthSpecResolver.WritePositionedRow(sb, sortedSpecs, values, rowBuffer);
        }

        return (hasData || includeHeader) ? sb.ToString() : string.Empty;
    }

    /// <summary>
    /// Converts fixed-width text directly to CSV format using the supplied column specifications.
    /// </summary>
    /// <param name="fixedWidthText">The fixed-width input text.</param>
    /// <param name="specsJson">JSON-serialized list of WasmColumnSpec definitions.</param>
    /// <param name="delimiter">Optional CSV delimiter (defaults to comma when null or empty).</param>
    /// <param name="includeHeader">Whether to emit a CSV header row.</param>
    /// <returns>The CSV formatted text.</returns>
    [JSExport]
    public static string ConvertFixedWidthToCsv(string fixedWidthText, string specsJson, string? delimiter, bool includeHeader)
    {
        if (string.IsNullOrEmpty(fixedWidthText) || string.IsNullOrWhiteSpace(specsJson)) return string.Empty;
        var specs = JsonSerializer.Deserialize(specsJson, WasmJsonContext.Default.ListWasmColumnSpec);
        if (specs == null || specs.Count == 0) return string.Empty;

        ResolvedFixedWidthSpec[] resolved = WasmFixedWidthSpecResolver.Resolve(specs, rejectOverlaps: false, out _, out _);
        bool skipWhitespaceOnly = !WasmFixedWidthSpecResolver.HasAnyExplicitReadTrim(resolved);
        if (skipWhitespaceOnly && string.IsNullOrWhiteSpace(fixedWidthText)) return string.Empty;

        char delim = string.IsNullOrEmpty(delimiter) ? ',' : delimiter[0];
        using var sw = new StringWriter();
        using var csvWriter = new CsvStreamWriter(sw, new CsvWriteOptions
        {
            Delimiter = delim,
            NewLine = "\r\n",
            QuoteStyle = QuoteStyle.WhenNeeded,
            InjectionProtection = CsvInjectionProtection.EscapeWithQuote
        }, leaveOpen: true);

        if (includeHeader)
        {
            foreach (var spec in resolved)
                csvWriter.WriteField(spec.Name);
            csvWriter.EndRow();
        }

        var reader = FixedWidth.ReadFromText(fixedWidthText, new FixedWidthReadOptions { AllowShortRows = true });
        foreach (var row in reader)
        {
            if (skipWhitespaceOnly ? row.RawRecord.IsWhiteSpace() : row.Length == 0)
                continue;

            foreach (var spec in resolved)
            {
                csvWriter.WriteField(WasmFixedWidthSpecResolver.ReadField(row, spec));
            }
            csvWriter.EndRow();
        }

        csvWriter.Flush();
        return sw.ToString();
    }
}
