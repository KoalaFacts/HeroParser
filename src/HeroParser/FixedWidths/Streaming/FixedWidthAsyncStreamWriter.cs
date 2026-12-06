using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths.Writing;

namespace HeroParser.FixedWidths.Streaming;

/// <summary>
/// High-performance async fixed-width writer that writes to a <see cref="Stream"/> without blocking.
/// </summary>
/// <remarks>
/// <para>
/// Uses per-instance pools for buffer management to minimize allocations and isolate pooled buffers.
/// Supports all <see cref="FixedWidthWriteOptions"/> including padding, alignment,
/// and overflow behavior.
/// </para>
/// <para>
/// Thread-Safety: This class is not thread-safe. Do not call methods concurrently.
/// </para>
/// </remarks>
public sealed class FixedWidthAsyncStreamWriter : IAsyncDisposable
{
    private readonly Stream stream;
    private readonly FixedWidthWriteOptions options;
    private readonly FixedWidthFieldFormatter formatter;
    private readonly bool leaveOpen;
    private readonly Encoding encoding;

    // Cached options for hot path access
    private readonly char defaultPadChar;
    private readonly FieldAlignment defaultAlignment;
    private readonly ReadOnlyMemory<char> newLineMemory;
    private readonly CultureInfo culture;
    private readonly string nullValue;

    // DoS protection
    private readonly long? maxOutputSize;

    internal int? MaxRowCount => options.MaxRowCount;

    private readonly ArrayPool<char> charPool;
    private readonly ArrayPool<byte> bytePool;
    // State tracking
    private char[] charBuffer;
    private int charBufferPosition;
    private byte[] byteBuffer;
    private bool disposed;
    private long totalCharsWritten;

    private const int DEFAULT_CHAR_BUFFER_SIZE = 16 * 1024; // 16KB chars
    private const int DEFAULT_BYTE_BUFFER_SIZE = 16 * 1024; // 16KB bytes
    private const int MAX_STACK_ALLOC_SIZE = 256;

    /// <summary>
    /// Creates a new async fixed-width writer that writes to the specified stream.
    /// </summary>
    /// <param name="stream">The underlying stream to write fixed-width output to.</param>
    /// <param name="options">Writer options; defaults to <see cref="FixedWidthWriteOptions.Default"/>.</param>
    /// <param name="encoding">Text encoding; defaults to UTF-8.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the <paramref name="stream"/> is not disposed.</param>
    public FixedWidthAsyncStreamWriter(Stream stream, FixedWidthWriteOptions? options = null, Encoding? encoding = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);

        this.stream = stream;
        this.options = options ?? FixedWidthWriteOptions.Default;
        this.options.Validate();
        this.encoding = encoding ?? Encoding.UTF8;
        this.leaveOpen = leaveOpen;
        formatter = new FixedWidthFieldFormatter(this.options);

        // Cache frequently accessed options to avoid property access overhead in hot paths
        defaultPadChar = this.options.DefaultPadChar;
        defaultAlignment = this.options.DefaultAlignment;
        newLineMemory = this.options.NewLine.AsMemory();
        culture = this.options.Culture;
        nullValue = this.options.NullValue;

        // DoS protection
        maxOutputSize = this.options.MaxOutputSize;

