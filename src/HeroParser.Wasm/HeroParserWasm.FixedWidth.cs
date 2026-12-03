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

        ResolvedFixedWidthSpec[] resolved = ResolveFixedWidthSpecs(specs, rejectOverlaps: false, out _, out _);
        bool skipWhitespaceOnly = !HasAnyExplicitReadTrim(resolved);
        var reader = FixedWidth.ReadFromText(text ?? string.Empty, new FixedWidthReadOptions { AllowShortRows = true });
        var list = new List<Dictionary<string, string>>();
        foreach (var row in reader)
        {
            if (skipWhitespaceOnly ? row.RawRecord.IsWhiteSpace() : row.Length == 0) continue;

            var dict = new Dictionary<string, string>(resolved.Length, StringComparer.Ordinal);
            foreach (var spec in resolved)
            {
                dict[spec.Name] = ReadFixedWidthField(row, spec);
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
        _ = ResolveFixedWidthSpecs(specs, rejectOverlaps: true, out ResolvedFixedWidthSpec[] sortedSpecs, out int rowWidth);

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
            WritePositionedFixedWidthRow(sb, sortedSpecs, values, rowBuffer);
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

        _ = ResolveFixedWidthSpecs(specs, rejectOverlaps: true, out ResolvedFixedWidthSpec[] sortedSpecs, out int rowWidth);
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
                WritePositionedFixedWidthRow(sb, sortedSpecs, values, rowBuffer);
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
            WritePositionedFixedWidthRow(sb, sortedSpecs, values, rowBuffer);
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
            WritePositionedFixedWidthRow(sb, sortedSpecs, values, rowBuffer);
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

        ResolvedFixedWidthSpec[] resolved = ResolveFixedWidthSpecs(specs, rejectOverlaps: false, out _, out _);
        bool skipWhitespaceOnly = !HasAnyExplicitReadTrim(resolved);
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
                csvWriter.WriteField(ReadFixedWidthField(row, spec));
            }
            csvWriter.EndRow();
        }

        csvWriter.Flush();
        return sw.ToString();
    }

    private static FieldAlignment ParseAlignment(string? alignment) => alignment?.Trim().ToLowerInvariant() switch
    {
        "right" => FieldAlignment.Right,
        "center" => FieldAlignment.Center,
        "none" => FieldAlignment.None,
        _ => FieldAlignment.Left,
    };

    private static char ParsePadChar(string? padChar)
    {
        if (string.IsNullOrEmpty(padChar))
            return ' ';

        char ch = padChar[0];
        if (ch is '\r' or '\n')
            throw new ArgumentException("Pad character cannot be a line terminator ('\\r' or '\\n').", nameof(padChar));

        return ch;
    }

    private static bool HasAnyExplicitReadTrim(ResolvedFixedWidthSpec[] specs)
    {
        for (int i = 0; i < specs.Length; i++)
        {
            if (specs[i].HasExplicitReadTrim)
                return true;
        }
        return false;
    }

    private static string ReadFixedWidthField(FixedWidthCharSpanRow row, ResolvedFixedWidthSpec spec)
    {
        if (!spec.HasExplicitReadTrim)
            return row.GetRawField(spec.Start, spec.Length).CharSpan.Trim().ToString();

        return row.GetField(spec.Start, spec.Length, spec.PadChar, spec.ReadAlignment).ToString();
    }

    private readonly record struct ResolvedFixedWidthSpec(
        string Name,
        int Start,
        int Length,
        FieldAlignment WriteAlignment,
        FieldAlignment ReadAlignment,
        char PadChar,
        bool HasExplicitReadTrim);

    private static ResolvedFixedWidthSpec[] ResolveFixedWidthSpecs(
        List<WasmColumnSpec> specs,
        bool rejectOverlaps,
        out ResolvedFixedWidthSpec[] sortedSpecs,
        out int rowWidth)
    {
        var resolved = new ResolvedFixedWidthSpec[specs.Count];
        int cursor = 0;

        for (int i = 0; i < specs.Count; i++)
        {
            WasmColumnSpec spec = specs[i];
            if (spec.Length <= 0)
                throw new ArgumentOutOfRangeException(nameof(specs), spec.Length, "Column length must be positive.");
            if (spec.Start is < 0)
                throw new ArgumentOutOfRangeException(nameof(specs), spec.Start, "Column start offset cannot be negative.");

            int start = spec.Start ?? cursor;
            if ((long)start + spec.Length > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(specs), start, "Column end offset exceeds maximum row length.");

            cursor = start + spec.Length;
            bool hasExplicitReadTrim = !string.IsNullOrWhiteSpace(spec.Alignment) || !string.IsNullOrEmpty(spec.PadChar);
            FieldAlignment alignment = ParseAlignment(spec.Alignment);
            resolved[i] = new ResolvedFixedWidthSpec(
                spec.Name ?? string.Empty,
                start,
                spec.Length,
                alignment,
                alignment,
                ParsePadChar(spec.PadChar),
                hasExplicitReadTrim);
        }

        sortedSpecs = [.. resolved];
        Array.Sort(sortedSpecs, static (a, b) => a.Start.CompareTo(b.Start));

        if (rejectOverlaps)
        {
            for (int i = 1; i < sortedSpecs.Length; i++)
            {
                ResolvedFixedWidthSpec prev = sortedSpecs[i - 1];
                ResolvedFixedWidthSpec curr = sortedSpecs[i];
                if (curr.Start < prev.Start + prev.Length)
                {
                    throw new ArgumentException(
                        $"Column '{curr.Name}' (start {curr.Start}, length {curr.Length}) overlaps with column '{prev.Name}' (start {prev.Start}, length {prev.Length}).",
                        nameof(specs));
                }
            }
        }

        rowWidth = 0;
        foreach (var col in sortedSpecs)
        {
            int end = col.Start + col.Length;
            if (end > rowWidth)
                rowWidth = end;
        }

        return resolved;
    }

    private static void WritePositionedFixedWidthRow(
        StringBuilder sb,
        ResolvedFixedWidthSpec[] sortedSpecs,
        ReadOnlySpan<string> values,
        char[] rowBuffer)
    {
        Array.Fill(rowBuffer, ' ');
        for (int i = 0; i < sortedSpecs.Length; i++)
        {
            ResolvedFixedWidthSpec col = sortedSpecs[i];
            string value = values[i];
            ReadOnlySpan<char> valueSpan = value.Length > col.Length
                ? value.AsSpan(0, col.Length)
                : value.AsSpan();
            Span<char> target = rowBuffer.AsSpan(col.Start, col.Length);
            target.Fill(col.PadChar);

            int offset = col.WriteAlignment switch
            {
                FieldAlignment.Right => col.Length - valueSpan.Length,
                FieldAlignment.Center => (col.Length - valueSpan.Length) / 2,
                _ => 0
            };
            valueSpan.CopyTo(target[offset..]);
        }

        sb.Append(rowBuffer);
        sb.Append("\r\n");
    }
}
