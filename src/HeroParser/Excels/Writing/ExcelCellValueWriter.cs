using System.Globalization;
using System.Numerics;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Internal;

namespace HeroParser.Excels.Writing;

/// <summary>
/// Serializes typed CLR cell values to an <see cref="XlsxWriter.SheetWriter"/> according to <see cref="ExcelWriteOptions"/>.
/// </summary>
internal readonly struct ExcelCellValueWriter
{
    private static readonly DateTime excelFirstExactSerialDateTime = new(1900, 3, 1);
    internal static readonly DateOnly ExcelFirstExactSerialDateOnly = new(1900, 3, 1);

    internal static bool IsExcelNumericDouble(double value)
        => double.IsNormal(value) || BitConverter.DoubleToInt64Bits(value) is 0L or long.MinValue;

    internal static bool RequiresTextDateTimeFallback(DateTime value)
        => value < excelFirstExactSerialDateTime || value.Ticks % TimeSpan.TicksPerSecond != 0;

    internal void WriteCellValue(
        XlsxWriter.SheetWriter sheetWriter,
        int columnIndex,
        object? value,
        string? format,
        ExcelWriteOptions options,
        int? styleIndex)
    {
        if (value is null)
        {
            sheetWriter.WriteCellEmpty(columnIndex, styleIndex);
            return;
        }

        var culture = options.Culture ?? CultureInfo.InvariantCulture;

        switch (value)
        {
            case string s:
                if (s.Length == 0 || s == options.NullValue)
                    sheetWriter.WriteCellEmpty(columnIndex, styleIndex);
                else
                    sheetWriter.WriteCellString(columnIndex, s, styleIndex);
                return;

            case bool b:
                if (format is not null)
                    sheetWriter.WriteCellString(columnIndex, b.ToString(culture), styleIndex);
                else
                    sheetWriter.WriteCellBoolean(columnIndex, b, styleIndex);
                return;

            case DateTime dt:
                if (format is not null || options.DateTimeFormat is not null)
                    WriteCellSpanFormattable(sheetWriter, columnIndex, dt, format ?? options.DateTimeFormat, culture, styleIndex);
                else if (RequiresTextDateTimeFallback(dt))
                    WriteCellSpanFormattable(sheetWriter, columnIndex, dt, "yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture, styleIndex);
                else
                    sheetWriter.WriteCellDate(columnIndex, dt, styleIndex);
                return;

            case DateTimeOffset dto:
                // Default to ISO 8601 round-trip format ("O") to preserve UTC offset.
                // When an explicit format is provided, use that instead.
                WriteCellSpanFormattable(sheetWriter, columnIndex, dto, format ?? options.DateTimeFormat ?? "O", culture, styleIndex);
                return;

            case DateOnly d:
                {
                    if (format is not null || options.DateOnlyFormat is not null)
                        WriteCellSpanFormattable(sheetWriter, columnIndex, d, format ?? options.DateOnlyFormat, culture, styleIndex);
                    else if (d < ExcelFirstExactSerialDateOnly)
                        WriteCellSpanFormattable(sheetWriter, columnIndex, d, "yyyy-MM-dd", CultureInfo.InvariantCulture, styleIndex);
                    else
                        sheetWriter.WriteCellDate(columnIndex, d.ToDateTime(TimeOnly.MinValue), styleIndex);
                }
                return;

            case TimeOnly t:
                WriteCellSpanFormattable(sheetWriter, columnIndex, t, format ?? options.TimeOnlyFormat ?? (t.Ticks % TimeSpan.TicksPerSecond == 0 ? "HH:mm:ss" : "O"), culture, styleIndex);
                return;

            case TimeSpan ts:
                WriteCellSpanFormattable(sheetWriter, columnIndex, ts, format ?? options.TimeSpanFormat ?? "c", culture, styleIndex);
                return;

            case char ch:
                {
                    Span<char> chBuf = [ch];
                    sheetWriter.WriteCellLiteralString(columnIndex, chBuf, styleIndex);
                }
                return;

            case Half half:
                if (format is not null || options.NumberFormat is not null)
                {
                    WriteCellSpanFormattable(sheetWriter, columnIndex, half, format ?? options.NumberFormat, culture, styleIndex);
                }
                else
                {
                    double halfDouble = (double)half;
                    if (double.IsFinite(halfDouble))
                        sheetWriter.WriteCellNumber(columnIndex, halfDouble, styleIndex);
                    else
                        WriteCellSpanFormattable(sheetWriter, columnIndex, half, format: null, culture, styleIndex);
                }
                return;

            case Int128 i128:
                WriteCellSpanFormattable(sheetWriter, columnIndex, i128, format ?? options.NumberFormat, culture, styleIndex);
                return;

            case UInt128 u128:
                WriteCellSpanFormattable(sheetWriter, columnIndex, u128, format ?? options.NumberFormat, culture, styleIndex);
                return;

            case BigInteger bi:
                WriteCellSpanFormattable(sheetWriter, columnIndex, bi, format ?? options.NumberFormat, culture, styleIndex);
                return;

            case Uri uri:
                sheetWriter.WriteCellString(columnIndex, uri.OriginalString, styleIndex);
                return;

            case byte[] bytes:
                sheetWriter.WriteCellLiteralString(
                    columnIndex,
                    bytes.Length == 0 ? Utf8SpanParser.EMPTY_BASE64_TOKEN : Convert.ToBase64String(bytes),
                    styleIndex);
                return;

            case Guid g:
                WriteCellSpanFormattable(sheetWriter, columnIndex, g, format: null, culture, styleIndex);
                return;

            case int i:
                WriteNumericCell(sheetWriter, columnIndex, i, format, options, culture, styleIndex);
                return;
            case long l:
                if (format is not null || options.NumberFormat is not null)
                    WriteCellSpanFormattable(sheetWriter, columnIndex, l, format ?? options.NumberFormat, culture, styleIndex);
                else if (l is < -999_999_999_999_999L or > 999_999_999_999_999L)
                    WriteCellSpanFormattable(sheetWriter, columnIndex, l, format: null, CultureInfo.InvariantCulture, styleIndex);
                else
                    sheetWriter.WriteCellNumber(columnIndex, l, styleIndex);
                return;
            case short s16:
                WriteNumericCell(sheetWriter, columnIndex, s16, format, options, culture, styleIndex);
                return;
            case byte b8:
                WriteNumericCell(sheetWriter, columnIndex, b8, format, options, culture, styleIndex);
                return;
            case uint u:
                WriteNumericCell(sheetWriter, columnIndex, u, format, options, culture, styleIndex);
                return;
            case ulong ul:
                if (format is not null || options.NumberFormat is not null)
                    WriteCellSpanFormattable(sheetWriter, columnIndex, ul, format ?? options.NumberFormat, culture, styleIndex);
                else if (ul > 999_999_999_999_999UL)
                    WriteCellSpanFormattable(sheetWriter, columnIndex, ul, format: null, CultureInfo.InvariantCulture, styleIndex);
                else
                    sheetWriter.WriteCellNumber(columnIndex, ul, styleIndex);
                return;
            case ushort u16:
                WriteNumericCell(sheetWriter, columnIndex, u16, format, options, culture, styleIndex);
                return;
            case sbyte sb8:
                WriteNumericCell(sheetWriter, columnIndex, sb8, format, options, culture, styleIndex);
                return;
            case double d:
                WriteNumericCell(sheetWriter, columnIndex, d, format, options, culture, styleIndex);
                return;
            case float f:
                WriteNumericCell(sheetWriter, columnIndex, f, format, options, culture, styleIndex);
                return;

            case decimal dec:
                // Always write decimal as string to preserve full precision (double cast loses >15 significant digits)
                WriteCellSpanFormattable(sheetWriter, columnIndex, dec, format ?? options.NumberFormat, culture, styleIndex);
                return;

            default:
                // Fallback: use ISpanFormattable / IFormattable if format specified, otherwise ToString
                if (value is ISpanFormattable spanFormattable)
                    WriteCellSpanFormattable(sheetWriter, columnIndex, spanFormattable, format, culture, styleIndex);
                else if (format is not null && value is IFormattable formattable)
                    sheetWriter.WriteCellString(columnIndex, formattable.ToString(format, culture), styleIndex);
                else
                {
                    var str = value.ToString();
                    if (str is null || str.Length == 0)
                        sheetWriter.WriteCellEmpty(columnIndex, styleIndex);
                    else
                        sheetWriter.WriteCellString(columnIndex, str, styleIndex);
                }
                return;
        }
    }

    private static void WriteNumericCell<TNum>(
        XlsxWriter.SheetWriter sheetWriter,
        int columnIndex,
        TNum value,
        string? format,
        ExcelWriteOptions options,
        CultureInfo culture,
        int? styleIndex)
        where TNum : INumber<TNum>
    {
        if (format is not null || options.NumberFormat is not null)
        {
            WriteCellSpanFormattable(sheetWriter, columnIndex, value, format ?? options.NumberFormat, culture, styleIndex);
            return;
        }

        double num = double.CreateChecked(value);
        if (IsExcelNumericDouble(num))
            sheetWriter.WriteCellNumber(columnIndex, num, styleIndex);
        else
            WriteCellSpanFormattable(sheetWriter, columnIndex, value, format: null, culture, styleIndex);
    }

    internal static void WriteCellSpanFormattable<TValue>(
        XlsxWriter.SheetWriter sheetWriter,
        int columnIndex,
        TValue value,
        string? format,
        CultureInfo culture,
        int? styleIndex = null)
        where TValue : ISpanFormattable
    {
        Span<char> tmp = stackalloc char[128];
        if (value.TryFormat(tmp, out int written, format, culture))
            sheetWriter.WriteCellString(columnIndex, tmp[..written], styleIndex);
        else
            sheetWriter.WriteCellString(columnIndex, ((IFormattable)value).ToString(format, culture), styleIndex);
    }
}
