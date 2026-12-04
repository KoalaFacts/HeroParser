using System.Globalization;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Streaming;

namespace HeroParser.SeparatedValues.Detection;

/// <summary>
/// Represents an inferred column type from CSV data analysis.
/// </summary>
public enum CsvInferredType
{
    /// <summary>Text/string data.</summary>
    String,
    /// <summary>32-bit integer values.</summary>
    Integer,
    /// <summary>64-bit integer values (exceeding int range).</summary>
    Long,
    /// <summary>Decimal/floating-point numeric values.</summary>
    Decimal,
    /// <summary>Boolean true/false values.</summary>
    Boolean,
    /// <summary>Date and/or time values.</summary>
    DateTime,
    /// <summary>GUID/UUID values.</summary>
    Guid,
    /// <summary>Calendar date values without time or offset components.</summary>
    DateOnly,
    /// <summary>Time-of-day values without date or offset components.</summary>
    TimeOnly,
    /// <summary>Date and time values with an explicit UTC/time-zone offset.</summary>
    DateTimeOffset,
    /// <summary>Time interval / duration values.</summary>
    TimeSpan
}

/// <summary>
/// Describes an inferred column in a CSV schema.
/// </summary>
/// <param name="Name">The column header name.</param>
/// <param name="InferredType">The detected data type.</param>
/// <param name="IsNullable">Whether any empty/null values were observed.</param>
/// <param name="MaxLength">The maximum string length observed for this column.</param>
public sealed record CsvInferredColumn(
    string Name,
    CsvInferredType InferredType,
    bool IsNullable,
    int MaxLength);

/// <summary>
/// The result of schema inference on CSV data.
/// </summary>
/// <param name="Columns">The inferred column definitions.</param>
/// <param name="SampledRowCount">The number of data rows sampled.</param>
public sealed record CsvSchemaInferenceResult(
    IReadOnlyList<CsvInferredColumn> Columns,
    int SampledRowCount);

/// <summary>
/// Options for controlling schema inference behavior.
/// </summary>
public sealed record CsvSchemaInferenceOptions
{
    /// <summary>
    /// Gets or sets the delimiter character (default: auto-detect or comma).
    /// </summary>
    public char? Delimiter { get; init; }

    /// <summary>
    /// Gets or sets the quote character used for escaping fields (default: double quote <c>"</c>).
    /// </summary>
    public char Quote { get; init; } = '"';

    /// <summary>
    /// Gets or sets the escape character used inside quoted or unquoted fields (default: <see langword="null"/>).
    /// </summary>
    public char? EscapeCharacter { get; init; }

    /// <summary>
    /// Gets or sets whether newline characters inside quoted fields are allowed during inference (default: <see langword="true"/>).
    /// </summary>
    public bool AllowNewlinesInsideQuotes { get; init; } = true;

    /// <summary>
    /// Gets or sets the maximum number of data rows to sample (default: 100).
    /// </summary>
    public int SampleRows { get; init; } = 100;

    /// <summary>Gets or sets the maximum number of columns for inference (default: 100).</summary>
    public int MaxColumnCount { get; init; } = 100;

    /// <summary>Gets or sets the maximum size of a sampled row (default: 1,048,576 units).</summary>
    /// <remarks>
    /// Measured in characters for string input and UTF-8 bytes for file or stream input.
    /// Increase this limit explicitly for trusted input with larger rows.
    /// </remarks>
    public int MaxRowSize { get; init; } = 1024 * 1024;

    /// <summary>Gets or sets the maximum input scanned to infer a schema (default: 128 MiB).</summary>
    /// <remarks>
    /// Measured in characters for string input and source bytes for file or stream input.
    /// The limit does not reject unexamined data after the requested sample has been collected.
    /// </remarks>
    public long MaxScannedInputSize { get; init; } = 128L * 1024 * 1024;

    /// <summary>
    /// Gets or sets whether schema inference distinguishes <see cref="CsvInferredType.DateOnly"/>,
    /// <see cref="CsvInferredType.TimeOnly"/>, <see cref="CsvInferredType.DateTimeOffset"/>, and
    /// <see cref="CsvInferredType.TimeSpan"/> instead of grouping temporal values under
    /// <see cref="CsvInferredType.DateTime"/> or <see cref="CsvInferredType.String"/> (default: <see langword="false"/>).
    /// </summary>
    public bool DistinguishTemporalTypes { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether numeric candidates (<see cref="CsvInferredType.Integer"/>,
    /// <see cref="CsvInferredType.Long"/>, and <see cref="CsvInferredType.Decimal"/>) must round-trip losslessly
    /// via canonical invariant formatting (default: <see langword="false"/>).
    /// </summary>
    /// <remarks>
    /// Enable this option when downstream conversion requires exact textual preservation (for example,
    /// keeping leading zeroes, explicit <c>+</c> signs, <c>-0</c>, thousands separators, or values whose
    /// precision exceeds <see cref="decimal"/> as <see cref="CsvInferredType.String"/>).
    /// </remarks>
    public bool RequireLosslessNumericFormatting { get; init; }

    /// <summary>
    /// Gets the default options.
    /// </summary>
    public static CsvSchemaInferenceOptions Default { get; } = new();
}
