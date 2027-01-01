using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using HeroParser.Internal;

namespace HeroParser.FixedWidths.Writing;

/// <summary>
/// High-performance, low-allocation fixed-width writer that writes to a <see cref="TextWriter"/>.
/// </summary>
/// <remarks>
/// Uses per-instance pools for buffer management to minimize allocations and isolate pooled buffers.
/// Call <see cref="Dispose"/> or use a <c>using</c> statement to return pooled buffers.
/// </remarks>
public sealed class FixedWidthStreamWriter : IDisposable, IAsyncDisposable
{
    private readonly ArrayPool<char> charPool;
    private readonly TextWriter writer;
    private readonly FixedWidthFieldFormatter formatter;
    private readonly bool leaveOpen;

    // Cached options for hot path access
    private readonly char defaultPadChar;
    private readonly FieldAlignment defaultAlignment;
    private readonly string newLine;
    private readonly CultureInfo culture;
    private readonly string nullValue;
    private readonly string? dateTimeFormat;
    private readonly string? numberFormat;

    // DoS protection
    private readonly long? maxOutputSize;

    // State tracking
    private char[] buffer;
    private int bufferPosition;
    private bool disposed;
    private long totalCharsWritten;

    // The record that a generated writer is writing.
    private int recordStart;
    private FixedWidthFieldRange[]? recordRanges;
    private int checkedRanges;
    private bool isOutOfRange;

    private const int DEFAULT_BUFFER_SIZE = 16 * 1024; // 16KB
    private const int MAX_STACK_ALLOC_SIZE = 256;

    /// <summary>
    /// Creates a new fixed-width writer that writes to the specified <see cref="TextWriter"/>.
    /// </summary>
    /// <param name="writer">The underlying writer to write fixed-width output to.</param>
    /// <param name="options">Writer options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the <paramref name="writer"/> is not disposed.</param>
    public FixedWidthStreamWriter(TextWriter writer, FixedWidthWriteOptions? options = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(writer);

        this.writer = writer;
        Options = options ?? FixedWidthWriteOptions.Default;
        Options.Validate();
        this.leaveOpen = leaveOpen;
        formatter = new FixedWidthFieldFormatter(Options);

        // Cache frequently accessed options
        defaultPadChar = Options.DefaultPadChar;
        defaultAlignment = Options.DefaultAlignment;
        newLine = Options.NewLine;
        culture = Options.Culture;
        nullValue = Options.NullValue;
        dateTimeFormat = Options.DateTimeFormat;
        numberFormat = Options.NumberFormat;

        // DoS protection
        maxOutputSize = Options.MaxOutputSize;

        // Use shared pool for better memory efficiency - arrays are always cleared on return
        charPool = ArrayPool<char>.Shared;
        buffer = RentBuffer(DEFAULT_BUFFER_SIZE);
        bufferPosition = 0;
        totalCharsWritten = 0;
    }

    /// <summary>
    /// Writes a single field value with the specified width.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    /// <param name="width">The fixed width of the field.</param>
    /// <param name="alignment">Optional alignment override.</param>
    /// <param name="padChar">Optional padding character override.</param>
    public void WriteField(string? value, int width, FieldAlignment? alignment = null, char? padChar = null)
    {
        WriteField(value.AsSpan(), width, alignment, padChar);
    }

    internal FixedWidthWriteOptions Options { get; }

    /// <summary>
    /// Makes room for a whole record, so that nothing of it reaches the output before the record is complete.
    /// </summary>
    /// <param name="recordLength">The length of the record.</param>
    /// <param name="ranges">The ranges that numbers must lie in, in the order of the fields, or null if none has one.</param>
    internal void BeginRecord(int recordLength, FixedWidthFieldRange[]? ranges)
    {
        ThrowIfDisposed();
        EnsureCapacity(recordLength);
        recordStart = bufferPosition;
        recordRanges = ranges;
        checkedRanges = 0;
        isOutOfRange = false;
    }

    /// <summary>
    /// Ends a record. Returns <see langword="false"/>, with nothing left of the record, if it failed or one of its
    /// numbers lies outside its range.
    /// </summary>
    internal bool EndRecord(bool succeeded)
    {
        recordRanges = null;
        if (succeeded && !isOutOfRange)
            return true;

        bufferPosition = recordStart;
        return false;
    }

    // The ranges are in the order of the fields, so only the next one can belong to this field.
    private void CheckRange<T>(T value)
    {
        if (checkedRanges < recordRanges!.Length && recordRanges[checkedRanges].Start == bufferPosition - recordStart)
            isOutOfRange |= !recordRanges[checkedRanges++].Range.Contains(value);
    }

    /// <summary>
    /// Sends the buffer to the output if the next record does not fit. Without this, an asynchronous write would
    /// block on the output each time the buffer is full.
    /// </summary>
    internal ValueTask MakeRoomAsync(int recordLength, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return bufferPosition + (long)recordLength + newLine.Length > buffer.Length
            ? FlushBufferAsync(cancellationToken)
            : ValueTask.CompletedTask;
    }

    internal string NullValue => Options.NullValue;

