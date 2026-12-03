using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using HeroParser.Internal;
using HeroParser.Mapping;
using HeroParser.SeparatedValues.Mapping;
using HeroParser.Validation;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvWriterBuilder<T>
{
    /// <summary>
    /// Writes records to a string.
    /// </summary>
    /// <param name="records">The records to write.</param>
    /// <returns>The CSV content as a string.</returns>
    public string ToText(IEnumerable<T> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();

        // Pre-allocate capacity using an estimated average CSV row size (e.g. 64 characters)
        int capacity = 4096;
        if (records is System.Collections.ICollection collection)
        {
            capacity = collection.Count * 64;
        }
        else if (records is IReadOnlyCollection<T> readOnlyCollection)
        {
            capacity = readOnlyCollection.Count * 64;
        }

        var sb = new StringBuilder(capacity);
        using var stringWriter = new StringWriter(sb);
        using var writer = new CsvStreamWriter(stringWriter, options, leaveOpen: true);
        var recordWriter = GetRecordWriter(options);
        recordWriter.WriteRecords(writer, records, writeHeader);
        writer.Flush();

        return sb.ToString();
    }

    /// <summary>
    /// Asynchronously writes records to a string.
    /// </summary>
    /// <param name="records">The records to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The CSV content as a string.</returns>
    public async ValueTask<string> ToTextAsync(IAsyncEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        var stringWriter = new StringWriter();
        await using var stringWriterDisposal = stringWriter.ConfigureAwait(false);
        var writer = new CsvStreamWriter(stringWriter, options, leaveOpen: true);
        await using var writerDisposal = writer.ConfigureAwait(false);
        var recordWriter = GetRecordWriter(options);
        await recordWriter.WriteRecordsAsync(writer, records, writeHeader, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        return stringWriter.ToString();
    }

    /// <summary>
    /// Writes records to a file.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="records">The records to write.</param>
    public void ToFile(string path, IEnumerable<T> records)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        using var fileStream = new CompressedFile(path).OpenWrite();
        using var streamWriter = new StreamWriter(fileStream, encoding);
        using var writer = new CsvStreamWriter(streamWriter, options, leaveOpen: true);
        var recordWriter = GetRecordWriter(options);
        recordWriter.WriteRecords(writer, records, writeHeader);
    }

    /// <summary>
    /// Writes records to a stream.
    /// </summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="leaveOpen">When true, leaves the stream open after writing.</param>
    public void ToStream(Stream stream, IEnumerable<T> records, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        using var streamWriter = new StreamWriter(stream, encoding, bufferSize: 16 * 1024, leaveOpen: leaveOpen);
        using var writer = new CsvStreamWriter(streamWriter, options, leaveOpen: true);
        var recordWriter = GetRecordWriter(options);
        recordWriter.WriteRecords(writer, records, writeHeader);
    }

    /// <summary>
    /// Writes records to a TextWriter.
    /// </summary>
    /// <param name="textWriter">The TextWriter to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="leaveOpen">When true, leaves the writer open after writing.</param>
    public void ToWriter(TextWriter textWriter, IEnumerable<T> records, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(textWriter);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        using var writer = new CsvStreamWriter(textWriter, options, leaveOpen);
        var recordWriter = GetRecordWriter(options);
        recordWriter.WriteRecords(writer, records, writeHeader);
    }

    /// <summary>
    /// Asynchronously writes records to a file using non-blocking async I/O.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask ToFileAsync(string path, IAsyncEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        cancellationToken.ThrowIfCancellationRequested();
        var fileStream = new CompressedFile(path).OpenWrite(
            bufferSize: 4096,
            FileOptions.Asynchronous);
        await using var fileStreamDisposal = fileStream.ConfigureAwait(false);

        var writer = new CsvAsyncStreamWriter(fileStream, options, encoding, leaveOpen: true);
        await using var writerDisposal = writer.ConfigureAwait(false);
        var recordWriter = GetRecordWriter(options);
        await recordWriter.WriteRecordsAsync(writer, records, writeHeader && options.WriteHeader, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes an <see cref="IEnumerable{T}"/> sequence of records to a file using non-blocking async I/O.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask ToFileAsync(string path, IEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        cancellationToken.ThrowIfCancellationRequested();
        var fileStream = new CompressedFile(path).OpenWrite(
            bufferSize: 4096,
            FileOptions.Asynchronous);
        await using var fileStreamDisposal = fileStream.ConfigureAwait(false);

        var writer = new CsvAsyncStreamWriter(fileStream, options, encoding, leaveOpen: true);
        await using var writerDisposal = writer.ConfigureAwait(false);
        var recordWriter = GetRecordWriter(options);
        await recordWriter.WriteRecordsAsync(writer, records, writeHeader && options.WriteHeader, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes records to a stream using non-blocking async I/O.
    /// </summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="leaveOpen">When true, leaves the stream open after writing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask ToStreamAsync(Stream stream, IAsyncEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        var writer = new CsvAsyncStreamWriter(stream, options, encoding, leaveOpen);
        await using var writerDisposal = writer.ConfigureAwait(false);
        var recordWriter = GetRecordWriter(options);
        await recordWriter.WriteRecordsAsync(writer, records, writeHeader && options.WriteHeader, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes an <see cref="IEnumerable{T}"/> sequence of records to a stream using non-blocking async I/O.
    /// </summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="leaveOpen">When true, leaves the stream open after writing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask ToStreamAsync(Stream stream, IEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        var writer = new CsvAsyncStreamWriter(stream, options, encoding, leaveOpen);
        await using var writerDisposal = writer.ConfigureAwait(false);
        var recordWriter = GetRecordWriter(options);
        await recordWriter.WriteRecordsAsync(writer, records, writeHeader && options.WriteHeader, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    [RequiresUnreferencedCode("Fluent mapping uses reflection. Use [GenerateBinder] attribute for AOT/trimming support.")]
    [RequiresDynamicCode("Fluent mapping uses expression compilation. Use [GenerateBinder] attribute for AOT/trimming support.")]
    private CsvRecordWriter<T> GetRecordWriter(CsvWriteOptions options)
    {
        if (writeMapSource is null)
            return CsvRecordWriterFactory.GetWriter<T>(options);

        var columns = writeMapSource.BuildWriteColumns();
        var templates = new CsvRecordWriter<T>.WriterTemplate[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            var col = columns[i];
            templates[i] = new CsvRecordWriter<T>.WriterTemplate(
                col.MemberName,
                col.SourceType,
                col.HeaderName,
                col.ColumnIndex,
                col.Format,
                col.Getter,
                col.ExcludeFromWriteIfAllEmpty,
                col.Validation);
        }
        return CsvRecordWriter<T>.CreateFromTemplates(options, templates);
    }

    private CsvWriteOptions GetOptions()
    {
        return cachedOptions ??= new CsvWriteOptions
        {
            Delimiter = delimiter,
            Quote = quote,
            NewLine = newLine,
            QuoteStyle = quoteStyle,
            WriteHeader = writeHeader,
            ExcludeEmptyColumns = excludeEmptyColumns,
            Culture = culture,
            NullValue = nullValue,
            DateTimeFormat = dateTimeFormat,
            DateOnlyFormat = dateOnlyFormat,
            TimeOnlyFormat = timeOnlyFormat,
            TimeSpanFormat = timeSpanFormat,
            NumberFormat = numberFormat,
            MaxRowCount = maxRowCount,
            OnSerializeError = onSerializeError,
            InjectionProtection = injectionProtection,
            AdditionalDangerousChars = additionalDangerousChars,
            MaxOutputSize = maxOutputSize,
            MaxFieldSize = maxFieldSize,
            MaxColumnCount = maxColumnCount,
            WriteProgress = writeProgress,
            WriteProgressIntervalRows = writeProgressIntervalRows,
            ValidationMode = validationMode
        };
    }
}
