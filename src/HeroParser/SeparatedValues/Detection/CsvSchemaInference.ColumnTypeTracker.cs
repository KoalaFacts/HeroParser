using System.Globalization;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Streaming;

namespace HeroParser.SeparatedValues.Detection;

public static partial class CsvSchemaInference
{
    private sealed class ColumnTypeTracker(bool distinguishTemporalTypes, bool requireLosslessNumericFormatting)
    {
        private bool hasIntegers;
        private bool hasLongs;
        private bool hasDecimals;
        private bool hasBooleans;
        private bool hasDateTimes;
        private bool hasDateOnly;
        private bool hasTimeOnly;
        private bool hasTimeOnlyNonTimeSpan;
        private bool hasDateTimeOffsets;
        private bool hasTimeSpan;
        private bool hasGuids;
        private bool hasStrings;
        private int nonEmptyCount;

        public bool HasNulls { get; set; }
        public int MaxLength { get; private set; }

        public void Observe(string value)
        {
            if (value.Length > MaxLength)
                MaxLength = value.Length;

            if (string.IsNullOrEmpty(value))
            {
                HasNulls = true;
                return;
            }

            nonEmptyCount++;

            // Try types from most specific to least
            if (bool.TryParse(value, out _))
            {
                hasBooleans = true;
                return;
            }

            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInt))
            {
                if (!requireLosslessNumericFormatting || FormatsLosslessly(parsedInt, value))
                    hasIntegers = true;
                else
                    hasStrings = true;
                return;
            }

            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLong))
            {
                if (!requireLosslessNumericFormatting || FormatsLosslessly(parsedLong, value))
                    hasLongs = true;
                else
                    hasStrings = true;
                return;
            }

            if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedDecimal))
            {
                if (!requireLosslessNumericFormatting || FormatsLosslessly(parsedDecimal, value))
                    hasDecimals = true;
                else
                    hasStrings = true;
                return;
            }

            if (Guid.TryParse(value, out _))
            {
                hasGuids = true;
                return;
            }

            if (!distinguishTemporalTypes)
            {
                if (HasCompleteDate(value.AsSpan())
                    && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                {
                    hasDateTimes = true;
                    return;
                }

                hasStrings = true;
                return;
            }

            if (!HasTimeOrOffset(value)
                && HasCompleteDate(value.AsSpan())
                && DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                hasDateOnly = true;
                return;
            }

            if (!HasDatePart(value) && TimeOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                hasTimeOnly = true;
                if (!TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out _))
                {
                    hasTimeOnlyNonTimeSpan = true;
                }
                return;
            }

            if (value.Contains(':') && TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out _))
            {
                hasTimeSpan = true;
                return;
            }

            if (HasExplicitTimeZoneOffset(value))
            {
                if (HasExplicitDateBeforeOffset(value.AsSpan())
                    && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                {
                    hasDateTimeOffsets = true;
                    return;
                }

                hasStrings = true;
                return;
            }

            if (HasCompleteDate(value.AsSpan())
                && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                hasDateTimes = true;
                return;
            }

            hasStrings = true;
        }

        private static bool FormatsLosslessly<T>(T parsed, string original) where T : ISpanFormattable
        {
            Span<char> buffer = stackalloc char[64];
            return parsed.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture)
                && buffer[..written].SequenceEqual(original.AsSpan());
        }

        internal static bool HasCompleteDate(ReadOnlySpan<char> value)
        {
            ReadOnlySpan<char> trimmed = value.Trim();
            if (trimmed.IsEmpty)
                return false;

            if (!DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out DateTime dtNoDefault)
                || !DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dtDefault)
                || dtNoDefault.Date != dtDefault.Date)
            {
                return false;
            }

            ReadOnlySpan<char> datePart = trimmed;
            for (int j = 1; j < trimmed.Length - 1; j++)
            {
                if (trimmed[j] is 'T' or 't' && char.IsAsciiDigit(trimmed[j - 1]) && char.IsAsciiDigit(trimmed[j + 1]))
                {
                    datePart = trimmed[..j];
                    break;
                }
            }

            int dateTokenCount = 0;
            bool hasExplicitYear = false;
            ReadOnlySpan<char> pendingNumericToken = default;
            int idx = 0;
            while (idx < datePart.Length)
            {
                while (idx < datePart.Length && datePart[idx] is ' ' or '\t' or '-' or '/' or '.' or ',')
                    idx++;
                if (idx >= datePart.Length)
                    break;

                int start = idx;
                while (idx < datePart.Length && datePart[idx] is not (' ' or '\t' or '-' or '/' or '.' or ','))
                    idx++;

                ReadOnlySpan<char> token = datePart[start..idx];
                if (token.Contains(':')
                    || IsMeridiemWithOptionalDigits(token))
                {
                    // A numeric token immediately preceding "AM"/"PM" is the hour (e.g. "12 PM"), not a date component.
                    if (token.Equals("AM", StringComparison.OrdinalIgnoreCase)
                        || token.Equals("PM", StringComparison.OrdinalIgnoreCase))
                    {
                        pendingNumericToken = default;
                    }
                    break;
                }

                if (IsWeekdayToken(token))
                    continue;

                if (!pendingNumericToken.IsEmpty)
                {
                    dateTokenCount++;
                    if (IsExplicitYearToken(pendingNumericToken, dtDefault.Year))
                        hasExplicitYear = true;
                    pendingNumericToken = default;
                }

                if (IsAllAsciiDigits(token))
                {
                    pendingNumericToken = token;
                }
                else
                {
                    dateTokenCount++;
                }
            }

            if (!pendingNumericToken.IsEmpty)
            {
                dateTokenCount++;
                if (IsExplicitYearToken(pendingNumericToken, dtDefault.Year))
                    hasExplicitYear = true;
            }

            return dateTokenCount >= 3 && hasExplicitYear;
        }

        private static bool IsMeridiemWithOptionalDigits(ReadOnlySpan<char> token)
        {
            if (token.Equals("AM", StringComparison.OrdinalIgnoreCase)
                || token.Equals("PM", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (token.Length > 2
                && (token.EndsWith("AM", StringComparison.OrdinalIgnoreCase)
                    || token.EndsWith("PM", StringComparison.OrdinalIgnoreCase)))
            {
                return IsAllAsciiDigits(token[..^2]);
            }

            return false;
        }

        private static bool IsWeekdayToken(ReadOnlySpan<char> token)
            => token.Equals("Monday", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Mon", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Tuesday", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Tue", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Wednesday", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Wed", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Thursday", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Thu", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Friday", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Fri", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Saturday", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Sat", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Sunday", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Sun", StringComparison.OrdinalIgnoreCase);

        private static bool IsAllAsciiDigits(ReadOnlySpan<char> token)
        {
            if (token.IsEmpty)
                return false;
            foreach (char c in token)
            {
                if (!char.IsAsciiDigit(c))
                    return false;
            }
            return true;
        }

        private static bool IsExplicitYearToken(ReadOnlySpan<char> digits, int year)
            => int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            && ((digits.Length >= 4 && parsed == year) || (digits.Length == 2 && parsed == year % 100));

        private static bool HasTimeOrOffset(string value)
        {
            if (value.Contains(':') || value.Contains('+'))
                return true;

            ReadOnlySpan<char> trimmed = value.AsSpan().TrimEnd();
            return trimmed.Length > 0 && trimmed[^1] is 'Z' or 'z';
        }

        private static bool HasDatePart(string value)
        {
            if (HasExplicitTimeZoneOffset(value))
                return true;

            foreach (char c in value)
            {
                if (c is '-' or '/' or 'T' or 't')
                    return true;
            }

            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var dt)
                && dt.Date != DateTime.MinValue;
        }

        internal static bool HasExplicitDateBeforeOffset(ReadOnlySpan<char> value)
        {
            ReadOnlySpan<char> trimmed = value.Trim();
            if (trimmed.IsEmpty)
                return false;

            ReadOnlySpan<char> core;
            if (trimmed[^1] is 'Z' or 'z')
            {
                core = trimmed[..^1];
            }
            else
            {
                int lastPlus = trimmed.LastIndexOf('+');
                if (lastPlus > 0)
                {
                    core = trimmed[..lastPlus];
                }
                else
                {
                    int lastDash = trimmed.LastIndexOf('-');
                    if (lastDash <= 0 || !trimmed[..lastDash].Contains(':'))
                        return false;

                    core = trimmed[..lastDash];
                }
            }

            core = core.TrimEnd();
            return !core.IsEmpty && HasCompleteDate(core);
        }

        private static bool HasExplicitTimeZoneOffset(string value)
        {
            ReadOnlySpan<char> trimmed = value.AsSpan().TrimEnd();
            if (trimmed.IsEmpty)
                return false;

            if (trimmed[^1] is 'Z' or 'z')
                return true;

            if (trimmed.Contains('+'))
                return true;

            int lastDash = trimmed.LastIndexOf('-');
            return lastDash > 0 && trimmed[..lastDash].Contains(':');
        }

        public CsvInferredType GetInferredType()
        {
            if (nonEmptyCount == 0)
                return CsvInferredType.String;

            // If any value is string, the whole column is string
            if (hasStrings)
                return CsvInferredType.String;

            bool hasAnyTemporal = hasDateTimes || hasDateOnly || hasTimeOnly || hasDateTimeOffsets || hasTimeSpan;

            // Boolean: only booleans
            if (hasBooleans && !hasIntegers && !hasLongs && !hasDecimals && !hasGuids && !hasAnyTemporal)
                return CsvInferredType.Boolean;

            // Guid: only guids
            if (hasGuids && !hasIntegers && !hasLongs && !hasDecimals && !hasBooleans && !hasAnyTemporal)
                return CsvInferredType.Guid;

            // Temporal hierarchy and widening
            if (hasAnyTemporal && !hasIntegers && !hasLongs && !hasDecimals && !hasBooleans && !hasGuids)
            {
                if (!distinguishTemporalTypes)
                    return CsvInferredType.DateTime;

                bool hasDates = hasDateOnly || hasDateTimes || hasDateTimeOffsets;
                if (hasTimeOnly || hasTimeSpan)
                {
                    if (hasDates)
                        return CsvInferredType.String;
                    if (hasTimeOnly && !hasTimeSpan)
                        return CsvInferredType.TimeOnly;
                    if (hasTimeSpan && (!hasTimeOnly || !hasTimeOnlyNonTimeSpan))
                        return CsvInferredType.TimeSpan;
                    return CsvInferredType.String;
                }

                if (hasDateTimeOffsets)
                    return hasDateOnly || hasDateTimes ? CsvInferredType.String : CsvInferredType.DateTimeOffset;
                if (hasDateTimes)
                    return CsvInferredType.DateTime;
                return CsvInferredType.DateOnly;
            }

            // Numeric hierarchy: int < long < decimal
            bool hasAnyNumeric = hasIntegers || hasLongs || hasDecimals;
            if (hasAnyNumeric && !hasBooleans && !hasGuids && !hasAnyTemporal)
            {
                if (hasDecimals)
                    return CsvInferredType.Decimal;
                if (hasLongs)
                    return CsvInferredType.Long;
                return CsvInferredType.Integer;
            }

            // Mixed types fall back to String
            return CsvInferredType.String;
        }
    }
}