    internal string? NumberFormat => Options.NumberFormat;

    internal int? MaxRowCount => Options.MaxRowCount;

    internal void WriteFloatField(float value, int width, FieldAlignment alignment, char padChar)
    {
        ThrowIfDisposed();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        WriteSpanFormattableDirectly(value, width, alignment, padChar, numberFormat);
    }

    internal void WriteInt16Field(short value, int width, FieldAlignment alignment, char padChar)
    {
        ThrowIfDisposed();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        WriteSpanFormattableDirectly(value, width, alignment, padChar, numberFormat);
    }

    internal void WriteByteField(byte value, int width, FieldAlignment alignment, char padChar)
    {
        ThrowIfDisposed();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        WriteSpanFormattableDirectly(value, width, alignment, padChar, numberFormat);
    }

    /// <summary>
    /// Writes a single field value from a span with the specified width.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    /// <param name="width">The fixed width of the field.</param>
    /// <param name="alignment">Optional alignment override.</param>
    /// <param name="padChar">Optional padding character override.</param>
    public void WriteField(ReadOnlySpan<char> value, int width, FieldAlignment? alignment = null, char? padChar = null)
    {
        ThrowIfDisposed();

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        }

        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;

        WriteFieldValue(value, width, align, pad);
    }

    /// <summary>
    /// Writes an integer value with the specified width without boxing.
    /// </summary>
    public void WriteField(int value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;
        WriteSpanFormattableDirectly(value, width, align, pad, format ?? numberFormat);
    }

    /// <summary>
    /// Writes a long value with the specified width without boxing.
    /// </summary>
    public void WriteField(long value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;
        WriteSpanFormattableDirectly(value, width, align, pad, format ?? numberFormat);
    }

    /// <summary>
    /// Writes a double value with the specified width without boxing.
    /// </summary>
    public void WriteField(double value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;
        WriteSpanFormattableDirectly(value, width, align, pad, format ?? numberFormat);
    }

    /// <summary>
    /// Writes a decimal value with the specified width without boxing.
    /// </summary>
    public void WriteField(decimal value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;
        WriteSpanFormattableDirectly(value, width, align, pad, format ?? numberFormat);
    }

    /// <summary>
    /// Writes a boolean value with the specified width without boxing.
    /// </summary>
    public void WriteField(bool value, int width, FieldAlignment? alignment = null, char? padChar = null)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;
        WriteFieldValue(value ? "True".AsSpan() : "False".AsSpan(), width, align, pad);
    }

    /// <summary>
    /// Writes a DateTime value with the specified width without boxing.
    /// </summary>
    public void WriteField(DateTime value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;
        WriteSpanFormattableDirectly(value, width, align, pad, format ?? dateTimeFormat);
    }

    /// <summary>
    /// Writes a Guid value with the specified width without boxing.
    /// </summary>
    public void WriteField(Guid value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;
        WriteSpanFormattableDirectly(value, width, align, pad, format);
    }

    /// <summary>
    /// Writes a formatted value with the specified width.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="width">The fixed width of the field.</param>
    /// <param name="alignment">Optional alignment override.</param>
    /// <param name="padChar">Optional padding character override.</param>
    /// <param name="format">Optional format string.</param>
    public void WriteField(object? value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null)
    {
        ThrowIfDisposed();

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        }

        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;

        WriteFormattedValue(value, width, align, pad, format);
    }

    /// <summary>
    /// Ends the current row by writing a newline.
    /// </summary>
    public void EndRow()
    {
        ThrowIfDisposed();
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteNewLine()
    {
        EnsureCapacity(newLine.Length);
        newLine.CopyTo(buffer.AsSpan(bufferPosition));
        bufferPosition += newLine.Length;
    }

    private void WriteFieldValue(ReadOnlySpan<char> value, int width, FieldAlignment alignment, char padChar)
    {
        EnsureCapacity(width);
        formatter.WriteAligned(buffer.AsSpan(bufferPosition, width), value, alignment, padChar);
        bufferPosition += width;
    }

    private void WriteFormattedValue(object? value, int width, FieldAlignment alignment, char padChar, string? format)
    {
        if (value is null)
        {
            WriteFieldValue(nullValue.AsSpan(), width, alignment, padChar);
            return;
        }

        Span<char> stackBuffer = stackalloc char[MAX_STACK_ALLOC_SIZE];
        if (formatter.TryFormatValue(value, stackBuffer, format, out int charsWritten))
        {
            WriteFieldValue(stackBuffer[..charsWritten], width, alignment, padChar);
            return;
        }

        WriteFieldValue(formatter.FormatValueToString(value, format).AsSpan(), width, alignment, padChar);
    }

    private void WriteSpanFormattableDirectly<T>(T value, int width, FieldAlignment alignment, char padChar, string? format)
        where T : ISpanFormattable
    {
        EnsureCapacity(width);
        if (recordRanges is not null)
            CheckRange(value);

        var field = buffer.AsSpan(bufferPosition, width);

        // The casts through object do not box: the JIT removes them for these exact types.
        if ((typeof(T) == typeof(int) || typeof(T) == typeof(long)) && format is null && alignment == FieldAlignment.Right)
        {
            long number = typeof(T) == typeof(int) ? (int)(object)value : (long)(object)value;
            if (number >= 0 && TryWriteDigitsAtEnd((ulong)number, field, padChar))
            {
                bufferPosition += width;
                return;
            }
        }

        if (typeof(T) == typeof(decimal) && format is null &&
            new PlainDecimal(culture).TryFormatAtEnd((decimal)(object)value, field, out int start))
        {
            if (alignment == FieldAlignment.Right)
            {
                field[..start].Fill(padChar);
            }
            else
            {
                field[start..].CopyTo(field);
                formatter.AlignInPlace(field, width - start, alignment, padChar);
            }

            bufferPosition += width;
            return;
        }

        if (TryFormatPlainDouble(value, width, format, out int length) || TryFormat(value, field, format, out length))
        {
            formatter.AlignInPlace(field, length, alignment, padChar);
            bufferPosition += width;
            return;
        }

        WriteOverflowingValue(value, width, alignment, padChar, format);
    }

    // Digits without a sign are the same in every culture. Written from the end they need no move to the right.
    private static bool TryWriteDigitsAtEnd(ulong digits, Span<char> field, char padChar)
    {
        int position = field.Length;
        do
        {
            if (position == 0)
                return false;
            ulong rest = digits / 10;
            field[--position] = (char)('0' + (uint)(digits - rest * 10));
            digits = rest;
        }
        while (digits != 0);

        field[..position].Fill(padChar);
        return true;
    }

    // Needs more room than the field may have, and must not flush to get it: a record that fails is taken back.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFormatPlainDouble<T>(T value, int width, string? format, out int length)
    {
        length = 0;
        if (typeof(T) != typeof(double) || format is not null || !ReferenceEquals(culture, CultureInfo.InvariantCulture) ||
            buffer.Length - bufferPosition < PlainNumberText.MAX_LENGTH)
        {
            return false;
        }

        length = PlainNumberText.Write(ref buffer[bufferPosition], (double)(object)value!);
        return length != PlainNumberText.NOT_WRITTEN && length <= width;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFormat<T>(T value, Span<char> destination, string? format, out int charsWritten)
        where T : ISpanFormattable
    {
        if (typeof(T) == typeof(DateTime) && format is not null &&
            new FixedDateTimeFormat(format, culture).TryFormat((DateTime)(object)value, destination, out charsWritten))
        {
            return true;
        }

        return value.TryFormat(destination, out charsWritten, format, culture);
    }

    // The value is longer than its field, so the overflow rules need all of it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteOverflowingValue<T>(T value, int width, FieldAlignment alignment, char padChar, string? format)
        where T : ISpanFormattable
    {
        Span<char> stackBuffer = stackalloc char[MAX_STACK_ALLOC_SIZE];

        if (value.TryFormat(stackBuffer, out int charsWritten, format, culture))
        {
            WriteFieldValue(stackBuffer[..charsWritten], width, alignment, padChar);
        }
        else
        {
            WriteFieldValue(value.ToString(format, culture).AsSpan(), width, alignment, padChar);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int required)
    {
        if (bufferPosition + required > buffer.Length)
        {
            FlushBuffer();

            if (required > buffer.Length)
            {
                GrowBuffer(required);
            }
        }
    }

    private void FlushBuffer()
    {
        if (bufferPosition > 0)
        {
            totalCharsWritten += bufferPosition;
            if (maxOutputSize.HasValue && totalCharsWritten > maxOutputSize.Value)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.OutputSizeExceeded,
                    $"Output size {totalCharsWritten} exceeds maximum of {maxOutputSize.Value}");
            }

            writer.Write(buffer.AsSpan(0, bufferPosition));
            bufferPosition = 0;
        }
    }

    private async ValueTask FlushBufferAsync(CancellationToken cancellationToken)
    {
        if (bufferPosition > 0)
        {
            totalCharsWritten += bufferPosition;
            if (maxOutputSize.HasValue && totalCharsWritten > maxOutputSize.Value)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.OutputSizeExceeded,
                    $"Output size {totalCharsWritten} exceeds maximum of {maxOutputSize.Value}");
            }

#if NET6_0_OR_GREATER
            await writer.WriteAsync(buffer.AsMemory(0, bufferPosition), cancellationToken).ConfigureAwait(false);
#else
            await writer.WriteAsync(buffer, 0, bufferPosition).ConfigureAwait(false);
#endif
            bufferPosition = 0;
        }
    }

    private void GrowBuffer(int minimumRequired)
    {
        int newSize = Math.Max(buffer.Length * 2, minimumRequired);
        var oldBuffer = buffer;
        buffer = RentBuffer(newSize);
        ReturnBuffer(oldBuffer);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(FixedWidthStreamWriter));
        }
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

    private char[] RentBuffer(int minimumLength)
    {
        return charPool.Rent(minimumLength);
    }

    private void ReturnBuffer(char[] toReturn)
    {
        charPool.Return(toReturn, clearArray: true);
    }
}

