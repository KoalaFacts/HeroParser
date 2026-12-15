using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace HeroParser.Internal;

internal readonly ref partial struct Utf8SpanParser
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> TrimAsciiWhiteSpace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        while (start < span.Length && IsAsciiWhiteSpace(span[start]))
            start++;
        int end = span.Length - 1;
        while (end >= start && IsAsciiWhiteSpace(span[end]))
            end--;
        return span[start..(end + 1)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhiteSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\v' or (byte)'\f';

    private static bool TryParseDecoded<TState, TResult>(
        ReadOnlySpan<byte> span,
        TState state,
        DecodedCharParser<TState, TResult> parser,
        out TResult result)
    {
        if (span.IsEmpty)
            return parser([], state, out result);

        int maxChars = Encoding.UTF8.GetMaxCharCount(span.Length);
        if (maxChars <= STACK_ALLOC_CHAR_LIMIT)
        {
            Span<char> chars = stackalloc char[maxChars];
            int written = Encoding.UTF8.GetChars(span, chars);
            return parser(chars[..written], state, out result);
        }

        char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = Encoding.UTF8.GetChars(span, rented);
            return parser(rented.AsSpan(0, written), state, out result);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool TryParseDecodedExact<TStyle, TResult>(
        ReadOnlySpan<byte> span,
        ReadOnlySpan<char> format,
        IFormatProvider? provider,
        TStyle styles,
        DecodedFormattedCharParser<TStyle, TResult> parser,
        out TResult result)
    {
        if (span.IsEmpty)
            return parser([], format, provider, styles, out result);

        int maxChars = Encoding.UTF8.GetMaxCharCount(span.Length);
        if (maxChars <= STACK_ALLOC_CHAR_LIMIT)
        {
            Span<char> chars = stackalloc char[maxChars];
            int written = Encoding.UTF8.GetChars(span, chars);
            return parser(chars[..written], format, provider, styles, out result);
        }

        char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = Encoding.UTF8.GetChars(span, rented);
            return parser(rented.AsSpan(0, written), format, provider, styles, out result);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool IsNonAsciiWhiteSpace(ReadOnlySpan<byte> span)
    {
        int maxChars = Encoding.UTF8.GetMaxCharCount(span.Length);
        if (maxChars <= STACK_ALLOC_CHAR_LIMIT)
        {
            Span<char> chars = stackalloc char[maxChars];
            int written = Encoding.UTF8.GetChars(span, chars);
            return chars[..written].IsWhiteSpace();
        }

        char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = Encoding.UTF8.GetChars(span, rented);
            return rented.AsSpan(0, written).IsWhiteSpace();
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsInvariant(IFormatProvider? provider)
        => provider is null || Equals(provider, CultureInfo.InvariantCulture);
}
