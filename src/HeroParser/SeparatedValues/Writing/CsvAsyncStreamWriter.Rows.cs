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
    /// Asynchronously writes a row with multiple string values.
    /// Uses batched sync fast path when entire row fits in buffer.
    /// </summary>
    /// <param name="values">The field values for the row.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask WriteRowAsync(string?[] values, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // Check column count limit
        if (maxColumnCount.HasValue && values.Length > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row has {values.Length} columns, exceeds maximum of {maxColumnCount.Value}");
        }

        // Try sync fast path: write entire row without any async transitions
        if (TryWriteRowSync(values))
        {
            isFirstFieldInRow = true;
            currentRowColumnCount = 0;
            return default;
        }

        // Fall back to async path
        return WriteRowSlowAsync(values, cancellationToken);
    }

    /// <summary>
    /// Tries to write an entire row synchronously. Returns true if successful.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryWriteRowSync(string?[] values)
    {
        // Save position so we can restore on failure
        int savedPosition = charBufferPosition;

        // Write the entire row synchronously
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                if (charBufferPosition + 1 > charBuffer.Length)
                {
                    charBufferPosition = savedPosition;
                    return false;
                }
                charBuffer[charBufferPosition++] = delimiter;
            }

            if (!WriteFieldValueSync(values[i].AsSpan()))
            {
                charBufferPosition = savedPosition;
                return false;
            }
        }

        // Write newline
        int newLineLen = newLineMemory.Length;
        if (charBufferPosition + newLineLen > charBuffer.Length)
        {
            charBufferPosition = savedPosition;
            return false;
        }
        newLineMemory.Span.CopyTo(charBuffer.AsSpan(charBufferPosition));
        charBufferPosition += newLineLen;

        return true;
    }

    /// <summary>
    /// Writes a single field value synchronously. Returns true if successful.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool WriteFieldValueSync(ReadOnlySpan<char> value)
    {
        // Check field size limit
        if (maxFieldSize.HasValue && value.Length > maxFieldSize.Value)
        {
            throw new CsvException(
                CsvErrorCode.FieldSizeExceeded,
                $"Field size {value.Length} exceeds maximum of {maxFieldSize.Value}");
        }

        if (value.IsEmpty)
        {
            if (quoteStyle == QuoteStyle.Always)
            {
                if (charBufferPosition + 2 > charBuffer.Length) return false;
                charBuffer[charBufferPosition++] = quote;
                charBuffer[charBufferPosition++] = quote;
            }
            return true;
        }

        // Check for injection
        if (injectionProtection != CsvInjectionProtection.None &&
            quoting.IsDangerousField(value))
        {
            // Injection protection requires more complex handling, fall back to async
            return false;
        }

        // Handle quoting based on style
        switch (quoteStyle)
        {
            case QuoteStyle.Always:
                {
                    int alwaysQuoteCount = quoting.CountQuotes(value);
                    int requiredSize = 2 + value.Length + alwaysQuoteCount;
                    if (charBufferPosition + requiredSize > charBuffer.Length) return false;
                    WriteQuotedFieldSync(value);
                }
                break;
            case QuoteStyle.Never:
                if (charBufferPosition + value.Length > charBuffer.Length) return false;
                value.CopyTo(charBuffer.AsSpan(charBufferPosition));
                charBufferPosition += value.Length;
                break;
            case QuoteStyle.WhenNeeded:
            default:
                var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(value);
                if (needsQuoting)
                {
                    int requiredSize = 2 + value.Length + quoteCount;
                    if (charBufferPosition + requiredSize > charBuffer.Length) return false;
                    WriteQuotedFieldWithKnownQuoteCountSync(value, quoteCount);
                }
                else
                {
                    if (charBufferPosition + value.Length > charBuffer.Length) return false;
                    value.CopyTo(charBuffer.AsSpan(charBufferPosition));
                    charBufferPosition += value.Length;
                }
                break;
        }

        return true;
    }

    /// <summary>
    /// Writes a quoted field synchronously.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteQuotedFieldSync(ReadOnlySpan<char> value)
    {
        int quoteCount = quoting.CountQuotes(value);
        WriteQuotedFieldWithKnownQuoteCountSync(value, quoteCount);
    }

    /// <summary>
    /// Writes a quoted field with known quote count synchronously.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteQuotedFieldWithKnownQuoteCountSync(ReadOnlySpan<char> value, int quoteCount)
    {
        charBuffer[charBufferPosition++] = quote;

        if (quoteCount == 0)
        {
            value.CopyTo(charBuffer.AsSpan(charBufferPosition));
            charBufferPosition += value.Length;
        }
        else
        {
            WriteWithQuoteEscaping(value);
        }

        charBuffer[charBufferPosition++] = quote;
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteRowSlowAsync(string?[] values, CancellationToken cancellationToken)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) await WriteDelimiterAsync(cancellationToken).ConfigureAwait(false);
            await WriteFieldValueAsync(values[i].AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
        await WriteNewLineAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes a row with multiple values, formatting each according to options.
    /// Uses batched sync fast path when entire row fits in buffer.
    /// </summary>
    /// <param name="values">The field values for the row.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask WriteRowAsync(object?[] values, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // Check column count limit
        if (maxColumnCount.HasValue && values.Length > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row has {values.Length} columns, exceeds maximum of {maxColumnCount.Value}");
        }

        // Try sync fast path: write entire row without any async transitions
        if (TryWriteObjectRowSync(values))
        {
            isFirstFieldInRow = true;
            currentRowColumnCount = 0;
            return default;
        }

        // Fall back to async path
        return WriteObjectRowSlowAsync(values, cancellationToken);
    }

    /// <summary>
    /// Asynchronously writes a row with multiple values and per-column format strings.
    /// </summary>
    internal ValueTask WriteRowWithFormatsAsync(
        object?[] values,
        string?[] formats,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (maxColumnCount.HasValue && values.Length > maxColumnCount.Value)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumnsWritten,
                $"Row has {values.Length} columns, exceeds maximum of {maxColumnCount.Value}");
        }

        if (TryWriteObjectRowSync(values, formats))
        {
            isFirstFieldInRow = true;
            currentRowColumnCount = 0;
            return default;
        }

        return WriteObjectRowSlowAsync(values, formats, cancellationToken);
    }

    /// <summary>
    /// Tries to write an entire object row synchronously. Returns true if successful.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryWriteObjectRowSync(object?[] values, string?[]? formats = null)
    {
        // Save position so we can restore on failure
        int savedPosition = charBufferPosition;

        // Write the entire row synchronously
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                if (charBufferPosition + 1 > charBuffer.Length)
                {
                    charBufferPosition = savedPosition;
                    return false;
                }
                charBuffer[charBufferPosition++] = delimiter;
            }

            string? format = formats is not null && i < formats.Length ? formats[i] : null;
            if (!WriteFormattedValueSync(values[i], format))
            {
                // Value couldn't be written synchronously, fall back to async
                charBufferPosition = savedPosition;
                return false;
            }
        }

        // Write newline
        int newLineLen = newLineMemory.Length;
        if (charBufferPosition + newLineLen > charBuffer.Length)
        {
            charBufferPosition = savedPosition;
            return false;
        }
        newLineMemory.Span.CopyTo(charBuffer.AsSpan(charBufferPosition));
        charBufferPosition += newLineLen;

        return true;
    }

    /// <summary>
    /// Writes a formatted value synchronously. Returns true if successful.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool WriteFormattedValueSync(object? value)
        => WriteFormattedValueSync(value, format: null);

    /// <summary>
    /// Writes a formatted value synchronously with an optional format string.
    /// Returns true if successful.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool WriteFormattedValueSync(object? value, string? format)
    {
        if (value is null)
        {
            return WriteFieldValueSync(nullValue.AsSpan());
        }

        // Direct type handling for common types
        switch (value)
        {
            case string s:
                return WriteFieldValueSync(s.AsSpan());

            case int i:
                return WriteSpanFormattableSync(i, format ?? numberFormat);

            case long l:
                return WriteSpanFormattableSync(l, format ?? numberFormat);

            case double d:
                return WriteSpanFormattableSync(d, format ?? numberFormat);

            case decimal dec:
                return WriteSpanFormattableSync(dec, format ?? numberFormat);

            case bool b:
                // Booleans never need quoting - write directly
                ReadOnlySpan<char> boolStr = b ? "True" : "False";
                if (charBufferPosition + boolStr.Length > charBuffer.Length) return false;
                boolStr.CopyTo(charBuffer.AsSpan(charBufferPosition));
                charBufferPosition += boolStr.Length;
                return true;

            case DateTime dt:
                return WriteSpanFormattableSync(dt, format ?? dateTimeFormat);

            case DateTimeOffset dto:
                return WriteSpanFormattableSync(dto, format ?? dateTimeFormat);

#if NET6_0_OR_GREATER
            case DateOnly dateOnly:
                return WriteSpanFormattableSync(dateOnly, format ?? dateOnlyFormat);

            case TimeOnly timeOnly:
                return WriteSpanFormattableSync(timeOnly, format ?? timeOnlyFormat);
#endif

            case float f:
                return WriteSpanFormattableSync(f, format ?? numberFormat);

            case byte by:
                return WriteSpanFormattableSync(by, format ?? numberFormat);

            case short sh:
                return WriteSpanFormattableSync(sh, format ?? numberFormat);

            case uint ui:
                return WriteSpanFormattableSync(ui, format ?? numberFormat);

            case ulong ul:
                return WriteSpanFormattableSync(ul, format ?? numberFormat);

            case ushort ush:
                return WriteSpanFormattableSync(ush, format ?? numberFormat);

            case sbyte sb:
                return WriteSpanFormattableSync(sb, format ?? numberFormat);

            case TimeSpan ts:
                return WriteSpanFormattableSync(ts, format ?? timeSpanFormat);

            case char ch:
                {
                    Span<char> chBuf = [ch];
                    if (injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(chBuf))
                    {
                        Span<char> prefixed = ['c', 'h', 'a', 'r', ':', ch];
                        return WriteFieldValueSync(prefixed);
                    }
                    return WriteFieldValueSync(chBuf);
                }

            case Half half:
                return WriteSpanFormattableSync(half, format ?? numberFormat);

            case Int128 i128:
                return WriteSpanFormattableSync(i128, format ?? numberFormat);

            case UInt128 u128:
                return WriteSpanFormattableSync(u128, format ?? numberFormat);

            case BigInteger bi:
                return WriteSpanFormattableSync(bi, format ?? numberFormat);

            case Uri uri:
                return WriteFieldValueSync(uri.OriginalString.AsSpan());

            case byte[] bytes:
                if (bytes.Length == 0)
                    return WriteFieldValueSync(Utf8SpanParser.EMPTY_BASE64_TOKEN.AsSpan());
                if (bytes.Length <= 170)
                {
                    Span<char> b64 = stackalloc char[256];
                    if (Convert.TryToBase64Chars(bytes, b64, out int b64Written))
                    {
                        ReadOnlySpan<char> encoded = b64[..b64Written];
                        if (injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(encoded))
                            return false; // Fall back to async path to prepend base64: and apply injection checks
                        return WriteFieldValueSync(encoded);
                    }
                }
                return false;

            case Guid g:
                return WriteSpanFormattableSync(g, format);

            default:
                // For other types, fall back to async path
                return false;
        }
    }

    /// <summary>
    /// Writes an ISpanFormattable value synchronously. Returns true if successful.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool WriteSpanFormattableSync<T>(T value, string? format) where T : ISpanFormattable
    {
        // Try to format directly into our char buffer
        int availableSpace = charBuffer.Length - charBufferPosition;
        if (availableSpace < MAX_STACK_ALLOC_SIZE)
        {
            return false;
        }

        var targetSpan = charBuffer.AsSpan(charBufferPosition, MAX_STACK_ALLOC_SIZE);
        if (!valueFormatter.TryFormat(value, format, targetSpan, out int charsWritten))
        {
            return false;
        }

        // Check field size limit
        if (maxFieldSize.HasValue && charsWritten > maxFieldSize.Value)
        {
            throw new CsvException(
                CsvErrorCode.FieldSizeExceeded,
                $"Field size {charsWritten} exceeds maximum of {maxFieldSize.Value}");
        }

        // For numeric types with injection protection or AlwaysQuote, we need to process
        if (injectionProtection != CsvInjectionProtection.None)
        {
            var valueSpan = charBuffer.AsSpan(charBufferPosition, charsWritten);
            if (quoting.IsDangerousField(valueSpan))
            {
                return false; // Fall back to async for injection handling
            }
        }

        if (quoteStyle == QuoteStyle.Always)
        {
            // Need to quote - shift content and add quotes
            var valueSpan = charBuffer.AsSpan(charBufferPosition, charsWritten);
            int quoteCount = quoting.CountQuotes(valueSpan);
            int totalSize = 2 + charsWritten + quoteCount;

            if (charBufferPosition + totalSize > charBuffer.Length)
            {
                return false;
            }

            // Copy to temp, then write quoted
            Span<char> temp = stackalloc char[charsWritten];
            valueSpan.CopyTo(temp);
            WriteQuotedFieldWithKnownQuoteCountSync(temp, quoteCount);
        }
        else if (quoteStyle == QuoteStyle.WhenNeeded)
        {
            // Check if quoting is needed
            var valueSpan = charBuffer.AsSpan(charBufferPosition, charsWritten);
            var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(valueSpan);

            if (needsQuoting)
            {
                int totalSize = 2 + charsWritten + quoteCount;
                if (charBufferPosition + totalSize > charBuffer.Length)
                {
                    return false;
                }

                // Copy to temp, then write quoted
                Span<char> temp = stackalloc char[charsWritten];
                valueSpan.CopyTo(temp);
                WriteQuotedFieldWithKnownQuoteCountSync(temp, quoteCount);
            }
            else
            {
                // Value is already in buffer, just advance position
                charBufferPosition += charsWritten;
            }
        }
        else
        {
            // Never quote - just advance position
            charBufferPosition += charsWritten;
        }

        return true;
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteObjectRowSlowAsync(object?[] values, CancellationToken cancellationToken)
        => await WriteObjectRowSlowAsync(values, formats: null, cancellationToken).ConfigureAwait(false);

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteObjectRowSlowAsync(object?[] values, string?[]? formats, CancellationToken cancellationToken)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) await WriteDelimiterAsync(cancellationToken).ConfigureAwait(false);
            string? format = formats is not null && i < formats.Length ? formats[i] : null;
            await WriteFormattedValueAsync(values[i], format, cancellationToken).ConfigureAwait(false);
        }
        isFirstFieldInRow = true;
        currentRowColumnCount = 0;
        await WriteNewLineAsync(cancellationToken).ConfigureAwait(false);
    }
}
