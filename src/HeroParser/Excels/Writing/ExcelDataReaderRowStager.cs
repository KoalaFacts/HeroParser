using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Internal;

namespace HeroParser.Excels.Writing;

internal enum StagedExcelCellKind : byte
{
    Empty,
    LiteralString,
    Number,
    Boolean,
    Date
}

internal readonly struct StagedExcelCell
{
    public static StagedExcelCell Empty => new(StagedExcelCellKind.Empty, null, 0d, false, default);
    public static StagedExcelCell Literal(string text) => new(StagedExcelCellKind.LiteralString, text, 0d, false, default);
    public static StagedExcelCell FromNumber(double number) => new(StagedExcelCellKind.Number, null, number, false, default);
    public static StagedExcelCell FromBool(bool value) => new(StagedExcelCellKind.Boolean, null, 0d, value, default);
    public static StagedExcelCell FromDate(DateTime date) => new(StagedExcelCellKind.Date, null, 0d, false, date);

    private StagedExcelCell(StagedExcelCellKind kind, string? text, double number, bool boolValue, DateTime date)
    {
        Kind = kind;
        Text = text;
        Number = number;
        Bool = boolValue;
        Date = date;
    }

    public StagedExcelCellKind Kind { get; }
    public string? Text { get; }
    public double Number { get; }
    public bool Bool { get; }
    public DateTime Date { get; }
}

