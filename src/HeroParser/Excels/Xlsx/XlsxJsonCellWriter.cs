using System.Globalization;
using System.Text.Json;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Writes <see cref="JsonElement"/> values into an <see cref="XlsxWriter.SheetWriter"/>
/// while preserving lossless IEEE 754 precision for numbers representable in Excel.
/// </summary>
internal readonly struct XlsxJsonCellWriter
{
    private const long MAX_EXCEL_EXACT_INTEGER = 999_999_999_999_999L;
    private const double MIN_NORMAL_DOUBLE = 2.2250738585072014e-308;

    private readonly XlsxWriter.SheetWriter sheetWriter;

    /// <summary>Initialises a writer targeting the specified worksheet writer.</summary>
    public XlsxJsonCellWriter(XlsxWriter.SheetWriter sheetWriter)
    {
        ArgumentNullException.ThrowIfNull(sheetWriter);
        this.sheetWriter = sheetWriter;
    }

    /// <summary>Writes a JSON cell value to <paramref name="columnIndex"/> (1-based).</summary>
    public void WriteCell(int columnIndex, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when TryGetLosslessExcelNumber(value, out double num):
                sheetWriter.WriteCellNumber(columnIndex, num);
                break;
            case JsonValueKind.True:
                sheetWriter.WriteCellBoolean(columnIndex, true);
                break;
            case JsonValueKind.False:
                sheetWriter.WriteCellBoolean(columnIndex, false);
                break;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                sheetWriter.WriteCellEmpty(columnIndex);
                break;
            case JsonValueKind.String:
                sheetWriter.WriteCellString(columnIndex, value.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Object:
            case JsonValueKind.Array:
            case JsonValueKind.Number:
            default:
                sheetWriter.WriteCellString(columnIndex, value.GetRawText());
                break;
        }
    }

    /// <summary>
    /// Extracts a <see cref="double"/> only when Excel stores it without precision loss or negative-zero loss.
    /// </summary>
    internal static bool TryGetLosslessExcelNumber(JsonElement value, out double number)
    {
        string raw = value.GetRawText();
        if (!raw.AsSpan().ContainsAny('.', 'e', 'E'))
        {
            if (!(raw.Length >= 2 && raw[0] == '-' && raw[1] == '0') &&
                value.TryGetInt64(out long intVal) &&
                intVal is >= -MAX_EXCEL_EXACT_INTEGER and <= MAX_EXCEL_EXACT_INTEGER)
            {
                number = intVal;
                return true;
            }

            number = 0;
            return false;
        }

        if (!value.TryGetDouble(out double d) || !double.IsFinite(d))
        {
            number = 0;
            return false;
        }

        if (d != 0d && Math.Abs(d) < MIN_NORMAL_DOUBLE)
        {
            number = 0;
            return false;
        }

        Span<char> formatted = stackalloc char[64];
        if (!d.TryFormat(formatted, out int written, provider: CultureInfo.InvariantCulture))
        {
            number = 0;
            return false;
        }

        Span<char> rawSig = stackalloc char[15];
        Span<char> fmtSig = stackalloc char[15];
        if (!TryCanonicalizeDecimalNumber(raw.AsSpan(), rawSig, out int rawSigLen, out long rawExp10, out bool rawIsZero, out bool rawIsNeg) ||
            !TryCanonicalizeDecimalNumber(formatted[..written], fmtSig, out int fmtSigLen, out long fmtExp10, out bool fmtIsZero, out bool fmtIsNeg))
        {
            number = 0;
            return false;
        }

        if (rawIsZero != fmtIsZero || rawIsNeg != fmtIsNeg)
        {
            number = 0;
            return false;
        }

        if (!rawIsZero && (rawExp10 != fmtExp10 || !rawSig[..rawSigLen].SequenceEqual(fmtSig[..fmtSigLen])))
        {
            number = 0;
            return false;
        }

        number = d;
        return true;
    }

    internal static bool TryCanonicalizeDecimalNumber(
        ReadOnlySpan<char> text,
        Span<char> sigDigits,
        out int sigLen,
        out long exp10,
        out bool isZero,
        out bool isNegative)
    {
        sigLen = 0;
        exp10 = 0;
        isZero = false;
        isNegative = false;

        if (text.IsEmpty)
            return false;

        int i = 0;
        if (text[i] == '-')
        {
            isNegative = true;
            i++;
        }
        else if (text[i] == '+')
        {
            i++;
        }

        bool seenDot = false;
        bool anyDigit = false;
        int firstNonZeroIdx = -1;
        int digitsBeforeDot = 0;
        int totalDigits = 0;
        int pendingZeros = 0;

        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c is 'e' or 'E')
            {
                i++;
                break;
            }

            if (c == '.')
            {
                if (seenDot)
                    return false;
                seenDot = true;
                continue;
            }

            if (c < '0' || c > '9')
                return false;

            anyDigit = true;
            if (!seenDot)
                digitsBeforeDot++;

            if (firstNonZeroIdx < 0)
            {
                if (c != '0')
                {
                    if (sigDigits.Length == 0)
                        return false;
                    firstNonZeroIdx = totalDigits;
                    sigDigits[0] = c;
                    sigLen = 1;
                }
            }
            else if (c == '0')
            {
                pendingZeros++;
            }
            else
            {
                if (sigLen + pendingZeros + 1 > sigDigits.Length)
                    return false;
                for (int z = 0; z < pendingZeros; z++)
                    sigDigits[sigLen++] = '0';
                pendingZeros = 0;
                sigDigits[sigLen++] = c;
            }

            totalDigits++;
        }

        if (!anyDigit)
            return false;

        long explicitExp = 0;
        if (i < text.Length)
        {
            if (!long.TryParse(text[i..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out explicitExp))
                return false;
        }
        else if (text[^1] is 'e' or 'E')
        {
            return false;
        }

        if (firstNonZeroIdx < 0)
        {
            isZero = true;
            sigLen = 0;
            exp10 = 0;
            return true;
        }

        long baseExp = (long)digitsBeforeDot - 1 - firstNonZeroIdx;
        try
        {
            exp10 = checked(baseExp + explicitExp);
        }
        catch (OverflowException)
        {
            return false;
        }

        return true;
    }
}
