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

/// <summary>
/// Provides WebAssembly interop endpoints for HeroParser using JSExport.
/// </summary>
[SupportedOSPlatform("browser")]
public partial class HeroParserWasm
{
    /// <summary>
    /// Parses CSV text data and serializes the result list as a JSON string.
    /// </summary>
    /// <param name="csvText">The raw CSV text content.</param>
    /// <param name="optionsJson">JSON-serialized WasmCsvOptions configuration settings.</param>
    /// <returns>A JSON string representing the parsed records list.</returns>
    [JSExport]
    public static string ParseCsvToJson(string csvText, string optionsJson)
    {
        var options = string.IsNullOrWhiteSpace(optionsJson)
            ? null
            : JsonSerializer.Deserialize(optionsJson, WasmJsonContext.Default.WasmCsvOptions);

        options ??= new WasmCsvOptions();

        char delim = (options.Delimiter != null && options.Delimiter.Length > 0) ? options.Delimiter[0] : ',';
        using var rows = Csv.ReadFromText(csvText, new CsvReadOptions
        {
            Delimiter = delim,
            AllowNewlinesInsideQuotes = options.AllowNewlinesInsideQuotes
        });

        if (options.HasHeader)
        {
            var list = new List<Dictionary<string, string>>();
            string[]? headers = null;
            foreach (var row in rows)
            {
                if (headers == null)
                {
                    headers = new string[row.ColumnCount];
                    for (int i = 0; i < row.ColumnCount; i++)
                    {
                        headers[i] = row[i].UnquoteToString();
                    }
                    continue;
                }

                var dict = new Dictionary<string, string>();
                for (int i = 0; i < Math.Min(row.ColumnCount, headers.Length); i++)
                {
                    dict[headers[i]] = row[i].UnquoteToString();
                }
                list.Add(dict);
            }
            return JsonSerializer.Serialize(list, WasmJsonContext.Default.ListDictionaryStringString);
        }
        else
        {
            var list = new List<string[]>();
            foreach (var row in rows)
            {
                var arr = new string[row.ColumnCount];
                for (int i = 0; i < row.ColumnCount; i++)
                {
                    arr[i] = row[i].UnquoteToString();
                }
                list.Add(arr);
            }
            return JsonSerializer.Serialize(list, WasmJsonContext.Default.ListStringArray);
        }
    }

    /// <summary>
    /// Analyzes sample rows to detect and return the most probable CSV delimiter character.
    /// </summary>
    /// <param name="sampleRows">A sample string containing multiple rows of CSV data.</param>
    /// <returns>The detected delimiter character as a string (defaulting to "," if none detected).</returns>
    [JSExport]
    public static string DetectCsvDelimiter(string sampleRows)
    {
        if (string.IsNullOrEmpty(sampleRows)) return ",";
        char result = CsvDelimiterDetector.DetectDelimiter(sampleRows);
        return result.ToString();
    }

