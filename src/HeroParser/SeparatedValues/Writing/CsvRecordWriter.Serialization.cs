using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.Validation;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvRecordWriter<T>
{
    private void WriteRecordInternal(CsvStreamWriter writer, T record, int rowNumber)
    {
        if (record is null)
        {
            // Write empty row for null record
            writer.EndRow();
            return;
        }

        if (directWriter is not null)
        {
            WriteRecordDirect(directWriter, writer, record, rowNumber);
            return;
        }

        // Use pre-allocated buffers instead of allocating per-record
        for (int i = 0; i < accessors.Length; i++)
        {
            var accessor = accessors[i];
            try
            {
                valuesBuffer[i] = accessor.GetValue(record);
            }
            catch (Exception ex)
            {
                // Check if there's an error handler
                if (writerOptions.OnSerializeError is not null)
                {
                    var context = new CsvSerializeErrorContext
                    {
                        Row = rowNumber,
                        Column = i + 1,
                        MemberName = accessor.MemberName,
                        SourceType = typeof(T),
                        Value = null, // Value unavailable since getter failed
                        Exception = ex
                    };

                    var action = writerOptions.OnSerializeError(context);
                    switch (action)
                    {
                        case SerializeErrorAction.SkipRow:
                            return; // Don't write this row at all
                        case SerializeErrorAction.WriteNull:
                            valuesBuffer[i] = null; // Will be written as NullValue
                            continue;
                        case SerializeErrorAction.Throw:
                        default:
                            break;
                    }
                }

                throw CreateGetterException(accessor, i, rowNumber, ex);
            }
        }

        // Validate extracted values before writing
        if (writerOptions.ValidationMode == ValidationMode.Strict)
        {
            List<ValidationError>? validationErrors = null;
            for (int i = 0; i < accessors.Length; i++)
            {
                var accessor = accessors[i];
                if (accessor.Validation is { HasAnyRule: true } rules)
                {
                    validationErrors ??= [];
                    rules.Validate(valuesBuffer[i], accessor.MemberName, rowNumber, i, validationErrors, writerOptions.Culture);
                }
            }

            if (validationErrors is { Count: > 0 })
                throw new ValidationException(validationErrors);
        }

        writer.WriteRowWithFormats(valuesBuffer, formatsBuffer);
    }

    private ValueTask WriteRecordInternalAsync(CsvAsyncStreamWriter writer, T record, int rowNumber, CancellationToken cancellationToken)
    {
        if (record is null)
        {
            // Write empty row for null record
            return writer.EndRowAsync(cancellationToken);
        }

        return directWriter is not null
            ? WriteRecordDirectAsync(directWriter, writer, record, rowNumber, cancellationToken)
            : WriteRecordFromAccessorsAsync(writer, record, rowNumber, cancellationToken);
    }

    private async ValueTask WriteRecordFromAccessorsAsync(CsvAsyncStreamWriter writer, [DisallowNull] T record, int rowNumber, CancellationToken cancellationToken)
    {
        // Use pre-allocated buffers instead of allocating per-record
        for (int i = 0; i < accessors.Length; i++)
        {
            var accessor = accessors[i];
            try
            {
                valuesBuffer[i] = accessor.GetValue(record);
            }
            catch (Exception ex)
            {
                // Check if there's an error handler
                if (writerOptions.OnSerializeError is not null)
                {
                    var context = new CsvSerializeErrorContext
                    {
                        Row = rowNumber,
                        Column = i + 1,
                        MemberName = accessor.MemberName,
                        SourceType = typeof(T),
                        Value = null, // Value unavailable since getter failed
                        Exception = ex
                    };

                    var action = writerOptions.OnSerializeError(context);
                    switch (action)
                    {
                        case SerializeErrorAction.SkipRow:
                            return; // Don't write this row at all
                        case SerializeErrorAction.WriteNull:
                            valuesBuffer[i] = null; // Will be written as NullValue
                            continue;
                        case SerializeErrorAction.Throw:
                        default:
                            break;
                    }
                }

                throw CreateGetterException(accessor, i, rowNumber, ex);
            }
        }

        // Validate extracted values before writing
        if (writerOptions.ValidationMode == ValidationMode.Strict)
        {
            List<ValidationError>? validationErrors = null;
            for (int i = 0; i < accessors.Length; i++)
            {
                var accessor = accessors[i];
                if (accessor.Validation is { HasAnyRule: true } rules)
                {
                    validationErrors ??= [];
                    rules.Validate(valuesBuffer[i], accessor.MemberName, rowNumber, i, validationErrors, writerOptions.Culture);
                }
            }

            if (validationErrors is { Count: > 0 })
                throw new ValidationException(validationErrors);
        }

        await writer.WriteRowWithFormatsAsync(valuesBuffer, formatsBuffer, cancellationToken).ConfigureAwait(false);
    }

    private void WriteHeaderRow(CsvStreamWriter writer)
    {
        writer.WriteRow(headerBuffer);
    }
}
