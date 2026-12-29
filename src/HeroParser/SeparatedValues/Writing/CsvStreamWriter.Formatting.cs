using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvStreamWriter
{
    private void WriteFormattedValue(object? value)
    {
        WriteFormattedValueWithFormat(value, format: null);
    }

    private void WriteFormattedValueWithFormat(object? value, string? format)
    {
        if (value is null)
        {
            WriteFieldValue(nullValue.AsSpan());
            return;
        }

        // Direct type handling for common types - avoids interface dispatch overhead
        // Check concrete types first before falling back to interface
        switch (value)
        {
            case string s:
                WriteFieldValue(s.AsSpan());
                return;

            case int i:
                WriteSpanFormattableDirectly(i, format ?? numberFormat);
                return;

            case long l:
                WriteSpanFormattableDirectly(l, format ?? numberFormat);
                return;

            case double d:
                WriteSpanFormattableDirectly(d, format ?? numberFormat);
                return;

            case decimal dec:
                WriteSpanFormattableDirectly(dec, format ?? numberFormat);
                return;

            case bool b:
                // Booleans never need quoting - write directly
                WriteUnquotedField(b ? "True".AsSpan() : "False".AsSpan());
                return;

            case DateTime dt:
                WriteSpanFormattableDirectly(dt, format ?? dateTimeFormat);
                return;

            case DateTimeOffset dto:
                WriteSpanFormattableDirectly(dto, format ?? dateTimeFormat);
                return;

#if NET6_0_OR_GREATER
            case DateOnly dateOnly:
                WriteSpanFormattableDirectly(dateOnly, format ?? dateOnlyFormat);
                return;

            case TimeOnly timeOnly:
                WriteSpanFormattableDirectly(timeOnly, format ?? timeOnlyFormat);
                return;
#endif

            case float f:
                WriteSpanFormattableDirectly(f, format ?? numberFormat);
                return;

            case byte by:
                WriteSpanFormattableDirectly(by, format ?? numberFormat);
                return;

            case short sh:
                WriteSpanFormattableDirectly(sh, format ?? numberFormat);
                return;

            case uint ui:
                WriteSpanFormattableDirectly(ui, format ?? numberFormat);
                return;

            case ulong ul:
                WriteSpanFormattableDirectly(ul, format ?? numberFormat);
                return;

            case ushort ush:
                WriteSpanFormattableDirectly(ush, format ?? numberFormat);
                return;

            case sbyte sb:
                WriteSpanFormattableDirectly(sb, format ?? numberFormat);
                return;

            case TimeSpan ts:
                WriteSpanFormattableDirectly(ts, format ?? timeSpanFormat);
                return;

            case char ch:
                WriteCharFieldValue(ch);
                return;

            case Half half:
                WriteSpanFormattableDirectly(half, format ?? numberFormat);
                return;

            case Int128 i128:
                WriteSpanFormattableDirectly(i128, format ?? numberFormat);
                return;

            case UInt128 u128:
                WriteSpanFormattableDirectly(u128, format ?? numberFormat);
                return;

            case BigInteger bi:
                WriteSpanFormattableDirectly(bi, format ?? numberFormat);
                return;

            case Uri uri:
                WriteFieldValue(uri.OriginalString.AsSpan());
                return;

            case byte[] bytes:
                WriteBase64FieldValue(bytes);
                return;

            case Guid g:
                WriteSpanFormattableDirectly(g, format);
                return;

            default:
                // Fall through to interface-based handling below
                break;
        }

        // Fallback for other ISpanFormattable types
        if (value is ISpanFormattable spanFormattable)
        {
            WriteSpanFormattable(spanFormattable, format);
            return;
        }

        // Final fallback for IFormattable
        if (value is IFormattable formattable)
        {
            WriteFieldValue(formattable.ToString(format, culture).AsSpan());
            return;
        }

        // Last resort: ToString()
        WriteFieldValue((value.ToString() ?? string.Empty).AsSpan());
    }

    /// <summary>
    /// Formats a value straight into the output buffer, and moves it out again only in the uncommon
    /// case that it needs quoting, protection, or a size check.
    /// </summary>
    private void WriteSpanFormattableDirectly<T>(T value, string? format) where T : ISpanFormattable
    {
        EnsureCapacity(MAX_STACK_ALLOC_SIZE);

        Span<char> destination = buffer.AsSpan(bufferPosition);
        if (writesPlainNumbers && valueFormatter.TryFormatPlain(value, format, destination, out int charsWritten))
        {
            bufferPosition += charsWritten;
            return;
        }

        if (!valueFormatter.TryFormat(value, format, destination, out charsWritten))
        {
            WriteFieldValue(value.ToString(format, culture).AsSpan());
            return;
        }

        ReadOnlySpan<char> field = destination[..charsWritten];
        if (writesPlainFields &&
            (injectionProtection == CsvInjectionProtection.None || !quoting.IsDangerousField(field)) &&
            !quoting.AnalyzeFieldForQuoting(field).needsQuoting)
        {
            bufferPosition += charsWritten;
            return;
        }

        RewriteField(field);
    }

    // Takes a field that was formatted into the free part of the buffer and writes it with quotes or protection.
    private void RewriteField(ReadOnlySpan<char> field)
    {
        if (field.Length > MAX_STACK_ALLOC_SIZE)
        {
            WriteFieldValue(field.ToString().AsSpan());
            return;
        }

        Span<char> copy = stackalloc char[MAX_STACK_ALLOC_SIZE];
        field.CopyTo(copy);
        WriteFieldValue(copy[..field.Length]);
    }

    private void WriteSpanFormattable(ISpanFormattable value, string? format)
    {
        // Try stack allocation first for small values
        Span<char> stackBuffer = stackalloc char[MAX_STACK_ALLOC_SIZE];

        if (value.TryFormat(stackBuffer, out int charsWritten, format, culture))
        {
            WriteFieldValue(stackBuffer[..charsWritten]);
        }
        else
        {
            // Fall back to string allocation for large values
            WriteFieldValue(value.ToString(format, culture).AsSpan());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int required)
    {
        if (bufferPosition + required > buffer.Length)
            MakeRoom(required);
    }

    private void MakeRoom(int required)
    {
        if (borrowsBuffer || writesRecord)
        {
            GrowBufferKeepingContent(required);
            return;
        }

        FlushBuffer();

        // If still not enough capacity after flush, grow the buffer
        if (required > buffer.Length)
            GrowBuffer(required);
    }

    private void FlushBuffer()
    {
        if (bufferPosition > 0)
        {
            // Track total output size for DoS protection
            totalCharsWritten += bufferPosition;
            if (maxOutputSize.HasValue && totalCharsWritten > maxOutputSize.Value)
            {
                throw new CsvException(
                    CsvErrorCode.OutputSizeExceeded,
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
            // Track total output size for DoS protection
            totalCharsWritten += bufferPosition;
            if (maxOutputSize.HasValue && totalCharsWritten > maxOutputSize.Value)
            {
                throw new CsvException(
                    CsvErrorCode.OutputSizeExceeded,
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
            throw new ObjectDisposedException(nameof(CsvStreamWriter));
        }
    }

    private char[] RentBuffer(int minimumLength)
    {
        return charPool.Rent(minimumLength);
    }

    private void ReturnBuffer(char[] toReturn)
    {
        charPool.Return(toReturn, clearArray: false);
    }
}
