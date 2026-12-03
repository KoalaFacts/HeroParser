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

public sealed partial class CsvAsyncStreamWriter
{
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
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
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

    /// <summary>
    /// Writes a delimiter. Uses sync fast path when buffer has space.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask WriteDelimiterAsync(CancellationToken cancellationToken)
    {
        // Sync fast path - most common case
        if (charBufferPosition + 1 <= charBuffer.Length)
        {
            charBuffer[charBufferPosition++] = delimiter;
            return default;
        }
        return WriteDelimiterSlowAsync(cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteDelimiterSlowAsync(CancellationToken cancellationToken)
    {
        await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);
        charBuffer[charBufferPosition++] = delimiter;
    }

    /// <summary>
    /// Writes a newline. Uses sync fast path when buffer has space.
    /// </summary>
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
    private async ValueTask WriteFieldValueAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
        var valueSpan = value.Span;

        // Check field size limit
        if (maxFieldSize.HasValue && valueSpan.Length > maxFieldSize.Value)
        {
            throw new CsvException(
                CsvErrorCode.FieldSizeExceeded,
                $"Field size {valueSpan.Length} exceeds maximum of {maxFieldSize.Value}");
        }

        if (valueSpan.IsEmpty)
        {
            // Empty field - write quotes if AlwaysQuote, otherwise nothing
            if (quoteStyle == QuoteStyle.Always)
            {
                await EnsureCapacityAsync(2, cancellationToken).ConfigureAwait(false);
                charBuffer[charBufferPosition++] = quote;
                charBuffer[charBufferPosition++] = quote;
            }
            return;
        }

        // Check for injection and apply protection if needed
        if (injectionProtection != CsvInjectionProtection.None &&
            quoting.IsDangerousField(valueSpan))
        {
            await WriteFieldWithInjectionProtectionInternalAsync(value, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Handle quoting based on style
        switch (quoteStyle)
        {
            case QuoteStyle.Always:
                await WriteQuotedFieldWithKnownQuoteCountInternalAsync(
                    value,
                    quoting.CountQuotes(valueSpan),
                    cancellationToken).ConfigureAwait(false);
                break;
            case QuoteStyle.Never:
                await WriteUnquotedFieldInternalAsync(value, cancellationToken).ConfigureAwait(false);
                break;
            case QuoteStyle.WhenNeeded:
            default:
                // Single pass to check if quoting needed AND count quotes
                var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(valueSpan);
                if (needsQuoting)
                {
                    await WriteQuotedFieldWithKnownQuoteCountInternalAsync(value, quoteCount, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await WriteUnquotedFieldInternalAsync(value, cancellationToken).ConfigureAwait(false);
                }
                break;
        }
    }

    /// <summary>
    /// Writes a field with injection protection applied.
    /// </summary>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFieldWithInjectionProtectionInternalAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
        var valueSpan = value.Span;

        switch (injectionProtection)
        {
            case CsvInjectionProtection.None:
                // Should not reach here since we check before calling, but handle gracefully
                await WriteFieldValueWithoutInjectionCheckInternalAsync(value, cancellationToken).ConfigureAwait(false);
                break;

            case CsvInjectionProtection.EscapeWithQuote:
                // Prefix with single quote inside quotes: =SUM(A1) becomes "'=SUM(A1)"
                await WriteQuotedFieldWithPrefixInternalAsync('\'', value, cancellationToken).ConfigureAwait(false);
                break;

            case CsvInjectionProtection.EscapeWithTab:
                // Prefix with tab inside quotes: =SUM(A1) becomes "\t=SUM(A1)"
                await WriteQuotedFieldWithPrefixInternalAsync('\t', value, cancellationToken).ConfigureAwait(false);
                break;

            case CsvInjectionProtection.Sanitize:
                // Strip dangerous leading characters. Copy into a pooled buffer (not .ToArray())
                // so the temp memory is recycled across writes.
                var sanitized = quoting.StripDangerousPrefix(valueSpan);
                char[] sanitizedRented = charPool.Rent(sanitized.Length);
                try
                {
                    sanitized.CopyTo(sanitizedRented);
                    await WriteFieldValueWithoutInjectionCheckInternalAsync(
                        sanitizedRented.AsMemory(0, sanitized.Length),
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    charPool.Return(sanitizedRented, clearArray: true);
                }
                break;

            case CsvInjectionProtection.Reject:
                throw new CsvException(
                    CsvErrorCode.InjectionDetected,
                    $"CSV injection detected: field starts with dangerous character '{valueSpan[0]}'");

            default:
                // Handle any future enum values gracefully
                await WriteFieldValueWithoutInjectionCheckInternalAsync(value, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// Writes a field value without checking for injection (used after sanitization).
    /// </summary>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFieldValueWithoutInjectionCheckInternalAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
        var valueSpan = value.Span;

        if (valueSpan.IsEmpty)
        {
            if (quoteStyle == QuoteStyle.Always)
            {
                await EnsureCapacityAsync(2, cancellationToken).ConfigureAwait(false);
                charBuffer[charBufferPosition++] = quote;
                charBuffer[charBufferPosition++] = quote;
            }
            return;
        }

        switch (quoteStyle)
        {
            case QuoteStyle.Always:
                await WriteQuotedFieldWithKnownQuoteCountInternalAsync(
                    value,
                    quoting.CountQuotes(valueSpan),
                    cancellationToken).ConfigureAwait(false);
                break;
            case QuoteStyle.Never:
                await WriteUnquotedFieldInternalAsync(value, cancellationToken).ConfigureAwait(false);
                break;
            case QuoteStyle.WhenNeeded:
            default:
                var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(valueSpan);
                if (needsQuoting)
                {
                    await WriteQuotedFieldWithKnownQuoteCountInternalAsync(value, quoteCount, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await WriteUnquotedFieldInternalAsync(value, cancellationToken).ConfigureAwait(false);
                }
                break;
        }
    }

    /// <summary>
    /// Writes a quoted field with a prefix character (for injection protection).
    /// Uses sync fast path when buffer has space.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask WriteQuotedFieldWithPrefixInternalAsync(char prefix, ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
        var valueLen = value.Length;
        int quoteCount = quoting.CountQuotes(value.Span);
        // Total size: opening quote + prefix + value + escaped quotes + closing quote
        int requiredSize = 3 + valueLen + quoteCount;

        // Sync fast path - most common case
        if (charBufferPosition + requiredSize <= charBuffer.Length)
        {
            charBuffer[charBufferPosition++] = quote;
            charBuffer[charBufferPosition++] = prefix;

            var valueSpan = value.Span;
            if (quoteCount == 0)
            {
                valueSpan.CopyTo(charBuffer.AsSpan(charBufferPosition));
                charBufferPosition += valueLen;
            }
            else
            {
                WriteWithQuoteEscaping(valueSpan);
            }

            charBuffer[charBufferPosition++] = quote;
            return default;
        }
        return WriteQuotedFieldWithPrefixSlowAsync(prefix, value, quoteCount, cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteQuotedFieldWithPrefixSlowAsync(char prefix, ReadOnlyMemory<char> value, int quoteCount, CancellationToken cancellationToken)
    {
        var valueLen = value.Length;
        int requiredSize = 3 + valueLen + quoteCount;
        await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);
        if (requiredSize > charBuffer.Length)
        {
            GrowCharBuffer(requiredSize);
        }

        charBuffer[charBufferPosition++] = quote;
        charBuffer[charBufferPosition++] = prefix;

        var valueSpan = value.Span;
        if (quoteCount == 0)
        {
            valueSpan.CopyTo(charBuffer.AsSpan(charBufferPosition));
            charBufferPosition += valueLen;
        }
        else
        {
            WriteWithQuoteEscaping(valueSpan);
        }

        charBuffer[charBufferPosition++] = quote;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask WriteSpanFormattableFieldAsync<T>(T value, string? format, CancellationToken cancellationToken)
        where T : ISpanFormattable
    {
        ThrowIfDisposed();
        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
        {
            throw new CsvException(CsvErrorCode.TooManyColumnsWritten, $"Row exceeds maximum column count of {maxColumnCount.Value}");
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
                return WriteSpanFormattableFieldSlowAsync(value, format, cancellationToken);
            }
        }
        isFirstFieldInRow = false;

        return WriteSpanFormattableDirectlyAsync(value, format, cancellationToken);
    }

    private async ValueTask WriteSpanFormattableFieldSlowAsync<T>(T value, string? format, CancellationToken cancellationToken)
        where T : ISpanFormattable
    {
        await WriteDelimiterAsync(cancellationToken).ConfigureAwait(false);
        await WriteSpanFormattableDirectlyAsync(value, format, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes an unquoted field. Uses sync fast path when buffer has space.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask WriteUnquotedFieldInternalAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
        var valueLen = value.Length;
        // Sync fast path - most common case
        if (charBufferPosition + valueLen <= charBuffer.Length)
        {
            value.Span.CopyTo(charBuffer.AsSpan(charBufferPosition));
            charBufferPosition += valueLen;
            return default;
        }
        return WriteUnquotedFieldSlowAsync(value, cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteUnquotedFieldSlowAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
    {
        var valueLen = value.Length;
        await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);
        if (valueLen > charBuffer.Length)
        {
            GrowCharBuffer(valueLen);
        }
        value.Span.CopyTo(charBuffer.AsSpan(charBufferPosition));
        charBufferPosition += valueLen;
    }

    /// <summary>
    /// Writes a quoted field when we already know the quote count (from single-pass analysis).
    /// Uses sync fast path when buffer has space.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask WriteQuotedFieldWithKnownQuoteCountInternalAsync(ReadOnlyMemory<char> value, int quoteCount, CancellationToken cancellationToken)
    {
        var valueLen = value.Length;
        // Total size: opening quote + value + escaped quotes + closing quote
        int requiredSize = 2 + valueLen + quoteCount;

        // Sync fast path - most common case
        if (charBufferPosition + requiredSize <= charBuffer.Length)
        {
            charBuffer[charBufferPosition++] = quote;

            var valueSpan = value.Span;
            if (quoteCount == 0)
            {
                // Fast path: no quotes to escape - just copy
                valueSpan.CopyTo(charBuffer.AsSpan(charBufferPosition));
                charBufferPosition += valueLen;
            }
            else
            {
                // Escape quotes by doubling them
                WriteWithQuoteEscaping(valueSpan);
            }

            charBuffer[charBufferPosition++] = quote;
            return default;
        }
        return WriteQuotedFieldSlowAsync(value, quoteCount, cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteQuotedFieldSlowAsync(ReadOnlyMemory<char> value, int quoteCount, CancellationToken cancellationToken)
    {
        var valueLen = value.Length;
        int requiredSize = 2 + valueLen + quoteCount;
        await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);
        if (requiredSize > charBuffer.Length)
        {
            GrowCharBuffer(requiredSize);
        }

        charBuffer[charBufferPosition++] = quote;

        var valueSpan = value.Span;
        if (quoteCount == 0)
        {
            valueSpan.CopyTo(charBuffer.AsSpan(charBufferPosition));
            charBufferPosition += valueLen;
        }
        else
        {
            WriteWithQuoteEscaping(valueSpan);
        }

        charBuffer[charBufferPosition++] = quote;
    }

    /// <summary>
    /// Writes value to buffer, escaping quotes by doubling them.
    /// </summary>
    private void WriteWithQuoteEscaping(ReadOnlySpan<char> value)
    {
        char q = quote;
        foreach (char c in value)
        {
            if (c == q)
            {
                charBuffer[charBufferPosition++] = q;
            }
            charBuffer[charBufferPosition++] = c;
        }
    }
}
