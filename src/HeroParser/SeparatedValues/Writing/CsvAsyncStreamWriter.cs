using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
#if NET6_0_OR_GREATER
using System.Threading.Tasks.Sources;
#endif
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// High-performance async CSV writer that writes to a <see cref="Stream"/> without blocking.
/// </summary>
/// <remarks>
/// <para>
/// Uses per-instance pools for buffer management to minimize allocations and isolate pooled buffers.
/// Supports all <see cref="CsvWriteOptions"/> including quote styles, injection protection,
/// and DoS protection limits.
/// </para>
/// <para>
/// Thread-Safety: This class is not thread-safe. Do not call methods concurrently.
/// </para>
/// </remarks>
public sealed partial class CsvAsyncStreamWriter : IAsyncDisposable
{
    private readonly Stream stream;
    private readonly CsvWriteOptions options;
    private readonly bool leaveOpen;
    private readonly Encoding encoding;

    // Cached options for hot path access
    private readonly char delimiter;
    private readonly char quote;
    private readonly ReadOnlyMemory<char> newLineMemory;
    private readonly QuoteStyle quoteStyle;
    private readonly CultureInfo culture;
    private readonly CsvValueFormatter valueFormatter;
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
    // True when a field that needs neither quotes nor injection protection is written as it is.
    private readonly bool writesPlainFields;

    private readonly ArrayPool<char> charPool;
    private readonly ArrayPool<byte> bytePool;
    // State tracking
    private char[] charBuffer;
    private int charBufferPosition;
    private byte[] byteBuffer;
    private bool isFirstFieldInRow;
    private bool haveWrittenPreamble;
    private bool disposed;
    private long totalCharsWritten;
    private int currentRowColumnCount;

    /// <summary>
    /// Gets the total number of characters written to the underlying stream.
    /// </summary>
    public long CharsWritten => totalCharsWritten + charBufferPosition;

    /// <summary>
    /// Gets the CultureInfo used by the writer.
    /// </summary>
    public CultureInfo Culture => options.Culture;

    internal string NullValue => options.NullValue;

    internal string? NumberFormat => options.NumberFormat;

    internal int? MaxRowCount => options.MaxRowCount;

    private const int DEFAULT_CHAR_BUFFER_SIZE = 16 * 1024; // 16KB chars
    private const int DEFAULT_BYTE_BUFFER_SIZE = 16 * 1024; // 16KB bytes
    private const int MAX_STACK_ALLOC_SIZE = 256;

    /// <summary>
    /// Creates a new async CSV writer that writes to the specified stream.
    /// </summary>
    /// <param name="stream">The underlying stream to write CSV output to.</param>
    /// <param name="options">Writer options; defaults to <see cref="CsvWriteOptions.Default"/>.</param>
    /// <param name="encoding">Text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the <paramref name="stream"/> is not disposed.</param>
    public CsvAsyncStreamWriter(Stream stream, CsvWriteOptions? options = null, Encoding? encoding = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);

        this.stream = stream;
        this.options = options ?? CsvWriteOptions.Default;
        this.options.Validate();
        this.encoding = encoding ?? Encoding.UTF8;
        this.leaveOpen = leaveOpen;

        // Cache frequently accessed options to avoid property access overhead in hot paths
        delimiter = this.options.Delimiter;
        quote = this.options.Quote;
        newLineMemory = this.options.NewLine.AsMemory();
        quoteStyle = this.options.QuoteStyle;
        culture = this.options.Culture;
        valueFormatter = new(culture);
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
        writesPlainFields = quoteStyle == QuoteStyle.WhenNeeded && !maxFieldSize.HasValue;

