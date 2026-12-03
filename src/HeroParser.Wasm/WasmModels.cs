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
/// Options for parsing CSV data in the WebAssembly interop context.
/// </summary>
public class WasmCsvOptions
{
    /// <summary>
    /// Gets or sets the column delimiter character (e.g. ",", ";").
    /// </summary>
    public string? Delimiter { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the CSV has a header row.
    /// </summary>
    public bool HasHeader { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether newlines are allowed inside quoted fields (defaults to <see langword="false"/>).
    /// </summary>
    public bool AllowNewlinesInsideQuotes { get; set; }
}

/// <summary>
/// Specification for mapping a single fixed-width column range.
/// </summary>
public class WasmColumnSpec
{
    /// <summary>
    /// Gets or sets the name of the column.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional starting index of the column range. When omitted, the column follows sequentially from the previous column.
    /// </summary>
    public int? Start { get; set; }

    /// <summary>
    /// Gets or sets the length of the column range.
    /// </summary>
    public int Length { get; set; }

    /// <summary>
    /// Gets or sets the optional field alignment (<c>"left"</c>, <c>"right"</c>, <c>"center"</c>, or <c>"none"</c>).
    /// </summary>
    public string? Alignment { get; set; }

    /// <summary>
    /// Gets or sets the optional single-character padding character (defaults to space).
    /// </summary>
    public string? PadChar { get; set; }
}

internal sealed record WasmCsvValidationError(
    string ErrorType,
    string Message,
    int RowNumber,
    int ColumnNumber,
    string? Expected,
    string? Actual);

internal sealed record WasmCsvValidationResult(
    bool IsValid,
    int TotalRows,
    int ColumnCount,
    string Delimiter,
    bool StoppedEarly,
    IReadOnlyList<string> Headers,
    IReadOnlyList<WasmCsvValidationError> Errors);

internal sealed record WasmCsvInferredColumn(
    string Name,
    string InferredType,
    bool IsNullable,
    int MaxLength);

internal sealed record WasmCsvSchemaResult(
    int SampledRowCount,
    IReadOnlyList<WasmCsvInferredColumn> Columns);

internal sealed record WasmHtbColumnInfo(
    string Name,
    string DataType,
    bool IsNullable);

internal sealed record WasmHtbInspectResult(
    int ByteLength,
    long RecordCount,
    IReadOnlyList<WasmHtbColumnInfo> Columns);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WasmCsvOptions))]
[JsonSerializable(typeof(List<WasmColumnSpec>))]
[JsonSerializable(typeof(List<Dictionary<string, string>>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<string[]>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(List<JsonElement>))]
[JsonSerializable(typeof(WasmCsvValidationError))]
[JsonSerializable(typeof(WasmCsvValidationResult))]
[JsonSerializable(typeof(WasmCsvInferredColumn))]
[JsonSerializable(typeof(WasmCsvSchemaResult))]
[JsonSerializable(typeof(WasmHtbColumnInfo))]
[JsonSerializable(typeof(WasmHtbInspectResult))]
internal partial class WasmJsonContext : JsonSerializerContext
{
}
