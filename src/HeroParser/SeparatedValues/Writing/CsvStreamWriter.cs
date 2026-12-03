using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// High-performance, low-allocation CSV writer that writes to a <see cref="TextWriter"/>.
/// </summary>
/// <remarks>
/// Uses per-instance pools for buffer management to minimize allocations and avoid shared pool contamination.
/// Call <see cref="Dispose"/> or use a <c>using</c> statement to return pooled buffers.
/// </remarks>
public sealed partial class CsvStreamWriter : IDisposable, IAsyncDisposable
{
    private readonly ArrayPool<char> charPool;
    private readonly TextWriter writer;
    private readonly CsvWriteOptions options;
    private readonly bool leaveOpen;

    // Cached options for hot path access
    private readonly char delimiter;
    private readonly char quote;
    private readonly string newLine;
    private readonly QuoteStyle quoteStyle;
    private readonly CultureInfo culture;
    private readonly string nullValue;
    private readonly string? dateTimeFormat;
    private readonly string? timeSpanFormat;
    private readonly string? numberFormat;
#if NET6_0_OR_GREATER
    private readonly string? dateOnlyFormat;
    private readonly string? timeOnlyFormat;
#endif

    // Security and DoS protection
    private readonly CsvInjectionProtection injectionProtection;
    private readonly CsvWriterQuoting quoting;
    private readonly long? maxOutputSize;
    private readonly int? maxFieldSize;
    private readonly int? maxColumnCount;

    // State tracking
    private char[] buffer;
    private int bufferPosition;
    private bool isFirstFieldInRow;
    private bool disposed;
    private long totalCharsWritten;
    private int currentRowColumnCount;

    /// <summary>
    /// Gets the total number of characters written to the underlying writer.
    /// </summary>
    public long CharsWritten => totalCharsWritten + bufferPosition;

    /// <summary>
    /// Gets the CultureInfo used by the writer.
    /// </summary>
    public CultureInfo Culture => options.Culture;

    internal string NullValue => options.NullValue;

    internal string? NumberFormat => options.NumberFormat;

    internal int? MaxRowCount => options.MaxRowCount;

    private const int DEFAULT_BUFFER_SIZE = 16 * 1024; // 16KB
    private const int MAX_STACK_ALLOC_SIZE = 256;

    /// <summary>
    /// Creates a new CSV writer that writes to the specified <see cref="TextWriter"/>.
    /// </summary>
    /// <param name="writer">The underlying writer to write CSV output to.</param>
    /// <param name="options">Writer options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the <paramref name="writer"/> is not disposed.</param>
    public CsvStreamWriter(TextWriter writer, CsvWriteOptions? options = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(writer);

        this.writer = writer;
        this.options = options ?? CsvWriteOptions.Default;
        this.options.Validate();
        this.leaveOpen = leaveOpen;

        // Cache frequently accessed options to avoid property access overhead in hot paths
        delimiter = this.options.Delimiter;
        quote = this.options.Quote;
        newLine = this.options.NewLine;
        quoteStyle = this.options.QuoteStyle;
        culture = this.options.Culture;
        nullValue = this.options.NullValue;
        dateTimeFormat = this.options.DateTimeFormat;
        timeSpanFormat = this.options.TimeSpanFormat;
        numberFormat = this.options.NumberFormat;
#if NET6_0_OR_GREATER
        dateOnlyFormat = this.options.DateOnlyFormat;
        timeOnlyFormat = this.options.TimeOnlyFormat;
#endif

        // Security and DoS protection options
        injectionProtection = this.options.InjectionProtection;
        quoting = new(delimiter, quote, this.options.AdditionalDangerousChars);
        maxOutputSize = this.options.MaxOutputSize;
        maxFieldSize = this.options.MaxFieldSize;
        maxColumnCount = this.options.MaxColumnCount;

        // Use shared pool for better memory efficiency - arrays are always cleared on return
        charPool = ArrayPool<char>.Shared;
        buffer = RentBuffer(DEFAULT_BUFFER_SIZE);
        bufferPosition = 0;
        isFirstFieldInRow = true;
        totalCharsWritten = 0;
        currentRowColumnCount = 0;
    }

    /// <summary>
    /// Writes a single field value, adding delimiter if needed.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    public void WriteField(string? value)
    {
        if (value is null)
        {
            WriteField([]);
        }
        else
        {
            WriteField(value.AsSpan());
        }
    }

    /// <summary>
    /// Writes a single field value from a span, adding delimiter if needed.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    public void WriteField(ReadOnlySpan<char> value)
    {
        ThrowIfDisposed();

        // Check column count limit
        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
        {
            WriteDelimiter();
        }
        isFirstFieldInRow = false;

        WriteFieldValue(value);
    }

    internal void WriteQuotedEmptyField()
    {
        ThrowIfDisposed();

        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
        {
            WriteDelimiter();
        }
        isFirstFieldInRow = false;

        EnsureCapacity(2);
        buffer[bufferPosition++] = quote;
        buffer[bufferPosition++] = quote;
    }