/// <summary>
/// Stages rows from an <see cref="IDataRecord"/> or <see cref="DbDataReader"/> before committing to the worksheet
/// so <see cref="ExcelSerializeErrorHandler"/> can skip failed rows atomically.
/// </summary>
internal readonly struct ExcelDataReaderRowStager
{
    internal bool TryStageRow(
        IDataRecord reader,
        XlsxWriter.SheetWriter sheetWriter,
        int fieldCount,
        DataReaderColumnPlan plan,
        ExcelWriteOptions options,
        ExcelSerializeErrorHandler errorHandler,
        string sheetName,
        int sourceRowNumber,
        string[] columnNames,
        Type[] columnTypes,
        StagedExcelCell[] stagedRow)
    {
        for (int i = 0; i < fieldCount; i++)
        {
            object? rawValue = null;
            try
            {
                stagedRow[i] = ReadAndStageCell(reader, sheetWriter, i, plan[i], options, out rawValue);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                if (!HandleSerializeError(errorHandler, sourceRowNumber, i + 1, columnNames[i], columnTypes[i], rawValue, ex, sheetName))
                    return false;
                stagedRow[i] = StagedExcelCell.Empty;
            }
        }
        return true;
    }

    internal async Task<bool> TryStageRowAsync(
        DbDataReader reader,
        XlsxWriter.SheetWriter sheetWriter,
        int fieldCount,
        DataReaderColumnPlan plan,
        ExcelWriteOptions options,
        ExcelSerializeErrorHandler errorHandler,
        string sheetName,
        int sourceRowNumber,
        string[] columnNames,
        Type[] columnTypes,
        StagedExcelCell[] stagedRow,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < fieldCount; i++)
        {
            object? rawValue = null;
            try
            {
                if (await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false))
                {
                    stagedRow[i] = StageNullCell(sheetWriter, options);
                    continue;
                }

                if (plan[i] == DataReaderColumnKind.String)
                {
                    string? str = await reader.GetFieldValueAsync<string?>(i, cancellationToken).ConfigureAwait(false);
                    rawValue = str;
                    stagedRow[i] = StageStringOrObjectCell(sheetWriter, str, options);
                    continue;
                }

                stagedRow[i] = plan[i] switch
                {
                    DataReaderColumnKind.Object => StageExcelCellValue(sheetWriter, rawValue = await reader.GetFieldValueAsync<object?>(i, cancellationToken).ConfigureAwait(false), options),
                    DataReaderColumnKind.Boolean => StagedExcelCell.FromBool(await reader.GetFieldValueAsync<bool>(i, cancellationToken).ConfigureAwait(false)),
                    DataReaderColumnKind.Int32 => StageInt32(sheetWriter, (int)(rawValue = await reader.GetFieldValueAsync<int>(i, cancellationToken).ConfigureAwait(false)), options),
                    DataReaderColumnKind.Int16 => StageInt16(sheetWriter, (short)(rawValue = await reader.GetFieldValueAsync<short>(i, cancellationToken).ConfigureAwait(false)), options),
                    DataReaderColumnKind.Byte => StageByte(sheetWriter, (byte)(rawValue = await reader.GetFieldValueAsync<byte>(i, cancellationToken).ConfigureAwait(false)), options),
                    DataReaderColumnKind.Int64 => StageInt64(sheetWriter, (long)(rawValue = await reader.GetFieldValueAsync<long>(i, cancellationToken).ConfigureAwait(false)), options),
                    DataReaderColumnKind.Single => StageSingle(sheetWriter, (float)(rawValue = await reader.GetFieldValueAsync<float>(i, cancellationToken).ConfigureAwait(false)), options),
                    DataReaderColumnKind.Double => StageDouble(sheetWriter, (double)(rawValue = await reader.GetFieldValueAsync<double>(i, cancellationToken).ConfigureAwait(false)), options),
                    DataReaderColumnKind.Decimal => StageSpanFormattable(sheetWriter, (decimal)(rawValue = await reader.GetFieldValueAsync<decimal>(i, cancellationToken).ConfigureAwait(false)), options.NumberFormat, options.Culture),
                    DataReaderColumnKind.DateTime => StageDateTime(sheetWriter, (DateTime)(rawValue = await reader.GetFieldValueAsync<DateTime>(i, cancellationToken).ConfigureAwait(false)), options),
                    DataReaderColumnKind.Guid => StageSpanFormattable(sheetWriter, (Guid)(rawValue = await reader.GetFieldValueAsync<Guid>(i, cancellationToken).ConfigureAwait(false)), format: null, options.Culture),
                    DataReaderColumnKind.Char => StageChar(sheetWriter, (char)(rawValue = await reader.GetFieldValueAsync<char>(i, cancellationToken).ConfigureAwait(false))),
                    _ => StagedExcelCell.Empty,
                };
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                if (!HandleSerializeError(errorHandler, sourceRowNumber, i + 1, columnNames[i], columnTypes[i], rawValue, ex, sheetName))
                    return false;
                stagedRow[i] = StagedExcelCell.Empty;
            }
        }
        return true;
    }

    internal void CommitRow(XlsxWriter.SheetWriter sheetWriter, int rowNumber, StagedExcelCell[] stagedRow)
    {
        sheetWriter.StartRow(rowNumber);
        for (int i = 0; i < stagedRow.Length; i++)
        {
            int colIndex = i + 1;
            StagedExcelCell cell = stagedRow[i];
            switch (cell.Kind)
            {
                case StagedExcelCellKind.Empty:
                    sheetWriter.WriteCellEmpty(colIndex);
                    break;
                case StagedExcelCellKind.LiteralString:
                    sheetWriter.WriteCellLiteralString(colIndex, cell.Text!);
                    break;
                case StagedExcelCellKind.Number:
                    sheetWriter.WriteCellNumber(colIndex, cell.Number);
                    break;
                case StagedExcelCellKind.Boolean:
                    sheetWriter.WriteCellBoolean(colIndex, cell.Bool);
                    break;
                case StagedExcelCellKind.Date:
                    sheetWriter.WriteCellDate(colIndex, cell.Date);
                    break;
                default:
                    break;
            }
        }
        sheetWriter.EndRow();
    }

    private static bool HandleSerializeError(
        ExcelSerializeErrorHandler errorHandler,
        int row,
        int column,
        string memberName,
        Type sourceType,
        object? value,
        Exception ex,
        string sheetName)
    {
        var ctx = new ExcelSerializeErrorContext
        {
            Row = row,
            Column = column,
            MemberName = memberName,
            SourceType = sourceType,
            Value = value,
            Exception = ex,
            SheetName = sheetName
        };

        return errorHandler(ctx) switch
        {
            ExcelSerializeErrorAction.SkipRow => false,
            ExcelSerializeErrorAction.WriteEmpty => true,
            ExcelSerializeErrorAction.Throw or _ => throw new ExcelException(
                $"Serialization error at row {row}, column {column} ({memberName}).", ex)
        };
    }

    private static StagedExcelCell ReadAndStageCell(
        IDataRecord reader,
        XlsxWriter.SheetWriter sheetWriter,
        int ordinal,
        DataReaderColumnKind kind,
        ExcelWriteOptions options,
        out object? rawValue)
    {
        rawValue = null;
        if (kind is not (DataReaderColumnKind.String or DataReaderColumnKind.Object) && reader.IsDBNull(ordinal))
            return StageNullCell(sheetWriter, options);

        switch (kind)
        {
            case DataReaderColumnKind.String:
                rawValue = reader.GetValue(ordinal);
                if (rawValue is null or DBNull)
                    return StageNullCell(sheetWriter, options);
                if (rawValue is string str)
                    return StagedExcelCell.Literal(sheetWriter.PrepareStringCell(str, applyInjectionProtection: true));
                return StageExcelCellValue(sheetWriter, rawValue, options);

            case DataReaderColumnKind.Object:
                rawValue = reader.GetValue(ordinal);
                return StageExcelCellValue(sheetWriter, rawValue, options);

            case DataReaderColumnKind.Boolean:
                bool b = reader.GetBoolean(ordinal);
                rawValue = b;
                return StagedExcelCell.FromBool(b);

            case DataReaderColumnKind.Int32:
                int i32 = reader.GetInt32(ordinal);
                rawValue = i32;
                return StageInt32(sheetWriter, i32, options);

            case DataReaderColumnKind.Int16:
                short i16 = reader.GetInt16(ordinal);
                rawValue = i16;
                return StageInt16(sheetWriter, i16, options);

            case DataReaderColumnKind.Byte:
                byte u8 = reader.GetByte(ordinal);
                rawValue = u8;
                return StageByte(sheetWriter, u8, options);

            case DataReaderColumnKind.Int64:
                long l = reader.GetInt64(ordinal);
                rawValue = l;
                return StageInt64(sheetWriter, l, options);

            case DataReaderColumnKind.Single:
                float f = reader.GetFloat(ordinal);
                rawValue = f;
                return StageSingle(sheetWriter, f, options);

            case DataReaderColumnKind.Double:
                double d = reader.GetDouble(ordinal);
                rawValue = d;
                return StageDouble(sheetWriter, d, options);

            case DataReaderColumnKind.Decimal:
                decimal dec = reader.GetDecimal(ordinal);
                rawValue = dec;
                return StageSpanFormattable(sheetWriter, dec, options.NumberFormat, options.Culture);

            case DataReaderColumnKind.DateTime:
                DateTime dt = reader.GetDateTime(ordinal);
                rawValue = dt;
                return StageDateTime(sheetWriter, dt, options);

            case DataReaderColumnKind.Guid:
                Guid g = reader.GetGuid(ordinal);
                rawValue = g;
                return StageSpanFormattable(sheetWriter, g, format: null, options.Culture);

            case DataReaderColumnKind.Char:
                char ch = reader.GetChar(ordinal);
                rawValue = ch;
                return StageChar(sheetWriter, ch);

            default:
                return StagedExcelCell.Empty;
        }
    }

    private static StagedExcelCell StageNullCell(XlsxWriter.SheetWriter sheetWriter, ExcelWriteOptions options)
        => string.IsNullOrEmpty(options.NullValue)
            ? StagedExcelCell.Empty
            : StagedExcelCell.Literal(sheetWriter.PrepareStringCell(options.NullValue, applyInjectionProtection: true));

    private static StagedExcelCell StageStringOrObjectCell(XlsxWriter.SheetWriter sheetWriter, string? value, ExcelWriteOptions options)
        => value is null
            ? StageNullCell(sheetWriter, options)
            : StagedExcelCell.Literal(sheetWriter.PrepareStringCell(value, applyInjectionProtection: true));

    private static StagedExcelCell StageInt32(XlsxWriter.SheetWriter sheetWriter, int value, ExcelWriteOptions options)
        => options.NumberFormat is not null
            ? StageSpanFormattable(sheetWriter, value, options.NumberFormat, options.Culture)
            : StagedExcelCell.FromNumber(value);

    private static StagedExcelCell StageInt16(XlsxWriter.SheetWriter sheetWriter, short value, ExcelWriteOptions options)
        => options.NumberFormat is not null
            ? StageSpanFormattable(sheetWriter, value, options.NumberFormat, options.Culture)
            : StagedExcelCell.FromNumber(value);

    private static StagedExcelCell StageByte(XlsxWriter.SheetWriter sheetWriter, byte value, ExcelWriteOptions options)
        => options.NumberFormat is not null
            ? StageSpanFormattable(sheetWriter, value, options.NumberFormat, options.Culture)
            : StagedExcelCell.FromNumber(value);

    private static StagedExcelCell StageInt64(XlsxWriter.SheetWriter sheetWriter, long value, ExcelWriteOptions options)
    {
        if (options.NumberFormat is not null)
            return StageSpanFormattable(sheetWriter, value, options.NumberFormat, options.Culture);
        if (value is < -999_999_999_999_999L or > 999_999_999_999_999L)
            return StageSpanFormattable(sheetWriter, value, format: null, CultureInfo.InvariantCulture);
        return StagedExcelCell.FromNumber(value);
    }

    private static StagedExcelCell StageSingle(XlsxWriter.SheetWriter sheetWriter, float value, ExcelWriteOptions options)
    {
        if (options.NumberFormat is not null)
            return StageSpanFormattable(sheetWriter, value, options.NumberFormat, options.Culture);
        if (ExcelCellValueWriter.IsExcelNumericDouble(value))
            return StagedExcelCell.FromNumber(value);
        return StageSpanFormattable(sheetWriter, value, format: null, options.Culture);
    }

    private static StagedExcelCell StageDouble(XlsxWriter.SheetWriter sheetWriter, double value, ExcelWriteOptions options)
    {
        if (options.NumberFormat is not null)
            return StageSpanFormattable(sheetWriter, value, options.NumberFormat, options.Culture);
        if (ExcelCellValueWriter.IsExcelNumericDouble(value))
            return StagedExcelCell.FromNumber(value);
        return StageSpanFormattable(sheetWriter, value, format: null, options.Culture);
    }

    private static StagedExcelCell StageDateTime(XlsxWriter.SheetWriter sheetWriter, DateTime value, ExcelWriteOptions options)
    {
        if (options.DateTimeFormat is not null)
            return StageSpanFormattable(sheetWriter, value, options.DateTimeFormat, options.Culture);
        if (ExcelCellValueWriter.RequiresTextDateTimeFallback(value))
            return StageSpanFormattable(sheetWriter, value, "yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
        _ = value.ToOADate();
        return StagedExcelCell.FromDate(value);
    }

    private static StagedExcelCell StageChar(XlsxWriter.SheetWriter sheetWriter, char ch)
        => StagedExcelCell.Literal(sheetWriter.PrepareStringCell(ch.ToString(), applyInjectionProtection: false));

    private static StagedExcelCell StageSpanFormattable<TValue>(
        XlsxWriter.SheetWriter sheetWriter,
        TValue value,
        string? format,
        CultureInfo culture)
        where TValue : ISpanFormattable
    {
        Span<char> tmp = stackalloc char[128];
        string text = value.TryFormat(tmp, out int written, format, culture)
            ? tmp[..written].ToString()
            : ((IFormattable)value).ToString(format, culture);
        return StagedExcelCell.Literal(sheetWriter.PrepareStringCell(text, applyInjectionProtection: true));
    }

    private static StagedExcelCell StageExcelCellValue(
        XlsxWriter.SheetWriter sheetWriter,
        object? value,
        ExcelWriteOptions options)
    {
        switch (value)
        {
            case null or DBNull:
                return StageNullCell(sheetWriter, options);

            case bool b:
                return StagedExcelCell.FromBool(b);

            case DateTime dt:
                return StageDateTime(sheetWriter, dt, options);

            case DateTimeOffset dto:
                return StageSpanFormattable(sheetWriter, dto, options.DateTimeFormat ?? "O", options.Culture);

            case DateOnly d:
                if (options.DateOnlyFormat is not null)
                    return StageSpanFormattable(sheetWriter, d, options.DateOnlyFormat, options.Culture);
                if (d < ExcelCellValueWriter.ExcelFirstExactSerialDateOnly)
                    return StageSpanFormattable(sheetWriter, d, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                DateTime dateDt = d.ToDateTime(TimeOnly.MinValue);
                _ = dateDt.ToOADate();
                return StagedExcelCell.FromDate(dateDt);

            case TimeOnly t:
                return StageSpanFormattable(sheetWriter, t, options.TimeOnlyFormat ?? (t.Ticks % TimeSpan.TicksPerSecond == 0 ? "HH:mm:ss" : "O"), options.Culture);

            case TimeSpan ts:
                return StageSpanFormattable(sheetWriter, ts, options.TimeSpanFormat ?? "c", options.Culture);

            case char ch:
                return StageChar(sheetWriter, ch);

            case Half half:
                if (options.NumberFormat is not null)
                    return StageSpanFormattable(sheetWriter, half, options.NumberFormat, options.Culture);
                double halfDouble = (double)half;
                return double.IsFinite(halfDouble)
                    ? StagedExcelCell.FromNumber(halfDouble)
                    : StageSpanFormattable(sheetWriter, half, format: null, options.Culture);

            case Int128 i128:
                return StageSpanFormattable(sheetWriter, i128, options.NumberFormat, options.Culture);

            case UInt128 u128:
                return StageSpanFormattable(sheetWriter, u128, options.NumberFormat, options.Culture);

            case BigInteger bi:
                return StageSpanFormattable(sheetWriter, bi, options.NumberFormat, options.Culture);

            case Uri uri:
                return StagedExcelCell.Literal(sheetWriter.PrepareStringCell(uri.OriginalString, applyInjectionProtection: true));

            case byte[] bytes:
                return StagedExcelCell.Literal(sheetWriter.PrepareStringCell(
                    bytes.Length == 0 ? Utf8SpanParser.EMPTY_BASE64_TOKEN : Convert.ToBase64String(bytes),
                    applyInjectionProtection: false));

            case long l:
                return StageInt64(sheetWriter, l, options);

            case ulong ul:
                if (options.NumberFormat is not null)
                    return StageSpanFormattable(sheetWriter, ul, options.NumberFormat, options.Culture);
                if (ul > 999_999_999_999_999UL)
                    return StageSpanFormattable(sheetWriter, ul, format: null, CultureInfo.InvariantCulture);
                return StagedExcelCell.FromNumber(ul);

            case decimal dec:
                return StageSpanFormattable(sheetWriter, dec, options.NumberFormat, options.Culture);

            case byte or sbyte or short or ushort or int or uint or float or double:
                if (options.NumberFormat is not null && value is ISpanFormattable numSpan)
                    return StageSpanFormattable(sheetWriter, numSpan, options.NumberFormat, options.Culture);
                if (options.NumberFormat is not null && value is IFormattable numFormattable)
                    return StagedExcelCell.Literal(sheetWriter.PrepareStringCell(numFormattable.ToString(options.NumberFormat, options.Culture), applyInjectionProtection: true));
                double num = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return ExcelCellValueWriter.IsExcelNumericDouble(num)
                    ? StagedExcelCell.FromNumber(num)
                    : StageSpanFormattable(sheetWriter, num, format: null, options.Culture);

            case ISpanFormattable spanFormattable:
                return StageSpanFormattable(sheetWriter, spanFormattable, format: null, options.Culture);

            case IFormattable formattable:
                return StagedExcelCell.Literal(sheetWriter.PrepareStringCell(formattable.ToString(null, options.Culture), applyInjectionProtection: true));

            default:
                return StagedExcelCell.Literal(sheetWriter.PrepareStringCell(value.ToString() ?? string.Empty, applyInjectionProtection: true));
        }
    }
}
