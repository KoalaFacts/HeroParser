using System.Runtime.CompilerServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.Validation;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvRecordWriter<T>
{
    // The generated writer, or null when it cannot reproduce what the property accessors write.
    private ICsvSourceWriter<T>? directWriter;
    // The same writer when it can write whole rows, which it does without checking ranges.
    private ICsvPlainRowWriter<T>? plainRowWriter;
    // Rules on numbers are checked while they are written, without boxing them. The other rules are checked before.
    private NumericRangeCheck?[]? ranges;
    private bool hasOtherRules;
    private readonly List<ValidationError> validationErrors = [];

    /// <summary>
    /// Lets the generated writer write the records where it can. Only for a writer whose columns come from the
    /// source generator: columns from a map or from custom templates can differ from what the generated writer writes.
    /// </summary>
    internal CsvRecordWriter<T> PreferGeneratedWriter()
    {
        directWriter = SelectDirectWriter();
        if (directWriter is not null && writerOptions.ValidationMode == ValidationMode.Strict)
        {
            hasOtherRules = accessors.Any(accessor => accessor is { Validation.HasAnyRule: true, Range: null });
            if (accessors.Any(accessor => accessor.Range is not null))
                ranges = [.. accessors.Select(accessor => accessor.Range)];
        }

        plainRowWriter = ranges is null ? directWriter as ICsvPlainRowWriter<T> : null;
        return this;
    }

    /// <summary>
    /// Returns the generated writer if its output is the same as that of the property accessors
    /// under the current options; otherwise returns <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The generated writer ignores enum formats, and checks the column limit field by field. For everything else
    /// <see cref="CsvStreamWriter.BeginRecord"/> makes it follow the options.
    /// </remarks>
    private ICsvSourceWriter<T>? SelectDirectWriter()
    {
        if (writerOptions.MaxColumnCount < accessors.Length)
            return null;

        foreach (var accessor in accessors)
        {
            if (accessor.IsFormattedEnum)
                return null;
        }

        return CsvRecordWriterFactory.GetDirectWriter<T>();
    }

    private void WriteRecordDirect(ICsvSourceWriter<T> generated, CsvStreamWriter writer, T record, int rowNumber)
    {
        // The accessors write the failing records, because they know the member and call the error handler.
        if (hasOtherRules && !PassesOtherRules(record))
        {
            WriteRecordFromAccessors(writer, record, rowNumber);
            return;
        }

        if (plainRowWriter is not null && TryWritePlain(plainRowWriter, writer, new ReadOnlySpan<T>(in record)) > 0)
            return;

        WriteRecordInParts(generated, writer, record, rowNumber);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteRecordInParts(ICsvSourceWriter<T> generated, CsvStreamWriter writer, T record, int rowNumber)
    {
        bool failed = false;
        var rowStart = writer.MarkRow();
        writer.BeginRecord(ranges);
        try
        {
            generated.WriteRecord(writer, record);
            if (writer.IsOutOfRange)
            {
                writer.DiscardRow(rowStart);
                failed = true;
            }
        }
        catch (Exception ex) when (ex is not CsvException || writerOptions.OnSerializeError is not null)
        {
            writer.DiscardRow(rowStart);
            if (writerOptions.OnSerializeError is null)
            {
                ThrowIfGetterFails(record, rowNumber);
                throw;
            }

            failed = true;
        }
        finally
        {
            writer.EndRecord();
        }

        if (failed)
            WriteRecordFromAccessors(writer, record, rowNumber);
    }

    // Reads only the members that have rules. A getter that fails also makes the record invalid here.
    private bool PassesOtherRules(T record)
    {
        foreach (var accessor in accessors)
        {
            if (accessor.Range is not null || accessor.Validation is not { HasAnyRule: true } rules)
                continue;

            try
            {
                if (rules.Validate(accessor.GetValue(record!), accessor.MemberName, 0, 0, validationErrors, writerOptions.Culture))
                    return false;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                validationErrors.Clear();
            }
        }

        return true;
    }

    // The generated writer does not say which member failed, so read the members again to find it.
    private void ThrowIfGetterFails(T record, int rowNumber)
    {
        for (int i = 0; i < accessors.Length; i++)
        {
            try
            {
                _ = accessors[i].GetValue(record!);
            }
            catch (Exception ex)
            {
                throw CreateGetterException(accessors[i], i, rowNumber, ex);
            }
        }
    }

    private static CsvException CreateGetterException(PropertyAccessor accessor, int index, int rowNumber, Exception ex)
        => new(
            CsvErrorCode.ParseError,
            $"Row {rowNumber}, Column {index + 1}: Failed to get value for member '{accessor.MemberName}': {ex.Message}",
            ex);
}
