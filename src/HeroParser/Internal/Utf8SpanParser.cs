using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace HeroParser.Internal;

/// <summary>
/// Shared zero-allocation UTF-8 span parsing primitives for columns and internal binders.
/// Uses <see cref="Utf8Parser"/> on invariant fast paths and stackalloc/pooled char buffers otherwise.
/// </summary>
internal readonly ref partial struct Utf8SpanParser(ReadOnlySpan<byte> utf8)
{
    private const int STACK_ALLOC_CHAR_LIMIT = 256;
    internal const string EMPTY_BASE64_TOKEN = "base64:";
    private static ReadOnlySpan<byte> EmptyBase64TokenUtf8 => "base64:"u8;
    internal const string CHAR_TOKEN_PREFIX = "char:";
    private static ReadOnlySpan<byte> CharTokenPrefixUtf8 => "char:"u8;
    private readonly ReadOnlySpan<byte> utf8 = utf8;

    private delegate bool DecodedCharParser<TState, TResult>(ReadOnlySpan<char> chars, TState state, out TResult result);

    private delegate bool DecodedFormattedCharParser<TStyle, TResult>(
        ReadOnlySpan<char> chars,
        ReadOnlySpan<char> format,
        IFormatProvider? provider,
        TStyle styles,
        out TResult result);

    /// <summary>Returns <see langword="true"/> when the encoding matches UTF-8.</summary>
    internal static bool IsUtf8Encoding(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        return encoding.CodePage == Encoding.UTF8.CodePage;
    }

    /// <summary>
    /// Returns <see langword="true"/> when UTF-8 byte spans can be decoded using standard replacement semantics
    /// without invoking a custom or exception-throwing <see cref="DecoderFallback"/>.
    /// </summary>
    internal static bool SupportsDirectUtf8Bytes(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        return encoding.CodePage == Encoding.UTF8.CodePage
            && encoding.DecoderFallback is DecoderReplacementFallback { DefaultString: "\uFFFD" };
    }

    /// <summary>Decodes the UTF-8 span to a managed string.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal string Decode() => Encoding.UTF8.GetString(utf8);

    /// <summary>
    /// Parses the UTF-8 span using <see cref="ISpanParsable{T}"/> without allocating on typical field sizes.
    /// </summary>
    internal T ParseIsomorphic<T>(IFormatProvider? provider)
        where T : ISpanParsable<T>
    {
        if (utf8.IsEmpty)
            return T.Parse([], provider);

        int maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
        if (maxChars <= STACK_ALLOC_CHAR_LIMIT)
        {
            Span<char> chars = stackalloc char[maxChars];
            int written = Encoding.UTF8.GetChars(utf8, chars);
            return T.Parse(chars[..written], provider);
        }

        char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = Encoding.UTF8.GetChars(utf8, rented);
            return T.Parse(rented.AsSpan(0, written), provider);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Attempts to parse the UTF-8 span using <see cref="ISpanParsable{T}"/> without allocating on typical field sizes.
    /// </summary>
    internal bool TryParseIsomorphic<T>(
        IFormatProvider? provider,
        [MaybeNullWhen(false)] out T result)
        where T : ISpanParsable<T>
    {
        if (utf8.IsEmpty)
            return T.TryParse([], provider, out result);

        int maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
        if (maxChars <= STACK_ALLOC_CHAR_LIMIT)
        {
            Span<char> chars = stackalloc char[maxChars];
            int written = Encoding.UTF8.GetChars(utf8, chars);
            return T.TryParse(chars[..written], provider, out result);
        }

        char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = Encoding.UTF8.GetChars(utf8, rented);
            return T.TryParse(rented.AsSpan(0, written), provider, out result);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Checks whether the UTF-8 byte span is empty or contains only whitespace characters without heap allocation.
    /// </summary>
    internal bool IsNullOrWhiteSpace()
    {
        if (utf8.IsEmpty)
            return true;

        foreach (byte value in utf8)
        {
            if (value > 0x7F)
                return IsNonAsciiWhiteSpace(utf8);

            if (!char.IsWhiteSpace((char)value))
                return false;
        }

        return true;
    }

}
