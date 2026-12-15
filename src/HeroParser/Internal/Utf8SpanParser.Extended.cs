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
    /// <summary>Attempts to parse a char span representing either a single character or a <c>char:&lt;c&gt;</c> token.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryParseCharSpan(ReadOnlySpan<char> chars, out char result)
    {
        if (chars.Length == 1)
        {
            result = chars[0];
            return true;
        }

        if (chars.Length == CHAR_TOKEN_PREFIX.Length + 1 && chars.StartsWith(CHAR_TOKEN_PREFIX.AsSpan(), StringComparison.Ordinal))
        {
            result = chars[^1];
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>Attempts to parse the UTF-8 span representing a single UTF-16 character.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseChar(out char result)
    {
        if (utf8.IsEmpty)
        {
            result = default;
            return false;
        }

        if (utf8.Length == 1 && utf8[0] < 0x80)
        {
            result = (char)utf8[0];
            return true;
        }

        ReadOnlySpan<byte> payload = utf8.Length > CharTokenPrefixUtf8.Length && utf8.StartsWith(CharTokenPrefixUtf8)
            ? utf8[CharTokenPrefixUtf8.Length..]
            : utf8;

        if (payload.Length == 1 && payload[0] < 0x80)
        {
            result = (char)payload[0];
            return true;
        }

        if (payload.Length <= 4)
        {
            Span<char> chars = stackalloc char[4];
            if (Utf8.ToUtf16(payload, chars, out _, out int charsWritten, replaceInvalidSequences: false) == OperationStatus.Done &&
                charsWritten == 1)
            {
                result = chars[0];
                return true;
            }
        }

        result = default;
        return false;
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="Half"/> using the specified culture and styles.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseHalf(IFormatProvider? provider, NumberStyles styles, out Half result)
    {
        if (Half.TryParse(utf8, styles, provider, out result))
            return true;

        return !IsInvariant(provider) && TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => new CultureNumberParser(state.Provider).TryParse(chars, state.Styles, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as an <see cref="Int128"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseInt128(IFormatProvider? provider, out Int128 result)
    {
        if (Int128.TryParse(utf8, NumberStyles.Integer, provider, out result))
            return true;

        return !IsInvariant(provider) && TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => new CultureNumberParser(p).TryParse(chars, NumberStyles.Integer, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="UInt128"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseUInt128(IFormatProvider? provider, out UInt128 result)
        => UInt128.TryParse(utf8, NumberStyles.Integer, provider, out result);

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="BigInteger"/> using the specified culture.</summary>
    internal bool TryParseBigInteger(IFormatProvider? provider, out BigInteger result)
        => TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => new CultureNumberParser(p).TryParse(chars, NumberStyles.Integer, out parsed),
            out result);

    /// <summary>Attempts to parse a non-empty UTF-8 span as a <see cref="Uri"/>.</summary>
    internal bool TryParseUri([NotNullWhen(true)] out Uri? result)
    {
        if (IsNullOrWhiteSpace())
        {
            result = null;
            return false;
        }

        string decoded = Decode().Trim();
        return Uri.TryCreate(decoded, UriKind.RelativeOrAbsolute, out result);
    }

    /// <summary>Attempts to parse the UTF-8 Base64-encoded span into a byte array.</summary>
    internal bool TryParseBase64Bytes([NotNullWhen(true)] out byte[]? result)
    {
        ReadOnlySpan<byte> trimmed = TrimAsciiWhiteSpace(utf8);
        if (trimmed.StartsWith(EmptyBase64TokenUtf8))
            trimmed = trimmed[EmptyBase64TokenUtf8.Length..];

        if (trimmed.IsEmpty)
        {
            result = [];
            return true;
        }

        int maxDecoded = Base64.GetMaxDecodedFromUtf8Length(trimmed.Length);
        byte[]? rented = maxDecoded > 1024 ? ArrayPool<byte>.Shared.Rent(maxDecoded) : null;
        Span<byte> buffer = rented is not null ? rented : stackalloc byte[maxDecoded];
        try
        {
            if (Base64.DecodeFromUtf8(trimmed, buffer, out _, out int bytesWritten) == OperationStatus.Done)
            {
                result = buffer[..bytesWritten].ToArray();
                return true;
            }

            result = null;
            return false;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Attempts to parse a char Base64-encoded span into a byte array.</summary>
    internal static bool TryParseBase64Chars(ReadOnlySpan<char> chars, [NotNullWhen(true)] out byte[]? result)
    {
        ReadOnlySpan<char> trimmed = chars.Trim();
        if (trimmed.StartsWith(EMPTY_BASE64_TOKEN.AsSpan(), StringComparison.Ordinal))
            trimmed = trimmed[EMPTY_BASE64_TOKEN.Length..];

        if (trimmed.IsEmpty)
        {
            result = [];
            return true;
        }

        int maxDecoded = (trimmed.Length * 3 + 3) / 4;
        byte[]? rented = maxDecoded > 1024 ? ArrayPool<byte>.Shared.Rent(maxDecoded) : null;
        Span<byte> buffer = rented is not null ? rented : stackalloc byte[maxDecoded];
        try
        {
            if (Convert.TryFromBase64Chars(trimmed, buffer, out int bytesWritten))
            {
                result = buffer[..bytesWritten].ToArray();
                return true;
            }

            result = null;
            return false;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Attempts to parse the UTF-8 span directly using <see cref="IUtf8SpanParsable{T}"/> without intermediate UTF-16 conversion.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseUtf8Isomorphic<T>(
        IFormatProvider? provider,
        [MaybeNullWhen(false)] out T result)
        where T : IUtf8SpanParsable<T>
        => T.TryParse(utf8, provider, out result);

    /// <summary>
    /// Attempts to parse a UTF-16 char span using <see cref="IUtf8SpanParsable{T}"/> without allocating on typical field sizes.
    /// </summary>
    internal static bool TryParseUtf8FromChars<T>(
        ReadOnlySpan<char> chars,
        IFormatProvider? provider,
        [MaybeNullWhen(false)] out T result)
        where T : IUtf8SpanParsable<T>
    {
        if (chars.IsEmpty)
            return T.TryParse([], provider, out result);

        int maxBytes = Encoding.UTF8.GetMaxByteCount(chars.Length);
        if (maxBytes <= STACK_ALLOC_CHAR_LIMIT * 2)
        {
            Span<byte> stackBytes = stackalloc byte[maxBytes];
            int written = Encoding.UTF8.GetBytes(chars, stackBytes);
            return T.TryParse(stackBytes[..written], provider, out result);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(chars, rented);
            return T.TryParse(rented.AsSpan(0, written), provider, out result);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Attempts to parse the UTF-8 span as an enum of type <typeparamref name="TEnum"/>.</summary>
    internal bool TryParseEnum<TEnum>(bool ignoreCase, out TEnum result)
        where TEnum : struct, Enum
        => TryParseDecoded(
            utf8,
            ignoreCase,
            static (chars, ic, out parsed) => Enum.TryParse(chars, ic, out parsed),
            out result);

    /// <summary>Compares the UTF-8 byte span with a UTF-16 string without heap allocation on typical field sizes.</summary>
    internal bool EqualsString(
        string? other,
        StringComparison comparison = StringComparison.Ordinal)
    {
        if (other is null)
            return false;

        if (utf8.IsEmpty)
            return other.Length == 0;

        if (comparison == StringComparison.Ordinal &&
            Encoding.UTF8.GetMaxCharCount(utf8.Length) < other.Length)
        {
            return false;
        }

        int maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
        if (maxChars <= STACK_ALLOC_CHAR_LIMIT)
        {
            Span<char> chars = stackalloc char[maxChars];
            int written = Encoding.UTF8.GetChars(utf8, chars);
            return chars[..written].Equals(other.AsSpan(), comparison);
        }

        char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = Encoding.UTF8.GetChars(utf8, rented);
            return rented.AsSpan(0, written).Equals(other.AsSpan(), comparison);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

}
