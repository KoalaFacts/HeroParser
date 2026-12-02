using System.Data;
using System.Data.Common;
using System.Globalization;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Writing;

/// <summary>
/// Non-generic fluent builder for exporting an <see cref="IDataReader"/> to Excel (.xlsx) without reflection.
/// </summary>
public sealed class ExcelWriterBuilder
{
    private CultureInfo culture = CultureInfo.InvariantCulture;
    private string nullValue = "";
    private string? dateTimeFormat;
    private string? dateOnlyFormat;
    private string? timeOnlyFormat;
    private string? timeSpanFormat;
    private string? numberFormat;
    private int? maxRowCount;
    private bool writeHeader = true;
    private string sheetName = "Sheet1";
    private ExcelSerializeErrorHandler? onSerializeError;
    private long? maxOutputSize;
    private ExcelInjectionProtection injectionProtection = ExcelInjectionProtection.EscapeWithApostrophe;
    private IProgress<ExcelWriteProgress>? writeProgress;
    private int writeProgressIntervalRows = 1000;
    private ExcelWriteOptions? cachedOptions;

    internal ExcelWriterBuilder() { }

    /// <summary>Sets the culture used for formatting values.</summary>
    public ExcelWriterBuilder WithCulture(CultureInfo culture)
    {
        this.culture = culture ?? CultureInfo.InvariantCulture;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the culture used for formatting values by culture name.</summary>
    public ExcelWriterBuilder WithCulture(string cultureName)
    {
        culture = CultureInfo.GetCultureInfo(cultureName);
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the string written for null values.</summary>
    public ExcelWriterBuilder WithNullValue(string nullValue)
    {
        this.nullValue = nullValue ?? "";
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the format string for <see cref="DateTime"/> values.</summary>
    public ExcelWriterBuilder WithDateTimeFormat(string format)
    {
        dateTimeFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the format string for <see cref="DateOnly"/> values.</summary>
    public ExcelWriterBuilder WithDateOnlyFormat(string format)
    {
        dateOnlyFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the format string for <see cref="TimeOnly"/> values.</summary>
    public ExcelWriterBuilder WithTimeOnlyFormat(string format)
    {
        timeOnlyFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the format string for <see cref="TimeSpan"/> values.</summary>
    public ExcelWriterBuilder WithTimeSpanFormat(string format)
    {
        timeSpanFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the format string for numeric values.</summary>
    public ExcelWriterBuilder WithNumberFormat(string format)
    {
        numberFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the maximum number of data rows to write.</summary>
    public ExcelWriterBuilder WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        cachedOptions = null;
        return this;
    }

    /// <summary>Enables writing a header row (default).</summary>
    public ExcelWriterBuilder WithHeader()
    {
        writeHeader = true;
        cachedOptions = null;
        return this;
    }

    /// <summary>Disables writing a header row.</summary>
    public ExcelWriterBuilder WithoutHeader()
    {
        writeHeader = false;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the worksheet name (default <c>"Sheet1"</c>).</summary>
    public ExcelWriterBuilder WithSheetName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        sheetName = name;
        return this;
    }

    /// <summary>Sets the error handler invoked when serialization fails on a cell.</summary>
    public ExcelWriterBuilder OnError(ExcelSerializeErrorHandler handler)
    {
        onSerializeError = handler;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets the maximum number of uncompressed worksheet XML bytes to write.</summary>
    public ExcelWriterBuilder WithMaxOutputSize(long? maxBytes)
    {
        maxOutputSize = maxBytes;
        cachedOptions = null;
        return this;
    }

    /// <summary>Sets spreadsheet-formula injection protection for string cells.</summary>
    public ExcelWriterBuilder WithInjectionProtection(ExcelInjectionProtection mode = ExcelInjectionProtection.EscapeWithApostrophe)
    {
        injectionProtection = mode;
        cachedOptions = null;
        return this;
    }

    /// <summary>Configures progress reporting for export operations.</summary>
    public ExcelWriterBuilder WithProgress(IProgress<ExcelWriteProgress> progress, int intervalRows = 1000)
    {
        writeProgress = progress;
        writeProgressIntervalRows = intervalRows;
        cachedOptions = null;
        return this;
    }

    /// <summary>Streams rows from an <see cref="IDataReader"/> into a writable <see cref="Stream"/> without reflection.</summary>
    public void ToStream(Stream stream, IDataReader reader, bool leaveOpen = true)
        => Excel.WriteFromDataReader(stream, reader, GetOptions(), sheetName, leaveOpen);

    /// <summary>Streams rows from an <see cref="IDataReader"/> directly to an Excel (.xlsx) file without reflection.</summary>
    public void ToFile(string path, IDataReader reader)
        => Excel.WriteFromDataReaderToFile(path, reader, GetOptions(), sheetName);

    /// <summary>Serializes rows from an <see cref="IDataReader"/> into an in-memory Excel (.xlsx) byte array without reflection.</summary>
    public byte[] ToBytes(IDataReader reader)
        => Excel.WriteFromDataReaderToBytes(reader, GetOptions(), sheetName);

    /// <summary>Asynchronously streams rows from a <see cref="DbDataReader"/> into a writable <see cref="Stream"/> without reflection.</summary>
    public ValueTask ToStreamAsync(Stream stream, DbDataReader reader, bool leaveOpen = true, CancellationToken cancellationToken = default)
        => Excel.WriteFromDataReaderAsync(stream, reader, GetOptions(), sheetName, leaveOpen, cancellationToken);

    /// <summary>Asynchronously streams rows from a <see cref="DbDataReader"/> directly to an Excel (.xlsx) file without reflection.</summary>
    public ValueTask ToFileAsync(string path, DbDataReader reader, CancellationToken cancellationToken = default)
        => Excel.WriteFromDataReaderToFileAsync(path, reader, GetOptions(), sheetName, cancellationToken);

    /// <summary>Asynchronously serializes rows from a <see cref="DbDataReader"/> into an in-memory Excel (.xlsx) byte array without reflection.</summary>
    public ValueTask<byte[]> ToBytesAsync(DbDataReader reader, CancellationToken cancellationToken = default)
        => Excel.WriteFromDataReaderToBytesAsync(reader, GetOptions(), sheetName, cancellationToken);

    private ExcelWriteOptions GetOptions()
    {
        return cachedOptions ??= new ExcelWriteOptions
        {
            Culture = culture,
            NullValue = nullValue,
            DateTimeFormat = dateTimeFormat,
            DateOnlyFormat = dateOnlyFormat,
            TimeOnlyFormat = timeOnlyFormat,
            TimeSpanFormat = timeSpanFormat,
            NumberFormat = numberFormat,
            MaxRowCount = maxRowCount,
            WriteHeader = writeHeader,
            OnSerializeError = onSerializeError,
            MaxOutputSize = maxOutputSize,
            InjectionProtection = injectionProtection,
            WriteProgress = writeProgress,
            WriteProgressIntervalRows = writeProgressIntervalRows,
        };
    }
}
