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
    /// Parses JSONL (JSON Lines) text into a JSON array string.
    /// </summary>
    /// <param name="jsonlText">The JSONL text (one JSON object or value per line).</param>
    /// <returns>A JSON array string containing the parsed elements.</returns>
    [JSExport]
    public static string ParseJsonlToJson(string jsonlText)
    {
        if (string.IsNullOrWhiteSpace(jsonlText))
        {
            return "[]";
        }

        var list = new List<JsonElement>();
        foreach (JsonElement element in Jsonl.DeserializeRecords(jsonlText, WasmJsonContext.Default.JsonElement))
        {
            list.Add(element.Clone());
        }

        return JsonSerializer.Serialize(list, WasmJsonContext.Default.ListJsonElement);
    }

    /// <summary>
    /// Parses JSONL (JSON Lines) text directly into a formatted JSON array string, preserving exact numeric lexemes.
    /// </summary>
    /// <param name="jsonlText">The JSONL text (one JSON object or value per line).</param>
    /// <param name="indented">Whether to pretty-print the JSON array with indentation.</param>
    /// <returns>A formatted JSON array string containing the parsed elements.</returns>
    [JSExport]
    public static string ParseJsonlToFormattedJson(string jsonlText, bool indented)
    {
        if (string.IsNullOrWhiteSpace(jsonlText))
        {
            return "[]";
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartArray();
            foreach (JsonElement element in Jsonl.DeserializeRecords(jsonlText, WasmJsonContext.Default.JsonElement))
            {
                element.WriteTo(writer);
            }
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>
    /// Serializes a JSON array of records into JSONL (one compact JSON object per line).
    /// </summary>
    /// <param name="recordsJson">JSON array string containing objects or values.</param>
    /// <returns>JSONL-formatted text.</returns>
    [JSExport]
    public static string WriteJsonl(string recordsJson)
    {
        if (string.IsNullOrWhiteSpace(recordsJson))
        {
            return string.Empty;
        }

        using JsonDocument doc = JsonDocument.Parse(recordsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var list = new List<JsonElement>(doc.RootElement.GetArrayLength());
        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            list.Add(item);
        }

        return Jsonl.WriteToText(list, WasmJsonContext.Default.JsonElement);
    }

    /// <summary>
    /// Losslessly parses JSONL lines or a JSON array of records and serializes them into canonical compact JSONL text
    /// without converting large numbers through JavaScript floating-point numbers.
    /// </summary>
    /// <param name="input">Raw JSONL text or a JSON array string.</param>
    /// <param name="inputFormat">
    /// Explicit input format selector: <c>"jsonl"</c> (default when null or whitespace) parses line-by-line JSONL,
    /// whereas <c>"json-array"</c> parses a single top-level JSON array and writes each element on its own line.
    /// </param>
    /// <returns>Canonical JSONL-formatted text.</returns>
    [JSExport]
    public static string RewriteJsonl(string input, string? inputFormat)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        string format = string.IsNullOrWhiteSpace(inputFormat) ? "jsonl" : inputFormat.Trim();
        if (format.Equals("json-array", StringComparison.OrdinalIgnoreCase))
        {
            using JsonDocument doc = JsonDocument.Parse(input);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("Expected a JSON array when inputFormat is 'json-array'.", nameof(input));
            }

            if (doc.RootElement.GetArrayLength() == 0)
            {
                return string.Empty;
            }

            var arrayItems = new List<JsonElement>(doc.RootElement.GetArrayLength());
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                arrayItems.Add(item);
            }

            return Jsonl.WriteToText(arrayItems, WasmJsonContext.Default.JsonElement);
        }

        if (!format.Equals("jsonl", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported JSONL input format '{inputFormat}'. Expected 'jsonl' or 'json-array'.", nameof(inputFormat));
        }

        var list = new List<JsonElement>();
        foreach (JsonElement element in Jsonl.DeserializeRecords(input, WasmJsonContext.Default.JsonElement))
        {
            list.Add(element.Clone());
        }

        return list.Count == 0
            ? string.Empty
            : Jsonl.WriteToText(list, WasmJsonContext.Default.JsonElement);
    }

    /// <summary>
    /// Converts JSONL text into CSV by inferring columns across the leading records.
    /// </summary>
    /// <param name="jsonlText">Raw JSONL text to convert.</param>
    /// <param name="delimiter">Optional CSV delimiter (defaults to comma when null or empty).</param>
    /// <returns>The CSV formatted text.</returns>
    [JSExport]
    public static string ConvertJsonlToCsv(string jsonlText, string? delimiter)
    {
        if (string.IsNullOrWhiteSpace(jsonlText))
        {
            return string.Empty;
        }

        char delim = string.IsNullOrEmpty(delimiter) ? ',' : delimiter[0];
        return JsonlToCsvConverter.Convert(jsonlText, new JsonlToCsvOptions { Delimiter = delim });
    }

    /// <summary>
    /// Encodes CSV text into the compact HeroParser Tabular Binary (HTB) format using inferred column types.
    /// </summary>
    /// <param name="csvText">Raw CSV text to encode.</param>
    /// <param name="delimiter">Optional CSV delimiter, or <see langword="null"/> to auto-detect.</param>
    /// <param name="hasHeader">Whether the CSV includes a header row.</param>
    /// <param name="distinguishTemporalTypes">Whether temporal inference distinguishes DateOnly, TimeOnly, DateTimeOffset, and TimeSpan.</param>
    /// <returns>The encoded HTB binary payload.</returns>
    [JSExport]
    public static byte[] ConvertCsvToHtb(
        string csvText,
        string? delimiter,
        bool hasHeader,
        bool distinguishTemporalTypes)
    {
        if (string.IsNullOrWhiteSpace(csvText))
        {
            return [];
        }

        char resolvedDelim = string.IsNullOrEmpty(delimiter)
            ? DetectHtbDelimiter(csvText)
            : delimiter[0];

        var columns = new List<HtbColumn>();
        if (hasHeader)
        {
            CsvSchemaInferenceResult inferred = Csv.InferSchema(csvText, new CsvSchemaInferenceOptions
            {
                Delimiter = resolvedDelim,
                SampleRows = 10_000,
                MaxColumnCount = 2_048,
                DistinguishTemporalTypes = distinguishTemporalTypes,
                RequireLosslessNumericFormatting = true
            });

            for (int i = 0; i < inferred.Columns.Count; i++)
            {
                CsvInferredColumn c = inferred.Columns[i];
                string colName = string.IsNullOrWhiteSpace(c.Name) ? $"Col{i + 1}" : c.Name;
                columns.Add(new HtbColumn(colName, MapInferredTypeToHtb(c.InferredType), isNullable: true));
            }
        }
        else
        {
            using var rowReader = Csv.ReadFromText(csvText, new CsvReadOptions
            {
                Delimiter = resolvedDelim,
                AllowNewlinesInsideQuotes = true,
                MaxColumnCount = 2_048
            });
            if (!rowReader.MoveNext())
            {
                return [];
            }

            int count = rowReader.Current.ColumnCount;
            for (int i = 0; i < count; i++)
            {
                columns.Add(new HtbColumn($"Col{i + 1}", HtbDataType.String, isNullable: true));
            }
        }

        if (columns.Count == 0)
        {
            return [];
        }

        var schema = new HtbSchema(columns);
        using var output = new MemoryStream();
        CsvToHtbConverter.Convert(csvText, output, schema, new CsvToHtbOptions
        {
            Delimiter = resolvedDelim,
            HasHeaderRow = hasHeader,
            AllowNewlinesInsideQuotes = true,
            MapByOrdinal = true,
            RejectExtraColumns = true,
            RejectLossyNumericValues = true
        });

        return output.ToArray();
    }

    /// <summary>
    /// Decodes a binary HTB payload back into CSV text.
    /// </summary>
    /// <param name="htbBytes">The raw HTB binary bytes.</param>
    /// <param name="delimiter">Optional CSV delimiter (defaults to comma when null or empty).</param>
    /// <param name="includeHeader">Whether to include the header row in the CSV output.</param>
    /// <returns>The decoded CSV text.</returns>
    [JSExport]
    public static string ConvertHtbToCsv(byte[] htbBytes, string? delimiter, bool includeHeader)
    {
        if (htbBytes == null || htbBytes.Length == 0)
        {
            return string.Empty;
        }

        char delim = string.IsNullOrEmpty(delimiter) ? ',' : delimiter[0];
        using var input = new MemoryStream(htbBytes, writable: false);
        using var output = new StringWriter();
        HtbToCsvConverter.Convert(input, output, new HtbToCsvOptions
        {
            Delimiter = delim,
            IncludeHeaderRow = includeHeader
        });
        return output.ToString();
    }

    /// <summary>
    /// Inspects the binary schema header and record count of an HTB payload without decoding values into text.
    /// </summary>
    /// <param name="htbBytes">The raw HTB binary bytes.</param>
    /// <returns>A camelCase JSON string containing byte length, record count, and column schema metadata.</returns>
    [JSExport]
    public static string InspectHtbSchemaToJson(byte[] htbBytes)
    {
        if (htbBytes == null || htbBytes.Length == 0)
        {
            return JsonSerializer.Serialize(new WasmHtbInspectResult(0, 0, []), WasmJsonContext.Default.WasmHtbInspectResult);
        }

        using var stream = new MemoryStream(htbBytes, writable: false);
        using var reader = new HtbStreamReader(stream, HtbReadOptions.Default, leaveOpen: true);
        HtbSchema schema = reader.ParseHeader();

        int colCount = schema.Columns.Count;
        int maskLen = (colCount + 7) / 8;
        byte[] rented = ArrayPool<byte>.Shared.Rent(maskLen);
        try
        {
            Span<byte> mask = rented.AsSpan(0, maskLen);
            while (!reader.IsEndOfStream())
            {
                reader.IncrementRecordCount();
                reader.ReadMask(mask);
                for (int i = 0; i < colCount; i++)
                {
                    if ((mask[i / 8] & (1 << (i % 8))) != 0)
                    {
                        continue;
                    }
                    reader.SkipColumnValue(schema.Columns[i].DataType);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        var cols = new WasmHtbColumnInfo[colCount];
        for (int i = 0; i < colCount; i++)
        {
            HtbColumn col = schema.Columns[i];
            cols[i] = new WasmHtbColumnInfo(col.Name, col.DataType.ToString(), col.IsNullable);
        }

        var dto = new WasmHtbInspectResult(htbBytes.Length, reader.RecordsRead, cols);
        return JsonSerializer.Serialize(dto, WasmJsonContext.Default.WasmHtbInspectResult);
    }

    private static char DetectHtbDelimiter(string csvText)
    {
        try
        {
            return CsvDelimiterDetector.DetectDelimiter(csvText);
        }
        catch (InvalidOperationException) when (!ContainsUnquotedCandidateDelimiter(csvText))
        {
            return ',';
        }
    }

    private static bool ContainsUnquotedCandidateDelimiter(ReadOnlySpan<char> csv)
    {
        bool insideQuotes = false;
        for (int i = 0; i < csv.Length; i++)
        {
            char c = csv[i];
            if (c == '"')
            {
                if (insideQuotes && i + 1 < csv.Length && csv[i + 1] == '"')
                    i++;
                else
                    insideQuotes = !insideQuotes;
            }
            else if (!insideQuotes && c is ',' or ';' or '\t' or '|')
            {
                return true;
            }
        }
        return false;
    }

    private static HtbDataType MapInferredTypeToHtb(CsvInferredType inferredType) => inferredType switch
    {
        CsvInferredType.Integer => HtbDataType.Int32,
        CsvInferredType.Long => HtbDataType.Int64,
        CsvInferredType.Decimal => HtbDataType.Decimal,
        CsvInferredType.Boolean => HtbDataType.Boolean,
        CsvInferredType.DateTime => HtbDataType.DateTime,
        CsvInferredType.DateOnly => HtbDataType.DateOnly,
        CsvInferredType.TimeOnly => HtbDataType.TimeOnly,
        CsvInferredType.DateTimeOffset => HtbDataType.DateTimeOffset,
        CsvInferredType.TimeSpan => HtbDataType.TimeSpan,
        CsvInferredType.Guid => HtbDataType.Guid,
        CsvInferredType.String or _ => HtbDataType.String,
    };
}
