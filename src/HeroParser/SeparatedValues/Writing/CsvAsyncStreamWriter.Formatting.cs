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
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFormattedValueAsync(object? value, CancellationToken cancellationToken)
        => await WriteFormattedValueAsync(value, format: null, cancellationToken).ConfigureAwait(false);

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFormattedValueAsync(object? value, string? format, CancellationToken cancellationToken)
    {
        if (value is null)
        {
            await WriteFieldValueAsync(nullValue.AsMemory(), cancellationToken).ConfigureAwait(false);
            return;
        }

        // Direct type handling for common types - avoids interface dispatch overhead
        // Check concrete types first before falling back to interface
        switch (value)
        {
            case string s:
                await WriteFieldValueAsync(s.AsMemory(), cancellationToken).ConfigureAwait(false);
                return;

            case int i:
                await WriteSpanFormattableDirectlyAsync(i, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case long l:
                await WriteSpanFormattableDirectlyAsync(l, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case double d:
                await WriteSpanFormattableDirectlyAsync(d, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case decimal dec:
                await WriteSpanFormattableDirectlyAsync(dec, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case bool b:
                // Booleans never need quoting - write directly
                await WriteUnquotedFieldInternalAsync((b ? "True" : "False").AsMemory(), cancellationToken).ConfigureAwait(false);
                return;

            case DateTime dt:
                await WriteSpanFormattableDirectlyAsync(dt, format ?? dateTimeFormat, cancellationToken).ConfigureAwait(false);
                return;

            case DateTimeOffset dto:
                await WriteSpanFormattableDirectlyAsync(dto, format ?? dateTimeFormat, cancellationToken).ConfigureAwait(false);
                return;

#if NET6_0_OR_GREATER
            case DateOnly dateOnly:
                await WriteSpanFormattableDirectlyAsync(dateOnly, format ?? dateOnlyFormat, cancellationToken).ConfigureAwait(false);
                return;

            case TimeOnly timeOnly:
                await WriteSpanFormattableDirectlyAsync(timeOnly, format ?? timeOnlyFormat, cancellationToken).ConfigureAwait(false);
                return;
#endif

            case float f:
                await WriteSpanFormattableDirectlyAsync(f, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case byte by:
                await WriteSpanFormattableDirectlyAsync(by, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case short sh:
                await WriteSpanFormattableDirectlyAsync(sh, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case uint ui:
                await WriteSpanFormattableDirectlyAsync(ui, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case ulong ul:
                await WriteSpanFormattableDirectlyAsync(ul, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case ushort ush:
                await WriteSpanFormattableDirectlyAsync(ush, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case sbyte sb:
                await WriteSpanFormattableDirectlyAsync(sb, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case TimeSpan ts:
                await WriteSpanFormattableDirectlyAsync(ts, format ?? timeSpanFormat, cancellationToken).ConfigureAwait(false);
                return;

            case char ch:
                if (!TryWriteCharFast(ch))
                    await WriteCharSlowAsync(ch, cancellationToken).ConfigureAwait(false);
                return;

            case Half half:
                await WriteSpanFormattableDirectlyAsync(half, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case Int128 i128:
                await WriteSpanFormattableDirectlyAsync(i128, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case UInt128 u128:
                await WriteSpanFormattableDirectlyAsync(u128, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case BigInteger bi:
                await WriteSpanFormattableDirectlyAsync(bi, format ?? numberFormat, cancellationToken).ConfigureAwait(false);
                return;

            case Uri uri:
                await WriteFieldValueAsync(uri.OriginalString.AsMemory(), cancellationToken).ConfigureAwait(false);
                return;

            case byte[] bytes:
                await WriteFieldValueAsync(
                    FormatBase64Field(bytes).AsMemory(),
                    cancellationToken).ConfigureAwait(false);
                return;

            case Guid g:
                await WriteSpanFormattableDirectlyAsync(g, format, cancellationToken).ConfigureAwait(false);
                return;

            default:
                // Fall through to interface-based handling below
                break;
        }

        // Fallback for other ISpanFormattable types
        if (value is ISpanFormattable spanFormattable)
        {
            await WriteSpanFormattableAsync(spanFormattable, format, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Final fallback for IFormattable
        if (value is IFormattable formattable)
        {
            await WriteFieldValueAsync(formattable.ToString(format, culture).AsMemory(), cancellationToken).ConfigureAwait(false);
            return;
        }

        // Last resort: ToString()
        await WriteFieldValueAsync((value.ToString() ?? string.Empty).AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes an ISpanFormattable value directly to the output buffer when possible.
    /// Optimized to write directly to char buffer when possible, avoiding allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask WriteSpanFormattableDirectlyAsync<T>(T value, string? format, CancellationToken cancellationToken) where T : ISpanFormattable
    {
        // Fast path: try to format directly into our char buffer if there's enough space
        // Most numeric values are small (< 64 chars), so this is the common case
        int availableSpace = charBuffer.Length - charBufferPosition;
        if (availableSpace >= MAX_STACK_ALLOC_SIZE)
        {
            // Format directly into char buffer - zero allocation
            var targetSpan = charBuffer.AsSpan(charBufferPosition, MAX_STACK_ALLOC_SIZE);
            if (valueFormatter.TryFormat(value, format, targetSpan, out int charsWritten))
            {
                if (maxFieldSize.HasValue && charsWritten > maxFieldSize.Value)
                {
                    throw new CsvException(
                        CsvErrorCode.FieldSizeExceeded,
                        $"Field size {charsWritten} exceeds maximum of {maxFieldSize.Value}");
                }

                // Most formatted values need neither quoting nor injection protection.
                if (quoteStyle != QuoteStyle.Always &&
                    (injectionProtection == CsvInjectionProtection.None || !quoting.IsDangerousField(targetSpan[..charsWritten])) &&
                    (quoteStyle == QuoteStyle.Never ||
                     !quoting.AnalyzeFieldForQuoting(targetSpan[..charsWritten]).needsQuoting))
                {
                    // Simple unquoted write - just advance buffer position
                    charBufferPosition += charsWritten;
                    return default;
                }

                // Need to go through full field processing for quoting/injection
                return WriteFieldValueFromBufferAsync(charsWritten, cancellationToken);
            }
        }

        // Slow path: use stack allocation then copy
        return WriteSpanFormattableSlowAsync(value, format, cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteSpanFormattableSlowAsync<T>(T value, string? format, CancellationToken cancellationToken) where T : ISpanFormattable
    {
        Span<char> stackBuffer = stackalloc char[MAX_STACK_ALLOC_SIZE];
        if (value.TryFormat(stackBuffer, out int charsWritten, format, culture))
        {
            // Copy out of stackalloc into a pooled buffer that can survive the await.
            char[] rented = charPool.Rent(charsWritten);
            try
            {
                stackBuffer[..charsWritten].CopyTo(rented);
                await WriteFieldValueAsync(rented.AsMemory(0, charsWritten), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                charPool.Return(rented, clearArray: true);
            }
        }
        else
        {
            await WriteFieldValueAsync(value.ToString(format, culture).AsMemory(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Processes a field value that was formatted directly into the char buffer at charBufferPosition.
    /// </summary>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteFieldValueFromBufferAsync(int length, CancellationToken cancellationToken)
    {
        // The value is already in charBuffer starting at charBufferPosition.
        var valueSpan = charBuffer.AsSpan(charBufferPosition, length);

        // Check field size limit
        if (maxFieldSize.HasValue && length > maxFieldSize.Value)
        {
            throw new CsvException(
                CsvErrorCode.FieldSizeExceeded,
                $"Field size {length} exceeds maximum of {maxFieldSize.Value}");
        }

        if (injectionProtection != CsvInjectionProtection.None &&
            quoting.IsDangerousField(valueSpan))
        {
            char[] rented = charPool.Rent(length);
            try
            {
                valueSpan.CopyTo(rented);
                await WriteFieldWithInjectionProtectionInternalAsync(
                    rented.AsMemory(0, length),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                charPool.Return(rented, clearArray: true);
            }
            return;
        }

        // For AlwaysQuote or WhenNeeded quoting, copy out to a pooled buffer because quoted writes may shift/flush charBuffer.
        if (quoteStyle == QuoteStyle.Always)
        {
            int quoteCount = quoting.CountQuotes(valueSpan);
            char[] rented = charPool.Rent(length);
            try
            {
                valueSpan.CopyTo(rented);
                await WriteQuotedFieldWithKnownQuoteCountInternalAsync(
                    rented.AsMemory(0, length),
                    quoteCount,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                charPool.Return(rented, clearArray: true);
            }
        }
        else if (quoteStyle == QuoteStyle.WhenNeeded)
        {
            var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(valueSpan);
            if (needsQuoting)
            {
                char[] rented = charPool.Rent(length);
                try
                {
                    valueSpan.CopyTo(rented);
                    await WriteQuotedFieldWithKnownQuoteCountInternalAsync(
                        rented.AsMemory(0, length),
                        quoteCount,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    charPool.Return(rented, clearArray: true);
                }
            }
            else
            {
                // Value is already in buffer, just advance position
                charBufferPosition += length;
            }
        }
        else
        {
            // QuoteStyle.Never: value is already in buffer, just advance position
            charBufferPosition += length;
        }
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask WriteSpanFormattableAsync(ISpanFormattable value, string? format, CancellationToken cancellationToken)
    {
        // Try stack allocation first for small values
        Span<char> stackBuffer = stackalloc char[MAX_STACK_ALLOC_SIZE];

        if (value.TryFormat(stackBuffer, out int charsWritten, format, culture))
        {
            // Copy out of stackalloc into a pooled buffer that can survive the await.
            char[] rented = charPool.Rent(charsWritten);
            try
            {
                stackBuffer[..charsWritten].CopyTo(rented);
                await WriteFieldValueAsync(rented.AsMemory(0, charsWritten), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                charPool.Return(rented, clearArray: true);
            }
        }
        else
        {
            // Fall back to string allocation for large values
            await WriteFieldValueAsync(value.ToString(format, culture).AsMemory(), cancellationToken).ConfigureAwait(false);
        }
    }
}