        // Use shared pool for better memory efficiency - arrays are always cleared on return
        charPool = ArrayPool<char>.Shared;
        bytePool = ArrayPool<byte>.Shared;
        charBuffer = RentCharBuffer(DEFAULT_CHAR_BUFFER_SIZE);
        byteBuffer = RentByteBuffer(DEFAULT_BYTE_BUFFER_SIZE);
        // Note: byteBuffer doesn't need clearing as it's overwritten during encoding
        charBufferPosition = 0;
        isFirstFieldInRow = true;
        haveWrittenPreamble = this.encoding.Preamble.IsEmpty || (stream.CanSeek && stream.Position > 0);
        totalCharsWritten = 0;
        currentRowColumnCount = 0;
    }

    /// <summary>Remembers the position where the next row starts.</summary>
    internal CsvRowMark MarkRow() => new(totalCharsWritten, charBufferPosition);

    /// <summary>Drops the unfinished row that began at the mark, unless part of it has already left the buffer.</summary>
    internal void DiscardRow(CsvRowMark mark)
    {
        if (disposed || totalCharsWritten != mark.FlushedChars)
            return;

        charBufferPosition = mark.BufferPosition;
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
    }

    /// <summary>
    /// Asynchronously writes a single field value, adding delimiter if needed.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask WriteFieldAsync(string? value, CancellationToken cancellationToken = default)
        => WriteFieldCoreAsync(value.AsMemory(), cancellationToken);

    /// <summary>
    /// Asynchronously writes a single field value from a span, adding delimiter if needed.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public ValueTask WriteFieldAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken = default)
        => WriteFieldCoreAsync(value, cancellationToken);

    /// <summary>
    /// Asynchronously writes a byte array field encoded as Base64, using a reversible <c>base64:</c> prefix when injection protection is active and the payload starts with a dangerous character.
    /// </summary>
    /// <param name="value">The byte array value to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask WriteBase64FieldAsync(byte[]? value, CancellationToken cancellationToken = default)
    {
        if (value is null)
            return WriteFieldCoreAsync(nullValue.AsMemory(), cancellationToken);

        return WriteFieldCoreAsync(FormatBase64Field(value).AsMemory(), cancellationToken);
    }

    private string FormatBase64Field(byte[] bytes)
    {
        if (bytes.Length == 0)
            return Utf8SpanParser.EMPTY_BASE64_TOKEN;

        string b64 = Convert.ToBase64String(bytes);
        return injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(b64.AsSpan())
            ? Utf8SpanParser.EMPTY_BASE64_TOKEN + b64
            : b64;
    }

    private ValueTask WriteFieldCoreAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        return TryWritePlainField(value.Span) ? ValueTask.CompletedTask : WriteFieldSlowAsync(value, cancellationToken);
    }

    /// <summary>Writes a field that fits in the buffer as it is, which needs no async work.</summary>
    private bool TryWritePlainField(ReadOnlySpan<char> value)
    {
        if (!writesPlainFields ||
            currentRowColumnCount >= maxColumnCount ||
            charBuffer.Length - charBufferPosition <= value.Length ||
            (injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(value)) ||
            quoting.AnalyzeFieldForQuoting(value).needsQuoting)
        {
            return false;
        }

        currentRowColumnCount++;
        if (!isFirstFieldInRow)
            charBuffer[charBufferPosition++] = delimiter;
        isFirstFieldInRow = false;

        value.CopyTo(charBuffer.AsSpan(charBufferPosition));
        charBufferPosition += value.Length;
        return true;
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFieldSlowAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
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
            await WriteDelimiterAsync(cancellationToken).ConfigureAwait(false);
        }
        isFirstFieldInRow = false;

        await WriteFieldValueAsync(value, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asynchronously writes an Int32 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(int value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes an Int64 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(long value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes an Int16 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(short value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a UInt16 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(ushort value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a Byte field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(byte value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes an SByte field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(sbyte value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a UInt32 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(uint value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a UInt64 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(ulong value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a Double field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(double value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a Float field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(float value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a Decimal field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(decimal value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>Asynchronously writes a Boolean field directly.</summary>
    public ValueTask WriteFieldAsync(bool value, CancellationToken cancellationToken = default)
        => WriteFieldAsync(value ? "True".AsMemory() : "False".AsMemory(), cancellationToken);

    /// <summary>Asynchronously writes a DateTime field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(DateTime value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: dateTimeFormat, cancellationToken);

    /// <summary>Asynchronously writes a DateTimeOffset field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(DateTimeOffset value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: dateTimeFormat, cancellationToken);

    /// <summary>Asynchronously writes a DateOnly field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(DateOnly value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: dateOnlyFormat, cancellationToken);

    /// <summary>Asynchronously writes a TimeOnly field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(TimeOnly value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: timeOnlyFormat, cancellationToken);

    /// <summary>Asynchronously writes a TimeSpan field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(TimeSpan value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: timeSpanFormat, cancellationToken);

    /// <summary>Asynchronously writes a Char field directly without heap string allocation.</summary>
    public ValueTask WriteFieldAsync(char value, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
        {
            if (charBufferPosition + 1 <= charBuffer.Length)
            {
                charBuffer[charBufferPosition++] = delimiter;
            }
            else
            {
                isFirstFieldInRow = false;
                return WriteCharAfterDelimiterSlowAsync(value, cancellationToken);
            }
        }
        isFirstFieldInRow = false;

        if (TryWriteCharFast(value))
            return ValueTask.CompletedTask;

        return WriteCharSlowAsync(value, cancellationToken);
    }

    private bool TryWriteCharFast(char value)
    {
        if (maxFieldSize.HasValue && 1 > maxFieldSize.Value)
        {
            throw new CsvException(
                CsvErrorCode.FieldSizeExceeded,
                $"Field size 1 exceeds maximum of {maxFieldSize.Value}");
        }

        if (quoteStyle != QuoteStyle.Always &&
            injectionProtection == CsvInjectionProtection.None &&
            (quoteStyle == QuoteStyle.Never ||
             (value != delimiter && value != quote && value != '\r' && value != '\n')) &&
            charBufferPosition + 1 <= charBuffer.Length)
        {
            charBuffer[charBufferPosition++] = value;
            return true;
        }

        return false;
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteCharAfterDelimiterSlowAsync(char value, CancellationToken cancellationToken)
    {
        await WriteDelimiterAsync(cancellationToken).ConfigureAwait(false);
        if (!TryWriteCharFast(value))
        {
            await WriteCharSlowAsync(value, cancellationToken).ConfigureAwait(false);
        }
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteCharSlowAsync(char value, CancellationToken cancellationToken)
    {
        bool prefixDangerous = injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField([value]);
        int length = prefixDangerous ? 6 : 1;
        char[] rented = charPool.Rent(length);
        if (prefixDangerous)
        {
            rented[0] = 'c';
            rented[1] = 'h';
            rented[2] = 'a';
            rented[3] = 'r';
            rented[4] = ':';
            rented[5] = value;
        }
        else
        {
            rented[0] = value;
        }
        try
        {
            await WriteFieldValueAsync(rented.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            charPool.Return(rented, clearArray: true);
        }
    }

    /// <summary>Asynchronously writes a Half field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(Half value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: numberFormat, cancellationToken);

    /// <summary>Asynchronously writes an Int128 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(Int128 value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: numberFormat, cancellationToken);

    /// <summary>Asynchronously writes a UInt128 field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(UInt128 value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: numberFormat, cancellationToken);

    /// <summary>Asynchronously writes a Guid field directly without boxing.</summary>
    public ValueTask WriteFieldAsync(Guid value, CancellationToken cancellationToken = default)
        => WriteSpanFormattableFieldAsync(value, format: null, cancellationToken);

    /// <summary>
    /// Asynchronously writes an <see cref="ISpanFormattable"/> field directly with an explicit format string without boxing.
    /// </summary>
    /// <typeparam name="T">The span-formattable value type.</typeparam>
    /// <param name="value">The value to write.</param>
    /// <param name="format">Optional format string; when <see langword="null"/>, default formatting is used.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask WriteFieldAsync<T>(T value, string? format, CancellationToken cancellationToken = default)
        where T : ISpanFormattable
        => WriteSpanFormattableFieldAsync(value, format, cancellationToken);

    internal ValueTask WriteFormattedFieldAsync(object? value, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row exceeds maximum column count of {maxColumnCount.Value}");
        }

        if (!isFirstFieldInRow)
        {
            if (charBufferPosition + 1 <= charBuffer.Length)
            {
                charBuffer[charBufferPosition++] = delimiter;
            }
            else
            {
                isFirstFieldInRow = false;
                return WriteFormattedFieldSlowAsync(value, cancellationToken);
            }
        }
        isFirstFieldInRow = false;

        return WriteFormattedValueAsync(value, format: null, cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFormattedFieldSlowAsync(object? value, CancellationToken cancellationToken)
    {
        await WriteDelimiterAsync(cancellationToken).ConfigureAwait(false);
        await WriteFormattedValueAsync(value, format: null, cancellationToken).ConfigureAwait(false);
    }
}
