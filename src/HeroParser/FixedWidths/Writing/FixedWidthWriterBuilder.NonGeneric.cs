using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using HeroParser.Conversion;
using HeroParser.Internal;

namespace HeroParser.FixedWidths.Writing;

/// <summary>
/// Non-generic builder for manual row-by-row fixed-width writing and <see cref="IDataReader"/> export.
/// </summary>
public sealed class FixedWidthWriterBuilder
{
    private bool writeHeader;
    private string newLine = "\r\n";
    private char defaultPadChar = ' ';
    private FieldAlignment defaultAlignment = FieldAlignment.Left;
    private CultureInfo culture = CultureInfo.InvariantCulture;
    private string nullValue = "";
    private string? dateTimeFormat;
    private string? dateOnlyFormat;
    private string? timeOnlyFormat;
    private string? timeSpanFormat;
    private string? numberFormat;
    private Encoding encoding = Encoding.UTF8;
    private int? maxRowCount;
    private OverflowBehavior overflowBehavior = OverflowBehavior.Truncate;
    private long? maxOutputSize;

    // Cached options - invalidated when any setting changes
    private FixedWidthWriteOptions? cachedOptions;

    internal FixedWidthWriterBuilder() { }

    /// <summary>
    /// Sets the newline sequence.
    /// </summary>
    public FixedWidthWriterBuilder WithNewLine(string newLine)
    {
        this.newLine = newLine;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the default padding character.
    /// </summary>
    public FixedWidthWriterBuilder WithPadChar(char padChar)
    {
        defaultPadChar = padChar;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the default field alignment.
    /// </summary>
    public FixedWidthWriterBuilder WithAlignment(FieldAlignment alignment)
    {
        defaultAlignment = alignment;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures left alignment (default).
    /// </summary>
    public FixedWidthWriterBuilder AlignLeft()
    {
        defaultAlignment = FieldAlignment.Left;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures right alignment.
    /// </summary>
    public FixedWidthWriterBuilder AlignRight()
    {
        defaultAlignment = FieldAlignment.Right;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the culture for formatting.
    /// </summary>
    public FixedWidthWriterBuilder WithCulture(CultureInfo culture)
    {
        this.culture = culture ?? CultureInfo.InvariantCulture;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the culture for formatting using a culture name.
    /// </summary>
    public FixedWidthWriterBuilder WithCulture(string cultureName)
    {
        culture = CultureInfo.GetCultureInfo(cultureName);
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the null value representation.
    /// </summary>
    public FixedWidthWriterBuilder WithNullValue(string nullValue)
    {
        this.nullValue = nullValue ?? "";
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the DateTime format string.
    /// </summary>
    public FixedWidthWriterBuilder WithDateTimeFormat(string format)
    {
        dateTimeFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the DateOnly format string.
    /// </summary>
    public FixedWidthWriterBuilder WithDateOnlyFormat(string format)
    {
        dateOnlyFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the TimeOnly format string.
    /// </summary>
    public FixedWidthWriterBuilder WithTimeOnlyFormat(string format)
    {
        timeOnlyFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the <see cref="TimeSpan"/> format string.
    /// </summary>
    /// <param name="format">The format string (e.g., "c" or "g").</param>
    /// <returns>This builder for method chaining.</returns>
    public FixedWidthWriterBuilder WithTimeSpanFormat(string format)
    {
        timeSpanFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the format string for numeric values.
    /// </summary>
    public FixedWidthWriterBuilder WithNumberFormat(string format)
    {
        numberFormat = format;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the encoding for file output.
    /// </summary>
    public FixedWidthWriterBuilder WithEncoding(Encoding encoding)
    {
        this.encoding = encoding ?? Encoding.UTF8;
        return this;
    }

    /// <summary>
    /// Sets the overflow behavior when values exceed field width.
    /// </summary>
    public FixedWidthWriterBuilder WithOverflowBehavior(OverflowBehavior behavior)
    {
        overflowBehavior = behavior;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures truncation for values that exceed field width (default).
    /// </summary>
    public FixedWidthWriterBuilder TruncateOnOverflow()
    {
        overflowBehavior = OverflowBehavior.Truncate;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Configures throwing an exception when values exceed field width.
    /// </summary>
    public FixedWidthWriterBuilder ThrowOnOverflow()
    {
        overflowBehavior = OverflowBehavior.Throw;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the maximum total output size in characters (DoS protection).
    /// </summary>
    public FixedWidthWriterBuilder WithMaxOutputSize(long? maxSize)
    {
        maxOutputSize = maxSize;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Enables writing a header row when exporting from an <see cref="IDataReader"/>.
    /// </summary>
    public FixedWidthWriterBuilder WithHeader()
    {
        writeHeader = true;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Disables writing a header row when exporting from an <see cref="IDataReader"/> (default).
    /// </summary>
    public FixedWidthWriterBuilder WithoutHeader()
    {
        writeHeader = false;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of data rows to write (DoS protection).
    /// </summary>
    public FixedWidthWriterBuilder WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        cachedOptions = null;
        return this;
    }

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into a <see cref="TextWriter"/> in fixed-width format without reflection.
    /// </summary>
    public void ToWriter(TextWriter writer, IDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns, bool leaveOpen = true)
        => FixedWidth.WriteFromDataReader(writer, reader, columns, GetOptions(), leaveOpen);

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> into a <see cref="Stream"/> in fixed-width format without reflection.
    /// </summary>
    public void ToStream(Stream stream, IDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns, bool leaveOpen = true)
        => FixedWidth.WriteFromDataReader(stream, reader, columns, GetOptions(), encoding, leaveOpen);

    /// <summary>
    /// Streams rows from an <see cref="IDataReader"/> directly to a fixed-width file without reflection.
    /// </summary>
    public void ToFile(string path, IDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns)
        => FixedWidth.WriteFromDataReaderToFile(path, reader, columns, GetOptions(), encoding);

    /// <summary>
    /// Serializes rows from an <see cref="IDataReader"/> into a fixed-width string without reflection.
    /// </summary>
    public string ToText(IDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns)
        => FixedWidth.WriteFromDataReaderToText(reader, columns, GetOptions());

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> into a <see cref="Stream"/> in fixed-width format without reflection.
    /// </summary>
    public ValueTask ToStreamAsync(Stream stream, DbDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns, bool leaveOpen = true, CancellationToken cancellationToken = default)
        => FixedWidth.WriteFromDataReaderAsync(stream, reader, columns, GetOptions(), encoding, leaveOpen, cancellationToken);

    /// <summary>
    /// Asynchronously streams rows from a <see cref="DbDataReader"/> directly to a fixed-width file without reflection.
    /// </summary>
    public ValueTask ToFileAsync(string path, DbDataReader reader, IReadOnlyList<FixedWidthFieldDefinition> columns, CancellationToken cancellationToken = default)
        => FixedWidth.WriteFromDataReaderToFileAsync(path, reader, columns, GetOptions(), encoding, cancellationToken);

    /// <summary>
    /// Creates a writer for manual row-by-row writing.
    /// </summary>
    /// <param name="textWriter">The TextWriter to write to.</param>
    /// <param name="leaveOpen">When true, leaves the writer open.</param>
    /// <returns>A configured FixedWidthStreamWriter.</returns>
    public FixedWidthStreamWriter CreateWriter(TextWriter textWriter, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(textWriter);
        return new FixedWidthStreamWriter(textWriter, GetOptions(), leaveOpen);
    }

    /// <summary>
    /// Creates a writer for a file.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <returns>A configured FixedWidthStreamWriter.</returns>
    public FixedWidthStreamWriter CreateFileWriter(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var stream = new CompressedFile(path).OpenWrite();
        StreamWriter? streamWriter = null;
        try
        {
            streamWriter = new StreamWriter(stream, encoding);
            return new FixedWidthStreamWriter(streamWriter, GetOptions(), leaveOpen: false);
        }
        catch
        {
            if (streamWriter is not null)
                streamWriter.Dispose();
            else
                stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a writer for a stream.
    /// </summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="leaveOpen">When true, leaves the stream open.</param>
    /// <returns>A configured FixedWidthStreamWriter.</returns>
    public FixedWidthStreamWriter CreateStreamWriter(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var streamWriter = new StreamWriter(stream, encoding, bufferSize: 16 * 1024, leaveOpen: leaveOpen);
        return new FixedWidthStreamWriter(streamWriter, GetOptions(), leaveOpen: false);
    }

    private FixedWidthWriteOptions GetOptions()
    {
        return cachedOptions ??= new FixedWidthWriteOptions
        {
            WriteHeader = writeHeader,
            NewLine = newLine,
            DefaultPadChar = defaultPadChar,
            DefaultAlignment = defaultAlignment,
            Culture = culture,
            NullValue = nullValue,
            DateTimeFormat = dateTimeFormat,
            DateOnlyFormat = dateOnlyFormat,
            TimeOnlyFormat = timeOnlyFormat,
            TimeSpanFormat = timeSpanFormat,
            NumberFormat = numberFormat,
            MaxRowCount = maxRowCount,
            OverflowBehavior = overflowBehavior,
            MaxOutputSize = maxOutputSize
        };
    }
}