    internal void WriteUnquotedEmptyField()
    {
        ThrowIfDisposed();

        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
        {
            WriteDelimiter();
        }
        isFirstFieldInRow = false;
    }

    /// <summary>
    /// Writes a byte array field encoded as Base64, using a reversible <c>base64:</c> prefix when injection protection is active and the payload starts with a dangerous character.
    /// </summary>
    /// <param name="value">The byte array value to write.</param>
    public void WriteBase64Field(byte[]? value)
    {
        if (value is null)
        {
            WriteField(nullValue.AsSpan());
            return;
        }

        ThrowIfDisposed();

        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
        {
            WriteDelimiter();
        }
        isFirstFieldInRow = false;

        WriteBase64FieldValue(value);
    }

    private void WriteBase64FieldValue(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            WriteFieldValue(Utf8SpanParser.EMPTY_BASE64_TOKEN.AsSpan());
            return;
        }

        string b64 = Convert.ToBase64String(bytes);
        if (injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(b64.AsSpan()))
            WriteFieldValue((Utf8SpanParser.EMPTY_BASE64_TOKEN + b64).AsSpan());
        else
            WriteFieldValue(b64.AsSpan());
    }

    /// <summary>Writes an Int32 field directly to the CSV output without boxing.</summary>
    public void WriteField(int value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 32);

    /// <summary>Writes an Int64 field directly to the CSV output without boxing.</summary>
    public void WriteField(long value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 32);

    /// <summary>Writes an Int16 field directly to the CSV output without boxing.</summary>
    public void WriteField(short value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 16);

    /// <summary>Writes a UInt16 field directly to the CSV output without boxing.</summary>
    public void WriteField(ushort value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 16);

    /// <summary>Writes a Byte field directly to the CSV output without boxing.</summary>
    public void WriteField(byte value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 16);

    /// <summary>Writes an SByte field directly to the CSV output without boxing.</summary>
    public void WriteField(sbyte value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 16);

    /// <summary>Writes a UInt32 field directly to the CSV output without boxing.</summary>
    public void WriteField(uint value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 32);

    /// <summary>Writes a UInt64 field directly to the CSV output without boxing.</summary>
    public void WriteField(ulong value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 32);

    /// <summary>Writes a Double field directly to the CSV output without boxing.</summary>
    public void WriteField(double value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 64);

    /// <summary>Writes a Float field directly to the CSV output without boxing.</summary>
    public void WriteField(float value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 32);

    /// <summary>Writes a Decimal field directly to the CSV output without boxing.</summary>
    public void WriteField(decimal value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 64);

    /// <summary>Writes a Boolean field directly to the CSV output.</summary>
    public void WriteField(bool value) => WriteField(value ? "True".AsSpan() : "False".AsSpan());

    /// <summary>Writes a DateTime field directly to the CSV output without boxing.</summary>
    public void WriteField(DateTime value) => WriteSpanFormattableField(value, format: dateTimeFormat, stackAllocSize: 64);

    /// <summary>Writes a DateTimeOffset field directly to the CSV output without boxing.</summary>
    public void WriteField(DateTimeOffset value) => WriteSpanFormattableField(value, format: dateTimeFormat, stackAllocSize: 64);

    /// <summary>Writes a DateOnly field directly to the CSV output without boxing.</summary>
    public void WriteField(DateOnly value) => WriteSpanFormattableField(value, format: dateOnlyFormat, stackAllocSize: 32);

    /// <summary>Writes a TimeOnly field directly to the CSV output without boxing.</summary>
    public void WriteField(TimeOnly value) => WriteSpanFormattableField(value, format: timeOnlyFormat, stackAllocSize: 32);

    /// <summary>Writes a TimeSpan field directly to the CSV output without boxing.</summary>
    public void WriteField(TimeSpan value) => WriteSpanFormattableField(value, format: timeSpanFormat, stackAllocSize: 64);

    /// <summary>Writes a Char field directly to the CSV output without boxing.</summary>
    public void WriteField(char value)
    {
        ThrowIfDisposed();

        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
            WriteDelimiter();
        isFirstFieldInRow = false;

        WriteCharFieldValue(value);
    }

    private void WriteCharFieldValue(char value)
    {
        Span<char> single = [value];
        if (injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(single))
        {
            Span<char> prefixed = ['c', 'h', 'a', 'r', ':', value];
            WriteFieldValue(prefixed);
        }
        else
        {
            WriteFieldValue(single);
        }
    }

    /// <summary>Writes a Half field directly to the CSV output without boxing.</summary>
    public void WriteField(Half value) => WriteSpanFormattableField(value, format: numberFormat, stackAllocSize: 32);

    /// <summary>Writes an Int128 field directly to the CSV output without boxing.</summary>
    public void WriteField(Int128 value) => WriteSpanFormattableField(value, format: numberFormat, stackAllocSize: 64);

    /// <summary>Writes a UInt128 field directly to the CSV output without boxing.</summary>
    public void WriteField(UInt128 value) => WriteSpanFormattableField(value, format: numberFormat, stackAllocSize: 64);

    /// <summary>Writes a Guid field directly to the CSV output without boxing.</summary>
    public void WriteField(Guid value) => WriteSpanFormattableField(value, format: null, stackAllocSize: 40);

    /// <summary>
    /// Writes an <see cref="ISpanFormattable"/> field directly to the CSV output with an explicit format string without boxing.
    /// </summary>
    /// <typeparam name="T">The span-formattable value type.</typeparam>
    /// <param name="value">The value to write.</param>
    /// <param name="format">Optional format string; when <see langword="null"/>, default formatting is used.</param>
    public void WriteField<T>(T value, string? format) where T : ISpanFormattable
        => WriteSpanFormattableField(value, format, stackAllocSize: 128);

    internal void WriteFormattedField(object? value)
    {
        ThrowIfDisposed();
        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
        {
            WriteDelimiter();
        }
        isFirstFieldInRow = false;

        WriteFormattedValue(value);
    }

    /// <summary>
    /// Writes a row with multiple string values.
    /// </summary>
    /// <param name="values">The field values for the row.</param>
    public void WriteRow(params string?[] values)
    {
        ThrowIfDisposed();

        // Check column count limit
        if (maxColumnCount.HasValue && values.Length > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row has {values.Length} columns, exceeds maximum of {maxColumnCount.Value}");
        }

        if (!maxFieldSize.HasValue &&
            injectionProtection == CsvInjectionProtection.None &&
            quoteStyle == QuoteStyle.WhenNeeded)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0) WriteDelimiter();
                var value = values[i].AsSpan();
                if (!value.IsEmpty)
                {
                    var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(value);
                    if (needsQuoting)
                    {
                        WriteQuotedFieldWithKnownQuoteCount(value, quoteCount);
                    }
                    else
                    {
                        WriteUnquotedField(value);
                    }
                }
            }
        }
        else
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0) WriteDelimiter();
                WriteFieldValue(values[i].AsSpan());
            }
        }
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
        WriteNewLine();
    }

    /// <summary>
    /// Writes a row with multiple values, formatting each according to options.
    /// </summary>
    /// <param name="values">The field values for the row.</param>
    public void WriteRow(params object?[] values)
    {
        ThrowIfDisposed();

        // Check column count limit
        if (maxColumnCount.HasValue && values.Length > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row has {values.Length} columns, exceeds maximum of {maxColumnCount.Value}");
        }

        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) WriteDelimiter();
            WriteFormattedValue(values[i]);
        }
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
        WriteNewLine();
    }

    /// <summary>
    /// Writes a row with values from a span, formatting each according to options.
    /// </summary>
    /// <param name="values">The field values for the row.</param>
    public void WriteRow(ReadOnlySpan<object?> values)
    {
        ThrowIfDisposed();

        // Check column count limit
        if (maxColumnCount.HasValue && values.Length > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row has {values.Length} columns, exceeds maximum of {maxColumnCount.Value}");
        }

        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) WriteDelimiter();
            WriteFormattedValue(values[i]);
        }
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
        WriteNewLine();
    }

    /// <summary>
    /// Writes a row with values and their corresponding format strings.
    /// </summary>
    /// <param name="values">The field values for the row.</param>
    /// <param name="formats">The format strings for each field (null for default formatting).</param>
    internal void WriteRowWithFormats(ReadOnlySpan<object?> values, ReadOnlySpan<string?> formats)
    {
        ThrowIfDisposed();

        // Check column count limit
        if (maxColumnCount.HasValue && values.Length > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row has {values.Length} columns, exceeds maximum of {maxColumnCount.Value}");
        }

        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) WriteDelimiter();
            var format = i < formats.Length ? formats[i] : null;
            WriteFormattedValueWithFormat(values[i], format);
        }
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
        WriteNewLine();
    }

    /// <summary>
    /// Ends the current row by writing a newline.
    /// </summary>
    public void EndRow()
    {
        ThrowIfDisposed();
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
        WriteNewLine();
    }

    /// <summary>
    /// Flushes the internal buffer to the underlying writer.
    /// </summary>
    public void Flush()
    {
        ThrowIfDisposed();
        FlushBuffer();
        writer.Flush();
    }

    /// <summary>
    /// Asynchronously flushes the internal buffer to the underlying writer.
    /// </summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await FlushBufferAsync(cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Flushes the buffer and releases resources.
    /// </summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        try
        {
            FlushBuffer();
        }
        finally
        {
            ReturnBuffer(buffer);
            buffer = null!;

            if (!leaveOpen)
            {
                writer.Dispose();
            }
        }
    }

    /// <summary>
    /// Asynchronously flushes the buffer and releases resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;

        try
        {
            await FlushBufferAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            ReturnBuffer(buffer);
            buffer = null!;

            if (!leaveOpen)
            {
                if (writer is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    writer.Dispose();
                }
            }
        }
    }
}
