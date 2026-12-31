using HeroParser.Validation;

namespace HeroParser.FixedWidths.Writing;

public sealed partial class FixedWidthRecordWriter<T>
{
    // The generated writer, or null when it cannot reproduce what the property accessors write.
    private IFixedWidthSourceWriter<T>? directWriter;

    // Ranges of numbers are checked while they are written, without boxing them. The other rules are checked before.
    private FixedWidthFieldRange[]? ranges;
    private int[] otherRules = [];

    // Reused for every record; taken out while in use, so that concurrent writes do not share it.
    private List<ValidationError>? spareErrors;

    /// <summary>
    /// Lets the generated writer write the records where it can. Only for a writer whose fields come from the
    /// record's attributes: fields from a map or from custom templates can differ from what the generated writer writes.
    /// </summary>
    internal FixedWidthRecordWriter<T> PreferGeneratedWriter()
    {
        directWriter = SelectDirectWriter();
        if (directWriter is not null && options.ValidationMode == ValidationMode.Strict)
            SplitRules();
        return this;
    }

    private void SplitRules()
    {
        var checkedOnWriting = new List<FixedWidthFieldRange>();
        var checkedBefore = new List<int>();
        for (int i = 0; i < fields.Length; i++)
        {
            ref readonly var field = ref fields[i];
            if (field.Validation is not { HasAnyRule: true } rules)
                continue;

            if (FixedWidthFieldRange.Supports(field.PropertyType) && rules.GetUnboxedRangeCheck(field.PropertyType) is { } range)
                checkedOnWriting.Add(new FixedWidthFieldRange(field.Start, range));
            else
                checkedBefore.Add(i);
        }

        ranges = checkedOnWriting.Count > 0 ? [.. checkedOnWriting] : null;
        otherRules = [.. checkedBefore];
    }

    /// <summary>
    /// Returns the generated writer if its output is the same as that of the property accessors
    /// under the current options; otherwise returns <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The generated writer ignores enum formats, pads fields that have no padding character with <see cref="FixedWidthWriteOptions.DefaultPadChar"/> instead of a space,
    /// and formats by the declared type of a property rather than by the type of its value.
    /// </remarks>
    private IFixedWidthSourceWriter<T>? SelectDirectWriter()
    {
        foreach (var field in fields)
        {
            var type = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
            if ((type.IsEnum && field.Format is not null) ||
                (field.UsesFallbackPadding && options.DefaultPadChar != ' ') ||
                !(type.IsValueType || type == typeof(string) || type == typeof(Uri) || type == typeof(byte[])))
            {
                return null;
            }
        }

        return FixedWidthRecordWriterFactory.TryGetDirectWriter<T>(out var generated) ? generated : null;
    }

    /// <summary>
    /// Writes a record with the generated writer. Returns <see langword="false"/>, with nothing written, for a record
    /// that breaks a rule or fails to format: the accessors then write it again and report the problem field by field.
    /// </summary>
    private bool TryWriteRecordDirect(IFixedWidthSourceWriter<T> generated, FixedWidthStreamWriter writer, T record, int rowNumber)
    {
        if (otherRules.Length > 0 && !PassesOtherRules(record, rowNumber))
            return false;

        writer.BeginRecord(RecordLength, ranges);
        bool succeeded = false;
        try
        {
            generated.WriteRecord(writer, record, options);
            succeeded = true;
        }
        catch (Exception)
        {
            // The accessors report it, with the field it belongs to.
        }

        return writer.EndRecord(succeeded);
    }

    // Reads only the fields that have such rules. A getter that fails here fails again in the accessors.
    private bool PassesOtherRules(T record, int rowNumber)
    {
        var errors = Interlocked.Exchange(ref spareErrors, null) ?? [];
        try
        {
            foreach (int i in otherRules)
            {
                ref readonly var field = ref fields[i];
                if (field.Validation!.Validate(field.GetValue(record), field.Name, rowNumber, i, errors, options.Culture))
                    return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            errors.Clear();
            spareErrors = errors;
        }
    }
}
