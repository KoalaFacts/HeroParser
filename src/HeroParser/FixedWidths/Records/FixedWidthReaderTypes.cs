using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipelines;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths.Mapping;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.Validation;
using FixedWidthFactory = HeroParser.FixedWidth;

namespace HeroParser.FixedWidths.Records;

/// <summary>
/// Delegate for custom type conversion in fixed-width parsing.
/// </summary>
/// <typeparam name="T">The type to convert to.</typeparam>
/// <param name="value">The raw character span containing the field value.</param>
/// <param name="culture">The culture to use for parsing.</param>
/// <param name="format">Optional format string for parsing.</param>
/// <param name="result">The converted value when successful.</param>
/// <returns><see langword="true"/> if conversion succeeded; otherwise <see langword="false"/>.</returns>
public delegate bool FixedWidthTypeConverter<T>(ReadOnlySpan<char> value, CultureInfo culture, string? format, out T? result);

/// <summary>
/// Internal delegate for custom type conversion that works with the binder.
/// </summary>
internal delegate bool InternalFixedWidthConverter(ReadOnlySpan<char> value, CultureInfo culture, string? format, out object? result);

/// <summary>
/// Reports progress during fixed-width parsing.
/// </summary>
public readonly record struct FixedWidthProgress
{
    /// <summary>Gets the number of records processed so far.</summary>
    public int RecordsProcessed { get; init; }
}

/// <summary>
/// Delegate for handling deserialization errors in fixed-width parsing.
/// </summary>
/// <param name="context">Context about the error.</param>
/// <param name="exception">The exception that was thrown.</param>
/// <returns>The action to take (skip or throw).</returns>
public delegate FixedWidthDeserializeErrorAction FixedWidthDeserializeErrorHandler(
    FixedWidthErrorContext context,
    Exception exception);

/// <summary>
/// Action to take when a deserialization error occurs.
/// </summary>
public enum FixedWidthDeserializeErrorAction
{
    /// <summary>Skip the current record and continue.</summary>
    SkipRecord,
    /// <summary>Rethrow the exception.</summary>
    Throw
}

/// <summary>
/// Context information for deserialization errors.
/// </summary>
public readonly record struct FixedWidthErrorContext
{
    /// <summary>Gets the 1-based record number where the error occurred.</summary>
    public int RecordNumber { get; init; }

    /// <summary>Gets the 1-based source line number (if tracking is enabled).</summary>
    public int SourceLineNumber { get; init; }

    /// <summary>Gets the field name that failed to parse (if available).</summary>
    public string? FieldName { get; init; }

    /// <summary>Gets the raw value that failed to parse.</summary>
    public string? RawValue { get; init; }

    /// <summary>Gets the target property type.</summary>
    public Type? TargetType { get; init; }
}
