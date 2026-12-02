using HeroParser.Validation;

namespace HeroParser.Mapping;

/// <summary>
/// Describes a mapped write column for tabular formats (CSV and Excel).
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
/// <param name="MemberName">The CLR property/member name.</param>
/// <param name="SourceType">The CLR type of the property.</param>
/// <param name="HeaderName">The output column header name.</param>
/// <param name="ColumnIndex">Optional 0-based column index.</param>
/// <param name="Format">Optional format string for serialization.</param>
/// <param name="Getter">The getter delegate for extracting the property value.</param>
/// <param name="ExcludeFromWriteIfAllEmpty">Whether to exclude this column when all values are empty.</param>
/// <param name="Validation">Optional write-side validation rules.</param>
public sealed record TabularWriteColumn<T>(
    string MemberName,
    Type SourceType,
    string HeaderName,
    int? ColumnIndex,
    string? Format,
    Func<T, object?> Getter,
    bool ExcludeFromWriteIfAllEmpty = false,
    WritePropertyValidation? Validation = null);
