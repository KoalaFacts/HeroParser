using System.Runtime.CompilerServices;
using System.Collections.Generic;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Binders;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.Validation;

namespace HeroParser.SeparatedValues.Reading.Records;

/// <summary>
/// Reads CSV rows as strongly typed records from an in-memory span.
/// </summary>
/// <typeparam name="TElement">The element type: <see cref="char"/> for UTF-16 or <see cref="byte"/> for UTF-8.</typeparam>
/// <typeparam name="T">The record type to deserialize.</typeparam>
public ref struct CsvRecordReader<TElement, T>
    where TElement : unmanaged, IEquatable<TElement>
    where T : new()
{
    private CsvRowReader<TElement> reader;
    private CsvRowReader<byte> byteReader;
    private readonly ICsvSourceBinder<TElement, T>? binder;
    private readonly ICsvSourceBinder<byte, T>? byteBinder;
    // The bytes under byteReader when this reader loaded them itself.
    private readonly PooledBytes? ownedBuffer;
    private readonly bool useByteReader;
    private readonly int skipRows;
    private readonly IProgress<CsvProgress>? progress;
    private readonly int progressInterval;
    private readonly ValidationMode validationMode;
    private readonly CsvDeserializeErrorHandler? onDeserializeError;
    private int rowNumber;
    private int skippedCount;
    private int dataRowCount;
    // Set once the rows to skip and the header are behind the reader.
    private bool pastLeadingRows;
    // Set with pastLeadingRows when the binder can take the fields of simple rows without a row object.
    private bool bindsPlainFields;
    private readonly List<ValidationError> errors = [];

    internal CsvRecordReader(CsvRowReader<TElement> reader, ICsvSourceBinder<TElement, T> binder, int skipRows = 0,
        IProgress<CsvProgress>? progress = null, int progressInterval = 1000,
        ValidationMode validationMode = ValidationMode.Strict,
        CsvDeserializeErrorHandler? onDeserializeError = null)
    {
        this.reader = reader;
        byteReader = default;
        this.binder = binder;
        byteBinder = null;
        ownedBuffer = null;
        useByteReader = false;
        this.skipRows = skipRows;
        this.progress = progress;
        this.progressInterval = progressInterval > 0 ? progressInterval : 1000;
        this.validationMode = validationMode;
        this.onDeserializeError = onDeserializeError;
        Current = default!;
        rowNumber = 0;
        skippedCount = 0;
        dataRowCount = 0;
    }

    private CsvRecordReader(
        CsvRowReader<byte> byteReader,
        ICsvSourceBinder<byte, T> byteBinder,
        PooledBytes ownedBuffer,
        int skipRows = 0,
        IProgress<CsvProgress>? progress = null,
        int progressInterval = 1000,
        ValidationMode validationMode = ValidationMode.Strict,
        CsvDeserializeErrorHandler? onDeserializeError = null)
    {
        reader = default;
        this.byteReader = byteReader;
        binder = default;
        this.byteBinder = byteBinder;
        this.ownedBuffer = ownedBuffer;
        useByteReader = true;
        this.skipRows = skipRows;
        this.progress = progress;
        this.progressInterval = progressInterval > 0 ? progressInterval : 1000;
        this.validationMode = validationMode;
        this.onDeserializeError = onDeserializeError;
        Current = default!;
        rowNumber = 0;
        skippedCount = 0;
        dataRowCount = 0;
    }

    internal static CsvRecordReader<char, T> CreateByteBacked(
        CsvRowReader<byte> byteReader,
        ICsvSourceBinder<byte, T> byteBinder,
        PooledBytes ownedBuffer,
        int skipRows = 0,
        IProgress<CsvProgress>? progress = null,
        int progressInterval = 1000,
        ValidationMode validationMode = ValidationMode.Strict,
        CsvDeserializeErrorHandler? onDeserializeError = null)
    {
        return new CsvRecordReader<char, T>(
            byteReader,
            byteBinder,
            ownedBuffer,
            skipRows,
            progress,
            progressInterval,
            validationMode,
            onDeserializeError);
    }

    /// <summary>Gets the current mapped record.</summary>
    public T Current { get; private set; }

    /// <summary>Gets the validation errors collected during iteration.</summary>
    public readonly IReadOnlyList<ValidationError> Errors => errors;

    /// <summary>
    /// Gets the validation mode for this reader.
    /// </summary>
    public readonly ValidationMode ValidationMode => validationMode;

    /// <summary>
    /// Throws a <see cref="ValidationException"/> if the reader is in <see cref="ValidationMode.Strict"/>
    /// mode and any validation errors were collected during iteration.
    /// Called automatically by terminal methods like <c>ToList()</c>.
    /// </summary>
    internal readonly void ThrowOnStrictErrors()
    {
        if (validationMode == ValidationMode.Strict && errors.Count > 0)
            throw new ValidationException(errors);
    }

    /// <summary>Returns this instance for <c>foreach</c> support.</summary>
    public readonly CsvRecordReader<TElement, T> GetEnumerator() => this;

    /// <summary>
    /// Advances to the next mapped record, parsing and binding the underlying row.
    /// </summary>
    public bool MoveNext()
    {
        if (useByteReader)
        {
            return MoveNextByteReader();
        }

        return MoveNextGenericReader();
    }

    private bool MoveNextGenericReader()
    {
        while (reader.MoveNext())
        {
            rowNumber++;
            bool bound;
            if (typeof(TElement) == typeof(byte) && bindsPlainFields && reader.TryGetPlainFields(out var fields, out int columnCount, out int quote) &&
                binder!.TryBindPlainFields(fields, columnCount, quote, out T? result))
            {
                bound = true;
            }
            else if (pastLeadingRows && onDeserializeError is null)
            {
                var row = reader.CurrentForBinding;
                bound = binder!.TryBindByReference(in row, rowNumber, out result, errors);
            }
            else
            {
                bound = BindRowWithChecks(out result);
            }

            if (!bound)
                continue; // skipped, a header, or dropped by validation or the error handler

            dataRowCount++;
            if (progress is not null)
                ReportProgress();

            Current = result!;
            return true;
        }

        ReportFinalProgress();
        Current = default!;
        return false;
    }

    // Leading rows and error handling stay out of the loop above, which would clear stack space for them on every row.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool BindRowWithChecks(out T? result)
    {
        result = default;
        var row = reader.Current;
        if (!pastLeadingRows)
        {
            if (skippedCount < skipRows)
            {
                skippedCount++;
                return false;
            }

            if (binder!.NeedsHeaderResolution)
            {
                binder.BindHeader(row, rowNumber);
                return false;
            }

            pastLeadingRows = true;
            bindsPlainFields = typeof(TElement) == typeof(byte) && onDeserializeError is null && binder!.BindsPlainFields;
        }

        if (onDeserializeError is null)
            return binder!.TryBind(row.ForBinding(), rowNumber, out result, errors);

        try
        {
            return binder!.TryBind(row.ForBinding(), rowNumber, out result, errors);
        }
        catch (Exception ex)
        {
            if (onDeserializeError(BuildErrorContext(row, ex), ex) == CsvDeserializeErrorAction.SkipRecord)
                return false;
            throw;
        }
    }

    private bool MoveNextByteReader()
    {
        while (byteReader.MoveNext())
        {
            rowNumber++;
            if (!(bindsPlainFields && byteReader.TryGetPlainFields(out var fields, out int columnCount, out int quote) &&
                    byteBinder!.TryBindPlainFields(fields, columnCount, quote, out T? result)) &&
                !BindByteRow(out result))
            {
                continue; // skipped, a header, or dropped by validation or the error handler
            }

            dataRowCount++;
            if (progress is not null)
                ReportProgress();

            Current = result!;
            return true;
        }

        ReportFinalProgress();
        Current = default!;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool BindByteRow(out T? result)
    {
        if (!pastLeadingRows || onDeserializeError is not null)
            return BindByteRowWithChecks(out result);

        var row = byteReader.CurrentForBinding;
        return byteBinder!.TryBindByReference(in row, rowNumber, out result, errors);
    }

    // Leading rows and error handling stay out of the loop above, which would clear stack space for them on every row.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool BindByteRowWithChecks(out T? result)
    {
        result = default;
        var row = byteReader.Current;
        if (!pastLeadingRows)
        {
            if (skippedCount < skipRows)
            {
                skippedCount++;
                return false;
            }

            if (byteBinder!.NeedsHeaderResolution)
            {
                byteBinder.BindHeader(row, rowNumber);
                return false;
            }

            pastLeadingRows = true;
            bindsPlainFields = onDeserializeError is null && byteBinder.BindsPlainFields;
        }

        if (onDeserializeError is null)
            return byteBinder!.TryBind(row.ForBinding(), rowNumber, out result, errors);

        try
        {
            return byteBinder!.TryBind(row.ForBinding(), rowNumber, out result, errors);
        }
        catch (Exception ex)
        {
            if (onDeserializeError(BuildErrorContext(row, ex), ex) == CsvDeserializeErrorAction.SkipRecord)
                return false;
            throw;
        }
    }

    private static CsvDeserializeErrorContext BuildErrorContext<TRow>(CsvRow<TRow> row, Exception ex)
        where TRow : unmanaged, IEquatable<TRow>
    {
        string? rawValue = ex is CsvException csvEx ? csvEx.FieldValue : null;
        return new CsvDeserializeErrorContext
        {
            Row = row.LineNumber,
            SourceLineNumber = row.SourceLineNumber,
            FieldName = null,
            RawValue = rawValue,
            TargetType = null
        };
    }

    private void ReportProgress()
    {
        if (dataRowCount % progressInterval == 0)
        {
            progress!.Report(new CsvProgress
            {
                RowsProcessed = dataRowCount,
                BytesProcessed = 0, // Not available for span-based parsing
                TotalBytes = -1
            });
        }
    }

    private void ReportFinalProgress()
    {
        if (progress is not null && dataRowCount > 0)
        {
            progress.Report(new CsvProgress
            {
                RowsProcessed = dataRowCount,
                BytesProcessed = 0,
                TotalBytes = -1
            });
        }
    }

    /// <summary>Releases pooled buffers from the underlying CSV reader.</summary>
    public readonly void Dispose()
    {
        if (useByteReader)
        {
            byteReader.Dispose();
            ownedBuffer?.Dispose();
        }
        else
        {
            reader.Dispose();
        }
    }
}
