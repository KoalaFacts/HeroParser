using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HeroParser.Htbs.Records;
using HeroParser.Validation;

namespace HeroParser.Htbs.Reading;

public sealed partial class HtbRecordReader<T>
{
    [RequiresUnreferencedCode("Validation using attributes requires reflection.")]
    private void ValidateWithAttributes(T record, HtbRecordBinder<T> refBinder)
    {
        int colCount = Schema!.Columns.Count;
        for (int i = 0; i < colCount; i++)
        {
            var col = Schema.Columns[i];
            if (col.Property == null)
                continue;

            var column = refBinder.GetColumn(i)!;
            var validate = column.Validation;
            if (validate == null)
                continue;

            object? val = refBinder.GetValue(record, i);

            // 1. NotNull validation
            if (validate.NotNull && val == null)
            {
                throw new HtbException(HtbErrorCode.DeserializationError, $"Property '{col.Property.Name}' violated validation constraint: value cannot be null.");
            }

            if (val != null)
            {
                // 2. NotEmpty validation
                if (validate.NotEmpty && val is string s && string.IsNullOrWhiteSpace(s))
                {
                    throw new HtbException(HtbErrorCode.DeserializationError, $"Property '{col.Property.Name}' violated validation constraint: value cannot be empty.");
                }

                // 3. MinLength validation
                if (validate.MinLength > 0 && val is string sMin && sMin.Length < validate.MinLength)
                {
                    throw new HtbException(HtbErrorCode.DeserializationError, string.Create(CultureInfo.InvariantCulture, $"Property '{col.Property.Name}' violated validation constraint: length must be at least {validate.MinLength}."));
                }

                // 4. MaxLength validation
                if (validate.MaxLength > 0 && val is string sMax && sMax.Length > validate.MaxLength)
                {
                    throw new HtbException(HtbErrorCode.DeserializationError, string.Create(CultureInfo.InvariantCulture, $"Property '{col.Property.Name}' violated validation constraint: length cannot exceed {validate.MaxLength}."));
                }

                // 5 & 6. RangeMin / RangeMax validation
                // A value that is not a number (e.g. an empty or non-numeric string) is not range-checked,
                // as in the CSV, Fixed-Width and write-side validation runners.
                var rangeCheck = new NumericRangeCheck(
                    double.IsNaN(validate.RangeMin) ? null : validate.RangeMin,
                    double.IsNaN(validate.RangeMax) ? null : validate.RangeMax);
                if (rangeCheck.HasRange &&
                    rangeCheck.TryEvaluate(val, CultureInfo.InvariantCulture, out bool belowMin, out bool aboveMax, out string formattedValue))
                {
                    if (belowMin)
                    {
                        throw new HtbException(HtbErrorCode.DeserializationError, string.Create(CultureInfo.InvariantCulture, $"Property '{col.Property.Name}' violated validation constraint: value {formattedValue} must be at least {validate.RangeMin}."));
                    }

                    if (aboveMax)
                    {
                        throw new HtbException(HtbErrorCode.DeserializationError, string.Create(CultureInfo.InvariantCulture, $"Property '{col.Property.Name}' violated validation constraint: value {formattedValue} cannot exceed {validate.RangeMax}."));
                    }
                }

                // 7. Pattern validation
                if (!string.IsNullOrEmpty(validate.Pattern) && val is string sPat)
                {
                    if (!column.GetPattern(validate).IsMatch(sPat))
                    {
                        throw new HtbException(HtbErrorCode.DeserializationError, $"Property '{col.Property.Name}' violated validation constraint: value must match pattern '{validate.Pattern}'.");
                    }
                }
            }
        }
    }
}
