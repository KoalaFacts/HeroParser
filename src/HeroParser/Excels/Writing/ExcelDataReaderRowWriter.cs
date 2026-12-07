using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Internal;

namespace HeroParser.Excels.Writing;

/// <summary>
/// Writes rows directly from an <see cref="IDataRecord"/> or <see cref="DbDataReader"/> to an <see cref="XlsxWriter.SheetWriter"/>.
/// </summary>
internal readonly struct ExcelDataReaderRowWriter
{
    internal void WriteRow(
        IDataRecord reader,
        XlsxWriter.SheetWriter sheetWriter,
        int fieldCount,
        int rowNumber,
        ExcelWriteOptions options,
        DataReaderColumnPlan plan)
    {
        sheetWriter.StartRow(rowNumber);
        for (int i = 0; i < fieldCount; i++)
        {
            int colIndex = i + 1;
            DataReaderColumnKind kind = plan[i];
            if (kind is not (DataReaderColumnKind.String or DataReaderColumnKind.Object) && reader.IsDBNull(i))
            {
                if (string.IsNullOrEmpty(options.NullValue))
                    sheetWriter.WriteCellEmpty(colIndex);
                else
                    sheetWriter.WriteCellString(colIndex, options.NullValue);
                continue;
            }

            switch (kind)
            {
                case DataReaderColumnKind.String:
                    {
                        object? raw = reader.GetValue(i);
                        if (raw is null or DBNull)
                        {
                            if (string.IsNullOrEmpty(options.NullValue))
                                sheetWriter.WriteCellEmpty(colIndex);
                            else
                                sheetWriter.WriteCellString(colIndex, options.NullValue);
                        }
                        else if (raw is string str)
                        {
                            sheetWriter.WriteCellString(colIndex, str);
                        }
                        else
                        {
                            WriteCellValue(sheetWriter, colIndex, raw, options);
                        }
                    }
                    break;
                case DataReaderColumnKind.Object:
                    WriteCellValue(sheetWriter, colIndex, reader.GetValue(i), options);
                    break;
                case DataReaderColumnKind.Boolean:
                    sheetWriter.WriteCellBoolean(colIndex, reader.GetBoolean(i));
                    break;
                case DataReaderColumnKind.Int32:
                    if (options.NumberFormat is not null)
                        ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, reader.GetInt32(i), options.NumberFormat, options.Culture);
                    else
                        sheetWriter.WriteCellNumber(colIndex, reader.GetInt32(i));
                    break;
                case DataReaderColumnKind.Int16:
                    if (options.NumberFormat is not null)
                        ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, reader.GetInt16(i), options.NumberFormat, options.Culture);
                    else
                        sheetWriter.WriteCellNumber(colIndex, reader.GetInt16(i));
                    break;
                case DataReaderColumnKind.Byte:
                    if (options.NumberFormat is not null)
                        ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, reader.GetByte(i), options.NumberFormat, options.Culture);
                    else
                        sheetWriter.WriteCellNumber(colIndex, reader.GetByte(i));
                    break;
                case DataReaderColumnKind.Int64:
                    {
                        long l = reader.GetInt64(i);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, l, options.NumberFormat, options.Culture);
                        else if (l is < -999_999_999_999_999L or > 999_999_999_999_999L)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, l, format: null, CultureInfo.InvariantCulture);
                        else
                            sheetWriter.WriteCellNumber(colIndex, l);
                    }
                    break;
                case DataReaderColumnKind.Single:
                    {
                        float f = reader.GetFloat(i);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, f, options.NumberFormat, options.Culture);
                        else if (ExcelCellValueWriter.IsExcelNumericDouble(f))
                            sheetWriter.WriteCellNumber(colIndex, f);
                        else
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, f, format: null, options.Culture);
                    }
                    break;
                case DataReaderColumnKind.Double:
                    {
                        double d = reader.GetDouble(i);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, d, options.NumberFormat, options.Culture);
                        else if (ExcelCellValueWriter.IsExcelNumericDouble(d))
                            sheetWriter.WriteCellNumber(colIndex, d);
                        else
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, d, format: null, options.Culture);
                    }
                    break;
                case DataReaderColumnKind.Decimal:
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, reader.GetDecimal(i), options.NumberFormat, options.Culture);
                    break;
                case DataReaderColumnKind.DateTime:
                    {
                        DateTime dt = reader.GetDateTime(i);
                        if (options.DateTimeFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, dt, options.DateTimeFormat, options.Culture);
                        else if (ExcelCellValueWriter.RequiresTextDateTimeFallback(dt))
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, dt, "yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
                        else
                            sheetWriter.WriteCellDate(colIndex, dt);
                    }
                    break;
                case DataReaderColumnKind.Guid:
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, reader.GetGuid(i), format: null, options.Culture);
                    break;
                case DataReaderColumnKind.Char:
                    WriteCharCell(sheetWriter, colIndex, reader.GetChar(i));
                    break;
                default:
                    break;
            }
        }
        sheetWriter.EndRow();
    }

    internal async Task WriteRowAsync(
        DbDataReader reader,
        XlsxWriter.SheetWriter sheetWriter,
        int fieldCount,
        int rowNumber,
        ExcelWriteOptions options,
        DataReaderColumnPlan plan,
        CancellationToken cancellationToken)
    {
        sheetWriter.StartRow(rowNumber);
        for (int i = 0; i < fieldCount; i++)
        {
            int colIndex = i + 1;
            if (await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(options.NullValue))
                    sheetWriter.WriteCellEmpty(colIndex);
                else
                    sheetWriter.WriteCellString(colIndex, options.NullValue);
                continue;
            }

            switch (plan[i])
            {
                case DataReaderColumnKind.String:
                    {
                        string? str = await reader.GetFieldValueAsync<string?>(i, cancellationToken).ConfigureAwait(false);
                        if (str is null)
                        {
                            if (string.IsNullOrEmpty(options.NullValue))
                                sheetWriter.WriteCellEmpty(colIndex);
                            else
                                sheetWriter.WriteCellString(colIndex, options.NullValue);
                        }
                        else
                        {
                            sheetWriter.WriteCellString(colIndex, str);
                        }
                    }
                    break;
                case DataReaderColumnKind.Object:
                    WriteCellValue(sheetWriter, colIndex, await reader.GetFieldValueAsync<object?>(i, cancellationToken).ConfigureAwait(false), options);
                    break;
                case DataReaderColumnKind.Boolean:
                    sheetWriter.WriteCellBoolean(colIndex, await reader.GetFieldValueAsync<bool>(i, cancellationToken).ConfigureAwait(false));
                    break;
                case DataReaderColumnKind.Int32:
                    {
                        int i32 = await reader.GetFieldValueAsync<int>(i, cancellationToken).ConfigureAwait(false);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, i32, options.NumberFormat, options.Culture);
                        else
                            sheetWriter.WriteCellNumber(colIndex, i32);
                    }
                    break;
                case DataReaderColumnKind.Int16:
                    {
                        short i16 = await reader.GetFieldValueAsync<short>(i, cancellationToken).ConfigureAwait(false);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, i16, options.NumberFormat, options.Culture);
                        else
                            sheetWriter.WriteCellNumber(colIndex, i16);
                    }
                    break;
                case DataReaderColumnKind.Byte:
                    {
                        byte u8 = await reader.GetFieldValueAsync<byte>(i, cancellationToken).ConfigureAwait(false);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, u8, options.NumberFormat, options.Culture);
                        else
                            sheetWriter.WriteCellNumber(colIndex, u8);
                    }
                    break;
                case DataReaderColumnKind.Int64:
                    {
                        long l = await reader.GetFieldValueAsync<long>(i, cancellationToken).ConfigureAwait(false);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, l, options.NumberFormat, options.Culture);
                        else if (l is < -999_999_999_999_999L or > 999_999_999_999_999L)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, l, format: null, CultureInfo.InvariantCulture);
                        else
                            sheetWriter.WriteCellNumber(colIndex, l);
                    }
                    break;
                case DataReaderColumnKind.Single:
                    {
                        float f = await reader.GetFieldValueAsync<float>(i, cancellationToken).ConfigureAwait(false);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, f, options.NumberFormat, options.Culture);
                        else if (ExcelCellValueWriter.IsExcelNumericDouble(f))
                            sheetWriter.WriteCellNumber(colIndex, f);
                        else
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, f, format: null, options.Culture);
                    }
                    break;
                case DataReaderColumnKind.Double:
                    {
                        double d = await reader.GetFieldValueAsync<double>(i, cancellationToken).ConfigureAwait(false);
                        if (options.NumberFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, d, options.NumberFormat, options.Culture);
                        else if (ExcelCellValueWriter.IsExcelNumericDouble(d))
                            sheetWriter.WriteCellNumber(colIndex, d);
                        else
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, d, format: null, options.Culture);
                    }
                    break;
                case DataReaderColumnKind.Decimal:
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, await reader.GetFieldValueAsync<decimal>(i, cancellationToken).ConfigureAwait(false), options.NumberFormat, options.Culture);
                    break;
                case DataReaderColumnKind.DateTime:
                    {
                        DateTime dt = await reader.GetFieldValueAsync<DateTime>(i, cancellationToken).ConfigureAwait(false);
                        if (options.DateTimeFormat is not null)
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, dt, options.DateTimeFormat, options.Culture);
                        else if (ExcelCellValueWriter.RequiresTextDateTimeFallback(dt))
                            ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, dt, "yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
                        else
                            sheetWriter.WriteCellDate(colIndex, dt);
                    }
                    break;
                case DataReaderColumnKind.Guid:
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, colIndex, await reader.GetFieldValueAsync<Guid>(i, cancellationToken).ConfigureAwait(false), format: null, options.Culture);
                    break;
                case DataReaderColumnKind.Char:
                    WriteCharCell(sheetWriter, colIndex, await reader.GetFieldValueAsync<char>(i, cancellationToken).ConfigureAwait(false));
                    break;
                default:
                    break;
            }
        }
        sheetWriter.EndRow();
    }

    internal void WriteCellValue(
        XlsxWriter.SheetWriter sheetWriter,
        int columnIndex,
        object? value,
        ExcelWriteOptions options)
    {
        switch (value)
        {
            case null or DBNull:
                if (string.IsNullOrEmpty(options.NullValue))
                    sheetWriter.WriteCellEmpty(columnIndex);
                else
                    sheetWriter.WriteCellString(columnIndex, options.NullValue);
                break;

            case bool b:
                sheetWriter.WriteCellBoolean(columnIndex, b);
                break;

            case DateTime dt:
                if (options.DateTimeFormat is not null)
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, dt, options.DateTimeFormat, options.Culture);
                else if (ExcelCellValueWriter.RequiresTextDateTimeFallback(dt))
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, dt, "yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
                else
                    sheetWriter.WriteCellDate(columnIndex, dt);
                break;

            case DateTimeOffset dto:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, dto, options.DateTimeFormat ?? "O", options.Culture);
                break;

            case DateOnly d:
                if (options.DateOnlyFormat is not null)
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, d, options.DateOnlyFormat, options.Culture);
                else if (d < ExcelCellValueWriter.ExcelFirstExactSerialDateOnly)
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, d, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                else
                    sheetWriter.WriteCellDate(columnIndex, d.ToDateTime(TimeOnly.MinValue));
                break;

            case TimeOnly t:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, t, options.TimeOnlyFormat ?? (t.Ticks % TimeSpan.TicksPerSecond == 0 ? "HH:mm:ss" : "O"), options.Culture);
                break;

            case TimeSpan ts:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, ts, options.TimeSpanFormat ?? "c", options.Culture);
                break;

            case char ch:
                WriteCharCell(sheetWriter, columnIndex, ch);
                break;

            case Half half:
                if (options.NumberFormat is not null)
                {
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, half, options.NumberFormat, options.Culture);
                }
                else
                {
                    double halfDouble = (double)half;
                    if (double.IsFinite(halfDouble))
                        sheetWriter.WriteCellNumber(columnIndex, halfDouble);
                    else
                        ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, half, format: null, options.Culture);
                }
                break;

            case Int128 i128:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, i128, options.NumberFormat, options.Culture);
                break;

            case UInt128 u128:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, u128, options.NumberFormat, options.Culture);
                break;

            case BigInteger bi:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, bi, options.NumberFormat, options.Culture);
                break;

            case Uri uri:
                sheetWriter.WriteCellString(columnIndex, uri.OriginalString);
                break;

            case byte[] bytes:
                sheetWriter.WriteCellLiteralString(
                    columnIndex,
                    bytes.Length == 0 ? Utf8SpanParser.EMPTY_BASE64_TOKEN : Convert.ToBase64String(bytes));
                break;

            case long l:
                if (options.NumberFormat is not null)
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, l, options.NumberFormat, options.Culture);
                else if (l is < -999_999_999_999_999L or > 999_999_999_999_999L)
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, l, format: null, CultureInfo.InvariantCulture);
                else
                    sheetWriter.WriteCellNumber(columnIndex, l);
                break;

            case ulong ul:
                if (options.NumberFormat is not null)
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, ul, options.NumberFormat, options.Culture);
                else if (ul > 999_999_999_999_999UL)
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, ul, format: null, CultureInfo.InvariantCulture);
                else
                    sheetWriter.WriteCellNumber(columnIndex, ul);
                break;

            case decimal dec:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, dec, options.NumberFormat, options.Culture);
                break;

            case byte or sbyte or short or ushort or int or uint or float or double:
                if (options.NumberFormat is not null && value is ISpanFormattable numSpan)
                {
                    ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, numSpan, options.NumberFormat, options.Culture);
                }
                else if (options.NumberFormat is not null && value is IFormattable numFormattable)
                {
                    sheetWriter.WriteCellString(columnIndex, numFormattable.ToString(options.NumberFormat, options.Culture));
                }
                else
                {
                    double num = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    if (ExcelCellValueWriter.IsExcelNumericDouble(num))
                        sheetWriter.WriteCellNumber(columnIndex, num);
                    else
                        ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, num, format: null, options.Culture);
                }
                break;

            case ISpanFormattable spanFormattable:
                ExcelCellValueWriter.WriteCellSpanFormattable(sheetWriter, columnIndex, spanFormattable, format: null, options.Culture);
                break;

            case IFormattable formattable:
                sheetWriter.WriteCellString(columnIndex, formattable.ToString(null, options.Culture));
                break;

            default:
                sheetWriter.WriteCellString(columnIndex, value.ToString() ?? string.Empty);
                break;
        }
    }

    internal static string[] CreateColumnNames(IDataRecord reader, int fieldCount)
    {
        var names = new string[fieldCount];
        for (int i = 0; i < fieldCount; i++)
            names[i] = reader.GetName(i);
        return names;
    }

    internal static Type[] CreateColumnTypes(IDataRecord reader, int fieldCount)
    {
        var types = new Type[fieldCount];
        for (int i = 0; i < fieldCount; i++)
            types[i] = reader.GetFieldType(i) ?? typeof(object);
        return types;
    }

    private static void WriteCharCell(XlsxWriter.SheetWriter sheetWriter, int columnIndex, char value)
    {
        Span<char> chBuf = [value];
        sheetWriter.WriteCellLiteralString(columnIndex, chBuf);
    }
}
