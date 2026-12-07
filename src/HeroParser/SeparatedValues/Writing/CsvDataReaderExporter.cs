using System.Data;
using System.Data.Common;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// Exports <see cref="IDataReader"/> and <see cref="DbDataReader"/> rows to CSV writers, streams, files, and strings.
/// </summary>
internal readonly struct CsvDataReaderExporter
{
    internal void WriteFromDataReader(
        TextWriter writer,
        IDataReader reader,
        CsvWriteOptions? options,
        bool leaveOpen)
    {
        bool effectiveWriteHeader = options?.WriteHeader ?? true;
        using var csvWriter = new CsvStreamWriter(writer, options, leaveOpen);
        WriteRows(reader, csvWriter, effectiveWriteHeader);
    }

    internal void WriteFromDataReader(
        Stream stream,
        IDataReader reader,
        CsvWriteOptions? options,
        Encoding? encoding,
        bool leaveOpen)
    {
        encoding ??= Encoding.UTF8;
        bool effectiveWriteHeader = options?.WriteHeader ?? true;
        using var textWriter = new StreamWriter(stream, encoding, bufferSize: 16 * 1024, leaveOpen: leaveOpen);
        using var csvWriter = new CsvStreamWriter(textWriter, options, leaveOpen: true);
        WriteRows(reader, csvWriter, effectiveWriteHeader);
    }

    internal void WriteFromDataReaderToFile(
        string path,
        IDataReader reader,
        CsvWriteOptions? options,
        Encoding? encoding)
    {
        encoding ??= Encoding.UTF8;
        using var stream = new CompressedFile(path).OpenWrite();
        WriteFromDataReader(stream, reader, options, encoding, leaveOpen: false);
    }

    internal string WriteFromDataReaderToText(
        IDataReader reader,
        CsvWriteOptions? options)
    {
        bool effectiveWriteHeader = options?.WriteHeader ?? true;
        using var sw = new StringWriter();
        using (var csvWriter = new CsvStreamWriter(sw, options, leaveOpen: true))
        {
            WriteRows(reader, csvWriter, effectiveWriteHeader);
        }
        return sw.ToString();
    }

    internal async ValueTask WriteFromDataReaderAsync(
        Stream stream,
        DbDataReader reader,
        CsvWriteOptions? options,
        Encoding? encoding,
        bool leaveOpen,
        CancellationToken cancellationToken)
    {
        encoding ??= Encoding.UTF8;
        bool effectiveWriteHeader = options?.WriteHeader ?? true;
        var csvWriter = new CsvAsyncStreamWriter(stream, options, encoding, leaveOpen);
        await using (csvWriter.ConfigureAwait(false))
        {
            await WriteRowsAsync(reader, csvWriter, effectiveWriteHeader, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask WriteFromDataReaderToFileAsync(
        string path,
        DbDataReader reader,
        CsvWriteOptions? options,
        Encoding? encoding,
        CancellationToken cancellationToken)
    {
        encoding ??= Encoding.UTF8;
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new CompressedFile(path).OpenWrite(
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            await WriteFromDataReaderAsync(stream, reader, options, encoding, leaveOpen: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void WriteRows(IDataReader reader, CsvStreamWriter csvWriter, bool writeHeader)
    {
        int fieldCount = reader.FieldCount;
        if (fieldCount <= 0)
            return;

        if (writeHeader)
        {
            for (int i = 0; i < fieldCount; i++)
                csvWriter.WriteField(reader.GetName(i));
            csvWriter.EndRow();
        }

        DataReaderColumnPlan plan = default;
        string nullValue = csvWriter.NullValue;
        string? numberFormat = csvWriter.NumberFormat;
        int? maxRows = csvWriter.MaxRowCount;
        int dataRowCount = 0;

        while (reader.Read())
        {
            if (maxRows.HasValue && dataRowCount >= maxRows.Value)
                throw new CsvException(CsvErrorCode.TooManyRows, $"Exceeded maximum row count of {maxRows.Value}");
            dataRowCount++;

            if (!plan.IsInitialized)
                plan = new DataReaderColumnPlan(reader);

            for (int i = 0; i < fieldCount; i++)
            {
                DataReaderColumnKind kind = plan[i];
                if (kind is not (DataReaderColumnKind.String or DataReaderColumnKind.Object) && reader.IsDBNull(i))
                {
                    csvWriter.WriteField(nullValue);
                    continue;
                }

                switch (kind)
                {
                    case DataReaderColumnKind.String:
                        {
                            object? raw = reader.GetValue(i);
                            if (raw is null or DBNull)
                                csvWriter.WriteField(nullValue);
                            else if (raw is string str)
                                csvWriter.WriteField(str);
                            else
                                csvWriter.WriteFormattedField(raw);
                        }
                        break;
                    case DataReaderColumnKind.Object:
                        {
                            object? raw = reader.GetValue(i);
                            csvWriter.WriteFormattedField(raw is DBNull ? null : raw);
                        }
                        break;
                    case DataReaderColumnKind.Int32:
                        csvWriter.WriteField(reader.GetInt32(i), numberFormat);
                        break;
                    case DataReaderColumnKind.Int64:
                        csvWriter.WriteField(reader.GetInt64(i), numberFormat);
                        break;
                    case DataReaderColumnKind.Int16:
                        csvWriter.WriteField(reader.GetInt16(i), numberFormat);
                        break;
                    case DataReaderColumnKind.Byte:
                        csvWriter.WriteField(reader.GetByte(i), numberFormat);
                        break;
                    case DataReaderColumnKind.Single:
                        csvWriter.WriteField(reader.GetFloat(i), numberFormat);
                        break;
                    case DataReaderColumnKind.Double:
                        csvWriter.WriteField(reader.GetDouble(i), numberFormat);
                        break;
                    case DataReaderColumnKind.Decimal:
                        csvWriter.WriteField(reader.GetDecimal(i), numberFormat);
                        break;
                    case DataReaderColumnKind.Boolean:
                        csvWriter.WriteField(reader.GetBoolean(i));
                        break;
                    case DataReaderColumnKind.DateTime:
                        csvWriter.WriteField(reader.GetDateTime(i));
                        break;
                    case DataReaderColumnKind.Guid:
                        csvWriter.WriteField(reader.GetGuid(i));
                        break;
                    case DataReaderColumnKind.Char:
                        csvWriter.WriteField(reader.GetChar(i));
                        break;
                    default:
                        break;
                }
            }
            csvWriter.EndRow();
        }

        csvWriter.Flush();
    }

    private static async ValueTask WriteRowsAsync(
        DbDataReader reader,
        CsvAsyncStreamWriter csvWriter,
        bool writeHeader,
        CancellationToken cancellationToken)
    {
        bool hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        int fieldCount = reader.FieldCount;
        if (fieldCount <= 0)
            return;

        if (writeHeader)
        {
            for (int i = 0; i < fieldCount; i++)
                await csvWriter.WriteFieldAsync(reader.GetName(i), cancellationToken).ConfigureAwait(false);
            await csvWriter.EndRowAsync(cancellationToken).ConfigureAwait(false);
        }

        if (hasRow)
        {
            bool useAsyncFieldValues = DataReaderColumnPlan.HasAsyncFieldValueOverride(reader);
            DataReaderColumnPlan plan = default;
            string nullValue = csvWriter.NullValue;
            string? numberFormat = csvWriter.NumberFormat;
            int? maxRows = csvWriter.MaxRowCount;
            int dataRowCount = 0;

            do
            {
                if (maxRows.HasValue && dataRowCount >= maxRows.Value)
                    throw new CsvException(CsvErrorCode.TooManyRows, $"Exceeded maximum row count of {maxRows.Value}");
                dataRowCount++;

                if (!plan.IsInitialized)
                    plan = new DataReaderColumnPlan(reader);

                for (int i = 0; i < fieldCount; i++)
                {
                    DataReaderColumnKind kind = plan[i];
                    if (await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false))
                    {
                        await csvWriter.WriteFieldAsync(nullValue, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (useAsyncFieldValues)
                    {
                        switch (kind)
                        {
                            case DataReaderColumnKind.String:
                                {
                                    string? str = await reader.GetFieldValueAsync<string?>(i, cancellationToken).ConfigureAwait(false);
                                    await csvWriter.WriteFieldAsync(str ?? nullValue, cancellationToken).ConfigureAwait(false);
                                }
                                break;
                            case DataReaderColumnKind.Object:
                                {
                                    object? raw = await reader.GetFieldValueAsync<object?>(i, cancellationToken).ConfigureAwait(false);
                                    await csvWriter.WriteFormattedFieldAsync(raw is DBNull ? null : raw, cancellationToken).ConfigureAwait(false);
                                }
                                break;
                            case DataReaderColumnKind.Int32:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<int>(i, cancellationToken).ConfigureAwait(false), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Int64:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<long>(i, cancellationToken).ConfigureAwait(false), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Int16:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<short>(i, cancellationToken).ConfigureAwait(false), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Byte:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<byte>(i, cancellationToken).ConfigureAwait(false), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Single:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<float>(i, cancellationToken).ConfigureAwait(false), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Double:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<double>(i, cancellationToken).ConfigureAwait(false), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Decimal:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<decimal>(i, cancellationToken).ConfigureAwait(false), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Boolean:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<bool>(i, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.DateTime:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<DateTime>(i, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Guid:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<Guid>(i, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Char:
                                await csvWriter.WriteFieldAsync(await reader.GetFieldValueAsync<char>(i, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                                break;
                            default:
                                break;
                        }
                    }
                    else
                    {
                        switch (kind)
                        {
                            case DataReaderColumnKind.String:
                                {
                                    object? raw = reader.GetValue(i);
                                    if (raw is null or DBNull)
                                        await csvWriter.WriteFieldAsync(nullValue, cancellationToken).ConfigureAwait(false);
                                    else if (raw is string str)
                                        await csvWriter.WriteFieldAsync(str, cancellationToken).ConfigureAwait(false);
                                    else
                                        await csvWriter.WriteFormattedFieldAsync(raw, cancellationToken).ConfigureAwait(false);
                                }
                                break;
                            case DataReaderColumnKind.Object:
                                {
                                    object? raw = reader.GetValue(i);
                                    await csvWriter.WriteFormattedFieldAsync(raw is DBNull ? null : raw, cancellationToken).ConfigureAwait(false);
                                }
                                break;
                            case DataReaderColumnKind.Int32:
                                await csvWriter.WriteFieldAsync(reader.GetInt32(i), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Int64:
                                await csvWriter.WriteFieldAsync(reader.GetInt64(i), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Int16:
                                await csvWriter.WriteFieldAsync(reader.GetInt16(i), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Byte:
                                await csvWriter.WriteFieldAsync(reader.GetByte(i), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Single:
                                await csvWriter.WriteFieldAsync(reader.GetFloat(i), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Double:
                                await csvWriter.WriteFieldAsync(reader.GetDouble(i), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Decimal:
                                await csvWriter.WriteFieldAsync(reader.GetDecimal(i), numberFormat, cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Boolean:
                                await csvWriter.WriteFieldAsync(reader.GetBoolean(i), cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.DateTime:
                                await csvWriter.WriteFieldAsync(reader.GetDateTime(i), cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Guid:
                                await csvWriter.WriteFieldAsync(reader.GetGuid(i), cancellationToken).ConfigureAwait(false);
                                break;
                            case DataReaderColumnKind.Char:
                                await csvWriter.WriteFieldAsync(reader.GetChar(i), cancellationToken).ConfigureAwait(false);
                                break;
                            default:
                                break;
                        }
                    }
                }
                await csvWriter.EndRowAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));
        }

        await csvWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