        // Use shared pool for better memory efficiency - arrays are always cleared on return
        charPool = ArrayPool<char>.Shared;
        bytePool = ArrayPool<byte>.Shared;
        charBuffer = RentCharBuffer(DEFAULT_CHAR_BUFFER_SIZE);
        byteBuffer = RentByteBuffer(DEFAULT_BYTE_BUFFER_SIZE);
        // Note: byteBuffer doesn't need clearing as it's overwritten during encoding
        charBufferPosition = 0;
        totalCharsWritten = 0;
    }

    /// <summary>
    /// Asynchronously writes a single field value with the specified width.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    /// <param name="width">The fixed width of the field.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask WriteFieldAsync(string? value, int width, CancellationToken cancellationToken = default)
    {
        await WriteFieldAsync(value.AsMemory(), width, defaultAlignment, defaultPadChar, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes a single field value with the specified width and alignment.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    /// <param name="width">The fixed width of the field.</param>
    /// <param name="alignment">Field alignment.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask WriteFieldAsync(string? value, int width, FieldAlignment alignment, CancellationToken cancellationToken = default)
    {
        await WriteFieldAsync(value.AsMemory(), width, alignment, defaultPadChar, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes a single field value with the specified width, alignment, and padding character.
    /// </summary>
    /// <param name="value">The field value to write.</param>
    /// <param name="width">The fixed width of the field.</param>
    /// <param name="alignment">Field alignment.</param>
    /// <param name="padChar">Padding character.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask WriteFieldAsync(ReadOnlyMemory<char> value, int width, FieldAlignment alignment, char padChar, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        }

        await WriteFieldValueAsync(value, width, alignment, padChar, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes a formatted value with the specified width.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="width">The fixed width of the field.</param>
    /// <param name="alignment">Optional alignment override.</param>
    /// <param name="padChar">Optional padding character override.</param>
    /// <param name="format">Optional format string.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask WriteFieldAsync(object? value, int width, FieldAlignment? alignment = null, char? padChar = null, string? format = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        }

        var align = alignment ?? defaultAlignment;
        var pad = padChar ?? defaultPadChar;

        await WriteFormattedValueAsync(value, width, align, pad, format, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously ends the current row by writing a newline.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask EndRowAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        await WriteNewLineAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously flushes the internal buffer to the underlying stream.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask WriteNewLineAsync(CancellationToken cancellationToken)
    {
        var newLineLen = newLineMemory.Length;
        // Sync fast path - most common case
        if (charBufferPosition + newLineLen <= charBuffer.Length)
        {
            newLineMemory.Span.CopyTo(charBuffer.AsSpan(charBufferPosition));
            charBufferPosition += newLineLen;
            return default;
        }
        return WriteNewLineSlowAsync(cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteNewLineSlowAsync(CancellationToken cancellationToken)
    {
        var newLineLen = newLineMemory.Length;
        await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);
        if (newLineLen > charBuffer.Length)
        {
            GrowCharBuffer(newLineLen);
        }
        newLineMemory.Span.CopyTo(charBuffer.AsSpan(charBufferPosition));
        charBufferPosition += newLineLen;
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFieldValueAsync(ReadOnlyMemory<char> value, int width, FieldAlignment alignment, char padChar, CancellationToken cancellationToken)
    {
        await EnsureCapacityAsync(width, cancellationToken).ConfigureAwait(false);
        WriteFieldValue(value.Span, width, alignment, padChar);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteFieldValue(ReadOnlySpan<char> valueSpan, int width, FieldAlignment alignment, char padChar)
    {
        formatter.WriteAligned(charBuffer.AsSpan(charBufferPosition, width), valueSpan, alignment, padChar);
        charBufferPosition += width;
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFormattedValueAsync(object? value, int width, FieldAlignment alignment, char padChar, string? format, CancellationToken cancellationToken)
    {
        await EnsureCapacityAsync(width, cancellationToken).ConfigureAwait(false);
        WriteFormattedValueBuffered(value, width, alignment, padChar, format);
    }

    private void WriteFormattedValueBuffered(object? value, int width, FieldAlignment alignment, char padChar, string? format)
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

    internal string NullValue => options.NullValue;

    internal string? NumberFormat => options.NumberFormat;

    internal string? DateTimeFormat => options.DateTimeFormat;

    internal ValueTask WriteSpanFormattableFieldAsync<T>(
        T value,
        int width,
        FieldAlignment alignment,
        char padChar,
        string? format,
        CancellationToken cancellationToken)
        where T : ISpanFormattable
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        return WriteSpanFormattableAsync(value, width, alignment, padChar, format, cancellationToken);
    }

    internal ValueTask WriteBoolFieldAsync(
        bool value,
        int width,
        FieldAlignment alignment,
        char padChar,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        return WriteFieldValueAsync((value ? "True" : "False").AsMemory(), width, alignment, padChar, cancellationToken);
    }

    internal ValueTask WriteCharFieldAsync(
        char value,
        int width,
        FieldAlignment alignment,
        char padChar,
        CancellationToken cancellationToken)
        => WriteCharAsync(value, width, alignment, padChar, cancellationToken);

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteCharAsync(
        char value,
        int width,
        FieldAlignment alignment,
        char padChar,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive");
        await EnsureCapacityAsync(width, cancellationToken).ConfigureAwait(false);
        Span<char> chBuf = [value];
        WriteFieldValue(chBuf, width, alignment, padChar);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteSpanFormattableAsync<T>(T value, int width, FieldAlignment alignment, char padChar, string? format, CancellationToken cancellationToken)
        where T : ISpanFormattable
    {
        await EnsureCapacityAsync(width, cancellationToken).ConfigureAwait(false);
        Span<char> stackBuffer = stackalloc char[MAX_STACK_ALLOC_SIZE];

        if (value.TryFormat(stackBuffer, out int charsWritten, format, culture))
        {
            WriteFieldValue(stackBuffer[..charsWritten], width, alignment, padChar);
        }
        else
        {
            WriteFieldValue(value.ToString(format, culture), width, alignment, padChar);
        }
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private async ValueTask EnsureCapacityAsync(int required, CancellationToken cancellationToken)
    {
        if (charBufferPosition + required > charBuffer.Length)
        {
            await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);

            // If still not enough capacity after flush, grow the buffer
            if (required > charBuffer.Length)
            {
                GrowCharBuffer(required);
            }
        }
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask FlushCharBufferAsync(CancellationToken cancellationToken)
    {
        if (charBufferPosition > 0)
        {
            // Track total output size for DoS protection
            totalCharsWritten += charBufferPosition;
            if (maxOutputSize.HasValue && totalCharsWritten > maxOutputSize.Value)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.OutputSizeExceeded,
                    $"Output size {totalCharsWritten} exceeds maximum of {maxOutputSize.Value}");
            }

            // Convert chars to bytes
            int byteCount = encoding.GetByteCount(charBuffer.AsSpan(0, charBufferPosition));

            // Ensure byte buffer is large enough
            if (byteCount > byteBuffer.Length)
            {
                var oldByteBuffer = byteBuffer;
                byteBuffer = RentByteBuffer(byteCount);
                ReturnByteBuffer(oldByteBuffer);
            }

            int bytesWritten = encoding.GetBytes(charBuffer.AsSpan(0, charBufferPosition), byteBuffer);

            // Write bytes to stream
            await stream.WriteAsync(byteBuffer.AsMemory(0, bytesWritten), cancellationToken).ConfigureAwait(false);

            charBufferPosition = 0;
        }
    }

    private void GrowCharBuffer(int minimumRequired)
    {
        int newSize = Math.Max(charBuffer.Length * 2, minimumRequired);
        var oldBuffer = charBuffer;
        charBuffer = RentCharBuffer(newSize);
        ReturnCharBuffer(oldBuffer);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(FixedWidthAsyncStreamWriter));
        }
    }

    /// <summary>
    /// Asynchronously flushes the buffer and releases resources.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;

        try
        {
            await FlushCharBufferAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            ReturnCharBuffer(charBuffer);
            ReturnByteBuffer(byteBuffer);
            charBuffer = null!;
            byteBuffer = null!;

            if (!leaveOpen)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private char[] RentCharBuffer(int minimumLength)
    {
        return charPool.Rent(minimumLength);
    }

    private byte[] RentByteBuffer(int minimumLength)
    {
        var rented = bytePool.Rent(minimumLength);
        // Byte buffers are fully written before use; no clear required for correctness.
        return rented;
    }

    private void ReturnCharBuffer(char[] toReturn)
    {
        charPool.Return(toReturn, clearArray: true);
    }

    private void ReturnByteBuffer(byte[] toReturn)
    {
        bytePool.Return(toReturn, clearArray: true);
    }
}

