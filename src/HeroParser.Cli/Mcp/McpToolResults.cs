using System.Text.Json.Serialization;

namespace HeroParser.Cli.Mcp;

internal sealed record McpInspectResult(
    string Path, long SizeBytes, string Encoding, string Delimiter, int? DelimiterConfidence, int SampledRows, McpSampleColumn[] Columns);

internal sealed record McpSampleColumn(string Name, string Type, int EmptyCount);

internal sealed record McpValidateResult(
    string Path, bool Valid, int CheckedRowsIncludingHeader, int ColumnCount, string Delimiter, int ErrorCount, bool StoppedEarly, McpValidationError[] Errors);

internal sealed record McpValidationError(string Type, string Message, int Row, int Column);

internal sealed record McpProfileResult(string Path, string? Sheet, IReadOnlyList<string>? Sheets, int RowCount, McpProfileColumn[] Columns);

internal sealed record McpProfileColumn(
    string Name, string Type, int EmptyCount, double? Min, double? Max, double? Average, int? DistinctCount, bool DistinctCountIsMinimum, McpValueCount[] TopValues);

internal sealed record McpValueCount(string Value, int Count);

internal sealed record McpReadRowsResult(
    string Path, string? Sheet, IReadOnlyList<string>? Sheets, string[] Columns, long Offset, List<string[]> Rows, long? NextOffset, int ShortenedValues);

internal sealed record McpConvertResult(string InputPath, string OutputPath, long OutputBytes);

/// <summary>Source-generated JSON contracts, so the tools work in the Native AOT build.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(McpInspectResult))]
[JsonSerializable(typeof(McpValidateResult))]
[JsonSerializable(typeof(McpProfileResult))]
[JsonSerializable(typeof(McpReadRowsResult))]
[JsonSerializable(typeof(McpConvertResult))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(string))]
internal sealed partial class McpJsonContext : JsonSerializerContext;
