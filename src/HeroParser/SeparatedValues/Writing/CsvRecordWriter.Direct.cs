using HeroParser.SeparatedValues.Core;
using HeroParser.Validation;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvRecordWriter<T>
{
    // The generated writer, or null when it cannot reproduce what the property accessors write.
    private ICsvSourceWriter<T>? directWriter;

    /// <summary>
    /// Lets the generated writer write the records where it can. Only for a writer whose columns come from the
    /// source generator: columns from a map or from custom templates can differ from what the generated writer writes.
    /// </summary>
    internal CsvRecordWriter<T> PreferGeneratedWriter()
    {
        directWriter = SelectDirectWriter();
        return this;
    }

    /// <summary>
    /// Returns the generated writer if its output is the same as that of the property accessors
    /// under the current options; otherwise returns <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The generated writer writes null as an empty field, ignores <see cref="CsvWriteOptions.NumberFormat"/>
    /// and enum formats, quotes booleans under <see cref="QuoteStyle.Always"/>, checks limits field by field,
    /// and neither validates values nor reports serialize errors.
    /// </remarks>
    private ICsvSourceWriter<T>? SelectDirectWriter()
    {
        const int LONGEST_BOOLEAN = 5;

        if (writerOptions.OnSerializeError is not null ||
            !string.IsNullOrEmpty(writerOptions.NullValue) ||
            writerOptions.NumberFormat is not null ||
            writerOptions.QuoteStyle == QuoteStyle.Always ||
            writerOptions.MaxFieldSize < LONGEST_BOOLEAN ||
            writerOptions.MaxColumnCount < accessors.Length)
        {
            return null;
        }

        // The accessors write booleans without looking for characters that need quotes or protection.
        var quoting = new CsvWriterQuoting(writerOptions.Delimiter, writerOptions.Quote, writerOptions.AdditionalDangerousChars);
        if (!quoting.IsPlain("True") || !quoting.IsPlain("False"))
            return null;

        bool validates = writerOptions.ValidationMode == ValidationMode.Strict;
        foreach (var accessor in accessors)
        {
            if (accessor.IsFormattedEnum || (validates && accessor.Validation is { HasAnyRule: true }))
                return null;
        }

        return CsvRecordWriterFactory.GetDirectWriter<T>();
    }

    private void WriteRecordDirect(ICsvSourceWriter<T> generated, CsvStreamWriter writer, T record, int rowNumber)
    {
        var rowStart = writer.MarkRow();
        try
        {
            generated.WriteRecord(writer, record);
        }
        catch (Exception ex) when (ex is not CsvException)
        {
            writer.DiscardRow(rowStart);
            ThrowIfGetterFails(record, rowNumber);
            throw;
        }
    }

    private async ValueTask WriteRecordDirectAsync(
        ICsvSourceWriter<T> generated, CsvAsyncStreamWriter writer, T record, int rowNumber, CancellationToken cancellationToken)
    {
        var rowStart = writer.MarkRow();
        try
        {
            await generated.WriteRecordAsync(writer, record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not CsvException)
        {
            writer.DiscardRow(rowStart);
            if (!cancellationToken.IsCancellationRequested)
                ThrowIfGetterFails(record, rowNumber);
            throw;
        }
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