    /// <summary>
    /// Serializes a list of records (objects or arrays) to CSV format and returns it as a string.
    /// </summary>
    /// <param name="recordsJson">JSON-serialized array of record objects or cell arrays.</param>
    /// <param name="optionsJson">JSON-serialized WasmCsvOptions configuration settings.</param>
    /// <returns>The CSV content as a string.</returns>
    [JSExport]
    public static string WriteCsv(string recordsJson, string optionsJson)
    {
        if (string.IsNullOrWhiteSpace(recordsJson)) return string.Empty;
        using JsonDocument doc = JsonDocument.Parse(recordsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var options = string.IsNullOrWhiteSpace(optionsJson)
            ? null
            : JsonSerializer.Deserialize(optionsJson, WasmJsonContext.Default.WasmCsvOptions);
        options ??= new WasmCsvOptions();

        char delim = (options.Delimiter != null && options.Delimiter.Length > 0) ? options.Delimiter[0] : ',';

        using var stringWriter = new StringWriter();
        using var writer = Csv.CreateWriter(stringWriter, new SeparatedValues.Writing.CsvWriteOptions { Delimiter = delim });

        bool isObjectRows = ValidateUniformRowShape(doc.RootElement);
        if (isObjectRows)
        {
            List<string> headers = CollectRecordHeaders(doc.RootElement);
            if (headers.Count == 0)
            {
                throw new ArgumentException("Object record rows must contain at least one property.", nameof(recordsJson));
            }

            if (options.HasHeader)
            {
                foreach (string header in headers)
                {
                    writer.WriteField(header);
                }
                writer.EndRow();
            }

            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                foreach (string header in headers)
                {
                    string value = item.TryGetProperty(header, out JsonElement propVal)
                        ? JsonElementToString(propVal)
                        : string.Empty;
                    writer.WriteField(value);
                }
                writer.EndRow();
            }
        }
        else
        {
            foreach (JsonElement row in doc.RootElement.EnumerateArray())
            {
                foreach (JsonElement cell in row.EnumerateArray())
                {
                    writer.WriteField(JsonElementToString(cell));
                }
                writer.EndRow();
            }
        }

        // The writer buffers; flush it into the StringWriter before reading the text.
        writer.Flush();
        return stringWriter.ToString();
    }

    /// <summary>
    /// Validates CSV text structure and returns a JSON-serialized validation result.
    /// </summary>
    /// <param name="csvText">Raw CSV text to validate.</param>
    /// <param name="delimiter">Optional delimiter character, or <see langword="null"/> to auto-detect.</param>
    /// <param name="hasHeader">Whether the CSV includes a header row.</param>
    /// <param name="allowMissingColumns">Whether rows with fewer or more columns than expected are permitted.</param>
    /// <param name="maxErrors">Maximum number of errors to collect before stopping early.</param>
    /// <returns>A camelCase JSON string representing the validation result.</returns>
    [JSExport]
    public static string ValidateCsvToJson(
        string csvText,
        string? delimiter,
        bool hasHeader,
        bool allowMissingColumns,
        int maxErrors)
    {
        var options = new CsvValidationOptions
        {
            Delimiter = string.IsNullOrEmpty(delimiter) ? null : delimiter[0],
            HasHeaderRow = hasHeader,
            CheckConsistentColumnCount = !allowMissingColumns,
            MaxErrors = maxErrors > 0 ? maxErrors : 100
        };

        CsvValidationResult result = Csv.Validate(csvText ?? string.Empty, options);
        var errors = new WasmCsvValidationError[result.Errors.Count];
        for (int i = 0; i < result.Errors.Count; i++)
        {
            CsvValidationError e = result.Errors[i];
            errors[i] = new WasmCsvValidationError(
                e.ErrorType.ToString(),
                e.Message,
                e.RowNumber,
                e.ColumnNumber,
                e.Expected,
                e.Actual);
        }

        var dto = new WasmCsvValidationResult(
            result.IsValid,
            result.TotalRows,
            result.ColumnCount,
            result.Delimiter.ToString(),
            result.StoppedEarly,
            result.Headers,
            errors);

        return JsonSerializer.Serialize(dto, WasmJsonContext.Default.WasmCsvValidationResult);
    }

