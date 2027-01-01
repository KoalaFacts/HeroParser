using System.Collections.Generic;
using System.ComponentModel;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.Validation;

namespace HeroParser.SeparatedValues.Reading.Binders;

/// <summary>
/// Interface for CSV binders that bind rows to strongly-typed records.
/// </summary>
/// <typeparam name="TElement">The element type: <see cref="char"/> for UTF-16 or <see cref="byte"/> for UTF-8.</typeparam>
/// <typeparam name="T">The record type to bind to.</typeparam>
/// <remarks>
/// Implemented by both reflection-based, descriptor-based, and source-generated binders.
/// </remarks>
public interface ICsvSourceBinder<TElement, T>
    where TElement : unmanaged, IEquatable<TElement>
    where T : new()
{
    /// <summary>
    /// Gets whether the binder needs header resolution before binding data rows.
    /// </summary>
    bool NeedsHeaderResolution { get; }

    /// <summary>
    /// Resolves column indices from the header row.
    /// </summary>
    /// <param name="headerRow">The header row containing column names.</param>
    /// <param name="rowNumber">The 1-based row number for error reporting.</param>
    void BindHeader(CsvRow<TElement> headerRow, int rowNumber);

    /// <summary>
    /// Binds a CSV row to a new record instance without boxing.
    /// </summary>
    /// <param name="row">The row to bind.</param>
    /// <param name="rowNumber">The 1-based row number for error reporting.</param>
    /// <param name="result">The bound record when successful.</param>
    /// <param name="errors">Optional list to collect validation errors. Validation failures still skip the row
    /// when this is null; the list only controls whether details are collected.</param>
    /// <returns>True if binding succeeded; otherwise false if the row should be skipped.</returns>
    bool TryBind(CsvRow<TElement> row, int rowNumber, out T result, List<ValidationError>? errors = null);

    /// <summary>
    /// Does the same as <see cref="TryBind"/> without copying the row, which matters for rows with few columns.
    /// </summary>
    /// <param name="row">The row to bind.</param>
    /// <param name="rowNumber">The 1-based row number for error reporting.</param>
    /// <param name="result">The bound record when successful.</param>
    /// <param name="errors">Optional list to collect validation errors.</param>
    /// <returns>True if binding succeeded; otherwise false if the row should be skipped.</returns>
    /// <remarks>Source-generated binders implement it; other binders get the default, which calls <see cref="TryBind"/>.</remarks>
    bool TryBindByReference(ref readonly CsvRow<TElement> row, int rowNumber, out T result, List<ValidationError>? errors)
        => TryBind(row, rowNumber, out result, errors);

    /// <summary>Gets whether <see cref="TryBindPlainFields"/> can succeed for the resolved columns.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    bool BindsPlainFields => false;

    /// <summary>
    /// Creates a record from fields that need no trimming. For source-generated binders.
    /// </summary>
    /// <param name="fields">The fields of the row.</param>
    /// <param name="columnCount">The number of fields.</param>
    /// <param name="quote">The quote character when the fields can hold it, otherwise a negative number.</param>
    /// <param name="result">The record when successful.</param>
    /// <returns><see langword="false"/> when the row has to go through <see cref="TryBind"/>, which reports errors.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    bool TryBindPlainFields(CsvPlainFields fields, int columnCount, int quote, out T result)
    {
        result = default!;
        return false;
    }

    /// <summary>
    /// Binds a CSV row into an existing record instance.
    /// This avoids allocating a new record object for each row.
    /// </summary>
    /// <param name="instance">The existing instance to bind into.</param>
    /// <param name="row">The row to bind.</param>
    /// <param name="rowNumber">The 1-based row number for error reporting.</param>
    /// <param name="errors">Optional list to collect validation errors. Validation failures still skip the row
    /// when this is null; the list only controls whether details are collected.</param>
    /// <returns>True if binding succeeded, false if the row should be skipped.</returns>
    /// <remarks>
    /// Note: String properties still allocate new strings for each call.
    /// For true zero-allocation, use the span-based row API directly.
    /// </remarks>
    bool BindInto(ref T instance, CsvRow<TElement> row, int rowNumber, List<ValidationError>? errors = null);
}
