using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvStreamWriter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteDelimiter()
    {
        EnsureCapacity(1);
        buffer[bufferPosition++] = delimiter;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteNewLine()
    {
        int len = newLine.Length;
        EnsureCapacity(len);
        if (len == 1)
        {
            buffer[bufferPosition++] = newLine[0];
        }
        else if (len == 2)
        {
            int pos = bufferPosition;
            buffer[pos] = newLine[0];
            buffer[pos + 1] = newLine[1];
            bufferPosition = pos + 2;
        }
        else
        {
            newLine.AsSpan().CopyTo(buffer.AsSpan(bufferPosition));
            bufferPosition += len;
        }
    }

    private void WriteFieldValue(ReadOnlySpan<char> value)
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
            // Empty field - write quotes if AlwaysQuote, otherwise nothing
            if (quoteStyle == QuoteStyle.Always)
            {
                EnsureCapacity(2);
                buffer[bufferPosition++] = quote;
                buffer[bufferPosition++] = quote;
            }
            return;
        }

        // Check for injection and apply protection if needed
        if (injectionProtection != CsvInjectionProtection.None &&
            quoting.IsDangerousField(value))
        {
            WriteFieldWithInjectionProtection(value);
            return;
        }

        // Handle quoting based on style
        switch (quoteStyle)
        {
            case QuoteStyle.Always:
                WriteQuotedFieldWithKnownQuoteCount(value, quoting.CountQuotes(value));
                break;
            case QuoteStyle.Never:
                WriteUnquotedField(value);
                break;
            case QuoteStyle.WhenNeeded:
            default:
                // Single pass to check if quoting needed AND count quotes
                var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(value);
                if (needsQuoting)
                {
                    WriteQuotedFieldWithKnownQuoteCount(value, quoteCount);
                }
                else
                {
                    WriteUnquotedField(value);
                }
                break;
        }
    }

    /// <summary>
    /// Writes a field with injection protection applied.
    /// </summary>
    private void WriteFieldWithInjectionProtection(ReadOnlySpan<char> value)
    {
        switch (injectionProtection)
        {
            case CsvInjectionProtection.None:
                // Should not reach here since we check before calling, but handle gracefully
                WriteFieldValueWithoutInjectionCheck(value);
                break;

            case CsvInjectionProtection.EscapeWithQuote:
                // Prefix with single quote inside quotes: =SUM(A1) becomes "'=SUM(A1)"
                WriteQuotedFieldWithPrefix('\'', value);
                break;

            case CsvInjectionProtection.EscapeWithTab:
                // Prefix with tab inside quotes: =SUM(A1) becomes "\t=SUM(A1)"
                WriteQuotedFieldWithPrefix('\t', value);
                break;

            case CsvInjectionProtection.Sanitize:
                // Strip dangerous leading characters
                var sanitized = quoting.StripDangerousPrefix(value);
                WriteFieldValueWithoutInjectionCheck(sanitized);
                break;

            case CsvInjectionProtection.Reject:
                throw new CsvException(
                    CsvErrorCode.InjectionDetected,
                    $"CSV injection detected: field starts with dangerous character '{value[0]}'");

            default:
                // Handle any future enum values gracefully
                WriteFieldValueWithoutInjectionCheck(value);
                break;
        }
    }

    /// <summary>
    /// Writes a field value without checking for injection (used after sanitization).
    /// </summary>
    private void WriteFieldValueWithoutInjectionCheck(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            if (quoteStyle == QuoteStyle.Always)
            {
                EnsureCapacity(2);
                buffer[bufferPosition++] = quote;
                buffer[bufferPosition++] = quote;
            }
            return;
        }

        switch (quoteStyle)
        {
            case QuoteStyle.Always:
                WriteQuotedFieldWithKnownQuoteCount(value, quoting.CountQuotes(value));
                break;
            case QuoteStyle.Never:
                WriteUnquotedField(value);
                break;
            case QuoteStyle.WhenNeeded:
            default:
                var (needsQuoting, quoteCount) = quoting.AnalyzeFieldForQuoting(value);
                if (needsQuoting)
                {
                    WriteQuotedFieldWithKnownQuoteCount(value, quoteCount);
                }
                else
                {
                    WriteUnquotedField(value);
                }
                break;
        }
    }

    /// <summary>
    /// Writes a quoted field with a prefix character (for injection protection).
    /// </summary>
    private void WriteQuotedFieldWithPrefix(char prefix, ReadOnlySpan<char> value)
    {
        int quoteCount = quoting.CountQuotes(value);
        // Total size: opening quote + prefix + value + escaped quotes + closing quote
        int requiredSize = 3 + value.Length + quoteCount;
        EnsureCapacity(requiredSize);

        buffer[bufferPosition++] = quote;
        buffer[bufferPosition++] = prefix;

        if (quoteCount == 0)
        {
            value.CopyTo(buffer.AsSpan(bufferPosition));
            bufferPosition += value.Length;
        }
        else
        {
            WriteWithQuoteEscaping(value);
        }

        buffer[bufferPosition++] = quote;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteSpanFormattableField<T>(T value, string? format)
        where T : ISpanFormattable
    {
        BeginField();

        if (IsNumber<T>())
        {
            format ??= recordNumberFormat;
            if (recordRanges is not null)
                CheckRange(value);
        }

        WriteSpanFormattableDirectly(value, format);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteUnquotedField(ReadOnlySpan<char> value)
    {
        EnsureCapacity(value.Length);
        value.CopyTo(buffer.AsSpan(bufferPosition));
        bufferPosition += value.Length;
    }

    /// <summary>
    /// Writes a quoted field when we already know the quote count (from single-pass analysis).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteQuotedFieldWithKnownQuoteCount(ReadOnlySpan<char> value, int quoteCount)
    {
        // Total size: opening quote + value + escaped quotes + closing quote
        int requiredSize = 2 + value.Length + quoteCount;
        EnsureCapacity(requiredSize);

        buffer[bufferPosition++] = quote;

        if (quoteCount == 0)
        {
            // Fast path: no quotes to escape - just copy
            value.CopyTo(buffer.AsSpan(bufferPosition));
            bufferPosition += value.Length;
        }
        else
        {
            // Escape quotes by doubling them
            WriteWithQuoteEscaping(value);
        }

        buffer[bufferPosition++] = quote;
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
                buffer[bufferPosition++] = q;
            }
            buffer[bufferPosition++] = c;
        }
    }

    /// <summary>Counts the next field against the column limit and separates it from the previous one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BeginField()
    {
        ThrowIfDisposed();

        // Check column count limit
        currentRowColumnCount++;
        if (maxColumnCount.HasValue && currentRowColumnCount > maxColumnCount.Value)
            ThrowTooManyColumns(maxColumnCount.Value);

        if (!isFirstFieldInRow)
        {
            WriteDelimiter();
        }
        isFirstFieldInRow = false;
    }

    [DoesNotReturn]
    private static void ThrowTooManyColumns(int maximum)
        => throw new CsvException(
            CsvErrorCode.TooManyColumnsWritten,
            $"Row exceeds maximum column count of {maximum}");
}