    /// <summary>
    /// Infers column names, data types, and nullability from CSV text and returns a JSON-serialized schema result.
    /// </summary>
    /// <param name="csvText">Raw CSV text to inspect.</param>
    /// <param name="delimiter">Optional delimiter character, or <see langword="null"/> to auto-detect.</param>
    /// <param name="sampleRows">Maximum number of rows to sample when inferring types.</param>
    /// <param name="distinguishTemporalTypes">Whether to distinguish DateOnly, TimeOnly, DateTimeOffset, and TimeSpan.</param>
    /// <returns>A camelCase JSON string representing the inferred schema.</returns>
    [JSExport]
    public static string InferCsvSchemaToJson(
        string csvText,
        string? delimiter,
        int sampleRows,
        bool distinguishTemporalTypes)
    {
        if (string.IsNullOrWhiteSpace(csvText))
        {
            return JsonSerializer.Serialize(new WasmCsvSchemaResult(0, []), WasmJsonContext.Default.WasmCsvSchemaResult);
        }

        var options = new CsvSchemaInferenceOptions
        {
            Delimiter = string.IsNullOrEmpty(delimiter) ? null : delimiter[0],
            SampleRows = sampleRows > 0 ? sampleRows : 100,
            DistinguishTemporalTypes = distinguishTemporalTypes
        };

        CsvSchemaInferenceResult result = Csv.InferSchema(csvText, options);
        var cols = new WasmCsvInferredColumn[result.Columns.Count];
        for (int i = 0; i < result.Columns.Count; i++)
        {
            CsvInferredColumn c = result.Columns[i];
            cols[i] = new WasmCsvInferredColumn(c.Name, c.InferredType.ToString(), c.IsNullable, c.MaxLength);
        }

        var dto = new WasmCsvSchemaResult(result.SampledRowCount, cols);
        return JsonSerializer.Serialize(dto, WasmJsonContext.Default.WasmCsvSchemaResult);
    }

    /// <summary>
    /// Cleans markdown fences and repairs unclosed trailing quotes in LLM-generated CSV text.
    /// </summary>
    /// <param name="text">Raw text produced by an LLM.</param>
    /// <param name="quote">Optional quote character (defaults to double quote when null or empty).</param>
    /// <param name="escape">Optional escape character; pass an empty string to disable escaping or <see langword="null"/> to use backslash.</param>
    /// <returns>Repaired CSV text.</returns>
    [JSExport]
    public static string RepairLlmCsv(string text, string? quote, string? escape)
    {
        char quoteChar = string.IsNullOrEmpty(quote) ? '"' : quote[0];
        char? escapeChar = escape is null ? '\\' : (escape.Length == 0 ? null : escape[0]);
        return LlmRepair.RepairText(text ?? string.Empty, quoteChar, escapeChar);
    }

    /// <summary>
    /// Converts CSV text into flat JSONL objects.
    /// </summary>
    /// <param name="csvText">Raw CSV text to convert.</param>
    /// <param name="delimiter">Optional delimiter character (defaults to comma when null or empty).</param>
    /// <param name="hasHeader">Whether the CSV includes a header row.</param>
    /// <param name="allowNewlinesInsideQuotes">Whether newlines inside quoted fields are allowed.</param>
    /// <returns>JSONL-formatted output string.</returns>
    [JSExport]
    public static string ConvertCsvToJsonl(
        string csvText,
        string? delimiter,
        bool hasHeader,
        bool allowNewlinesInsideQuotes)
    {
        var options = new CsvToJsonlOptions
        {
            Delimiter = string.IsNullOrEmpty(delimiter) ? ',' : delimiter[0],
            HasHeaderRow = hasHeader,
            AllowNewlinesInsideQuotes = allowNewlinesInsideQuotes
        };

        return CsvToJsonlConverter.Convert(csvText ?? string.Empty, CsvToJsonlShape.FlatObject(), options);
    }

    private static string JsonElementToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Number => value.GetRawText(),
        _ => value.GetRawText(),
    };

    private static List<string> CollectRecordHeaders(JsonElement rootArray)
    {
        var headers = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement item in rootArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            foreach (JsonProperty prop in item.EnumerateObject())
            {
                if (seen.Add(prop.Name))
                {
                    headers.Add(prop.Name);
                }
            }
        }
        return headers;
    }

    private static bool ValidateUniformRowShape(JsonElement rowsArray, bool requireObjects = false)
    {
        JsonValueKind? expectedKind = null;
        foreach (JsonElement item in rowsArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object && item.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("Each record row must be a JSON object or JSON array.");
            }

            if (requireObjects && item.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Fixed-width records must be JSON objects.");
            }

            expectedKind ??= item.ValueKind;
            if (item.ValueKind != expectedKind.Value)
            {
                throw new ArgumentException("All record rows must use the same JSON shape (either objects or arrays).");
            }
        }

        return expectedKind == JsonValueKind.Object;
    }
}
