using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Rows;

public readonly ref partial struct CsvColumn<T> where T : unmanaged, IEquatable<T>
{
    /// <summary>Attempts to parse the column as a <see cref="TimeZoneInfo"/> from its identifier.</summary>
    public bool TryParseTimeZoneInfo(out TimeZoneInfo result)
    {
        if (data.IsEmpty)
        {
            result = default!;
            return false;
        }

        try
        {
            string id;
            if (typeof(T) == typeof(char))
            {
                id = new string(GetCharSpan());
            }
            else if (typeof(T) == typeof(byte))
            {
                id = Decode();
            }
            else
            {
                result = default!;
                return false;
            }

            result = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            result = default!;
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            result = default!;
            return false;
        }
    }

    /// <summary>Attempts to parse the column as a <see cref="Guid"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseGuid(out Guid result)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseGuid(out result);
        }
        if (typeof(T) == typeof(char))
        {
            return Guid.TryParse(GetCharSpan(), out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="byte"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseByte(out byte result)
    {
        if (typeof(T) == typeof(byte))
        {
            return Utf8Parser.TryParse(GetByteSpan(), out result, out int consumed) && consumed == data.Length;
        }
        if (typeof(T) == typeof(char))
        {
            return byte.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as an <see cref="sbyte"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseSByte(out sbyte result)
    {
        if (typeof(T) == typeof(byte))
        {
            return Utf8Parser.TryParse(GetByteSpan(), out result, out int consumed) && consumed == data.Length;
        }
        if (typeof(T) == typeof(char))
        {
            return sbyte.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Attempts to parse the column as an enum of type <typeparamref name="TEnum"/> using case-insensitive matching.
    /// </summary>
    public bool TryParseEnum<TEnum>(out TEnum result) where TEnum : struct, Enum
    {
        if (typeof(T) == typeof(char))
        {
            return Enum.TryParse(GetCharSpan(), ignoreCase: true, out result);
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseEnum(ignoreCase: true, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="TimeSpan"/> using invariant culture.</summary>
    public bool TryParseTimeSpan(out TimeSpan result)
        => TryParseTimeSpan(out result, CultureInfo.InvariantCulture);

    /// <summary>Attempts to parse the column as a <see cref="TimeSpan"/> using the specified format provider.</summary>
    public bool TryParseTimeSpan(out TimeSpan result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(char))
        {
            return TimeSpan.TryParse(GetCharSpan(), provider, out result);
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseTimeSpan(provider, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="TimeSpan"/> using an exact format and culture.</summary>
    public bool TryParseTimeSpan(out TimeSpan result, string format, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(char))
        {
            return TimeSpan.TryParseExact(GetCharSpan(), format, provider, out result);
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseTimeSpanExact(format, provider, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="TimeSpan"/> using an exact format and invariant culture.</summary>
    public bool TryParseTimeSpan(out TimeSpan result, string format)
        => TryParseTimeSpan(out result, format, CultureInfo.InvariantCulture);

    /// <summary>Attempts to parse the column as a single <see cref="char"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseChar(out char result)
    {
        if (typeof(T) == typeof(char))
            return Utf8SpanParser.TryParseCharSpan(GetCharSpan(), out result);
        if (typeof(T) == typeof(byte))
            return new Utf8SpanParser(GetByteSpan()).TryParseChar(out result);
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="Half"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseHalf(out Half result)
        => TryParseHalf(out result, CultureInfo.InvariantCulture);

    /// <summary>Attempts to parse the column as a <see cref="Half"/> using the specified format provider.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseHalf(out Half result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseHalf(provider, NumberStyles.Float | NumberStyles.AllowThousands, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return new CultureNumberParser(provider).TryParse(GetCharSpan(), NumberStyles.Float | NumberStyles.AllowThousands, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as an <see cref="Int128"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseInt128(out Int128 result)
        => TryParseInt128(out result, CultureInfo.InvariantCulture);

    /// <summary>Attempts to parse the column as an <see cref="Int128"/> using the specified format provider.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseInt128(out Int128 result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseInt128(provider, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return new CultureNumberParser(provider).TryParse(GetCharSpan(), NumberStyles.Integer, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="UInt128"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseUInt128(out UInt128 result)
        => TryParseUInt128(out result, CultureInfo.InvariantCulture);

    /// <summary>Attempts to parse the column as a <see cref="UInt128"/> using the specified format provider.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseUInt128(out UInt128 result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseUInt128(provider, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return UInt128.TryParse(GetCharSpan(), NumberStyles.Integer, provider, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="BigInteger"/> using invariant culture.</summary>
    public bool TryParseBigInteger(out BigInteger result)
        => TryParseBigInteger(out result, CultureInfo.InvariantCulture);

    /// <summary>Attempts to parse the column as a <see cref="BigInteger"/> using the specified format provider.</summary>
    public bool TryParseBigInteger(out BigInteger result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseBigInteger(provider, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return new CultureNumberParser(provider).TryParse(GetCharSpan(), NumberStyles.Integer, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse a non-empty column as a <see cref="Uri"/>.</summary>
    public bool TryParseUri([NotNullWhen(true)] out Uri? result)
    {
        if (typeof(T) == typeof(char))
        {
            ReadOnlySpan<char> chars = GetCharSpan();
            if (chars.IsEmpty || chars.IsWhiteSpace())
            {
                result = null;
                return false;
            }
            return Uri.TryCreate(new string(chars.Trim()), UriKind.RelativeOrAbsolute, out result);
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseUri(out result);
        }
        result = null;
        return false;
    }

    /// <summary>Attempts to parse a Base64-encoded column into a byte array.</summary>
    public bool TryParseBase64Bytes([NotNullWhen(true)] out byte[]? result)
    {
        if (typeof(T) == typeof(char))
        {
            return Utf8SpanParser.TryParseBase64Chars(GetCharSpan(), out result);
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseBase64Bytes(out result);
        }
        result = null;
        return false;
    }

}
