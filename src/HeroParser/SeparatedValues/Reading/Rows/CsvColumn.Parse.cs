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
    /// <summary>Parses the column using <see cref="ISpanParsable{TResult}"/> and invariant culture.</summary>
    /// <remarks>For byte spans, uses stack allocation for fields up to 256 UTF-16 characters.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult Parse<TResult>() where TResult : ISpanParsable<TResult>
        => Parse<TResult>(CultureInfo.InvariantCulture);

    /// <summary>Parses the column using <see cref="ISpanParsable{TResult}"/> and the specified format provider.</summary>
    /// <remarks>For byte spans, uses stack allocation for fields up to 256 UTF-16 characters.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult Parse<TResult>(IFormatProvider? provider) where TResult : ISpanParsable<TResult>
    {
        if (typeof(T) == typeof(char))
        {
            return TResult.Parse(GetCharSpan(), provider);
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).ParseIsomorphic<TResult>(provider);
        }
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    /// <summary>Attempts to parse the column using <see cref="ISpanParsable{TResult}"/> and invariant culture.</summary>
    /// <remarks>For byte spans, uses stack allocation for fields up to 256 UTF-16 characters.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParse<TResult>([MaybeNullWhen(false)] out TResult result) where TResult : ISpanParsable<TResult>
        => TryParse(out result, CultureInfo.InvariantCulture);

    /// <summary>Attempts to parse the column using <see cref="ISpanParsable{TResult}"/> and the specified format provider.</summary>
    /// <remarks>For byte spans, uses stack allocation for fields up to 256 UTF-16 characters.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParse<TResult>([MaybeNullWhen(false)] out TResult result, IFormatProvider? provider) where TResult : ISpanParsable<TResult>
    {
        if (typeof(T) == typeof(char))
        {
            return TResult.TryParse(GetCharSpan(), provider, out result);
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseIsomorphic<TResult>(provider, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column using <see cref="IUtf8SpanParsable{TResult}"/> and the specified format provider.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseUtf8<TResult>([MaybeNullWhen(false)] out TResult result, IFormatProvider? provider = null) where TResult : IUtf8SpanParsable<TResult>
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseUtf8Isomorphic(provider ?? CultureInfo.InvariantCulture, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return Utf8SpanParser.TryParseUtf8FromChars(GetCharSpan(), provider ?? CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as an <see cref="int"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseInt32(out int result)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseShortInt32(out result) || TryParseGeneral(GetByteSpan(), out result);
        }
        if (typeof(T) == typeof(char))
        {
            return int.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="short"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseInt16(out short result)
    {
        if (typeof(T) == typeof(byte))
        {
            return Utf8Parser.TryParse(GetByteSpan(), out result, out int consumed) && consumed == data.Length;
        }
        if (typeof(T) == typeof(char))
        {
            return short.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="uint"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseUInt32(out uint result)
    {
        if (typeof(T) == typeof(byte))
        {
            return Utf8Parser.TryParse(GetByteSpan(), out result, out int consumed) && consumed == data.Length;
        }
        if (typeof(T) == typeof(char))
        {
            return uint.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="ushort"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseUInt16(out ushort result)
    {
        if (typeof(T) == typeof(byte))
        {
            return Utf8Parser.TryParse(GetByteSpan(), out result, out int consumed) && consumed == data.Length;
        }
        if (typeof(T) == typeof(char))
        {
            return ushort.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="long"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseInt64(out long result)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseShortInt64(out result) || TryParseGeneral(GetByteSpan(), out result);
        }
        if (typeof(T) == typeof(char))
        {
            return long.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="ulong"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseUInt64(out ulong result)
    {
        if (typeof(T) == typeof(byte))
        {
            return Utf8Parser.TryParse(GetByteSpan(), out result, out int consumed) && consumed == data.Length;
        }
        if (typeof(T) == typeof(char))
        {
            return ulong.TryParse(GetCharSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="double"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseDouble(out double result)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParsePlainDouble(out result) || TryParseGeneral(GetByteSpan(), out result);
        }
        if (typeof(T) == typeof(char))
        {
            return double.TryParse(GetCharSpan(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="double"/> using the specified format provider.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseDouble(out double result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDouble(provider, NumberStyles.Float | NumberStyles.AllowThousands, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return new CultureNumberParser(provider).TryParse(GetCharSpan(), NumberStyles.Float | NumberStyles.AllowThousands, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="float"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseSingle(out float result)
    {
        if (typeof(T) == typeof(byte))
        {
            return Utf8Parser.TryParse(GetByteSpan(), out result, out int consumed) && consumed == data.Length;
        }
        if (typeof(T) == typeof(char))
        {
            return float.TryParse(GetCharSpan(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="float"/> using the specified format provider.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseSingle(out float result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseSingle(provider, NumberStyles.Float | NumberStyles.AllowThousands, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return new CultureNumberParser(provider).TryParse(GetCharSpan(), NumberStyles.Float | NumberStyles.AllowThousands, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="decimal"/> using invariant culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseDecimal(out decimal result)
    {
        if (typeof(T) == typeof(byte))
        {
            return TryParseInvariant(GetByteSpan(), out result);
        }
        if (typeof(T) == typeof(char))
        {
            return decimal.TryParse(GetCharSpan(), NumberStyles.Number, CultureInfo.InvariantCulture, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="decimal"/> using the specified format provider.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseDecimal(out decimal result, IFormatProvider? provider)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseDecimal(provider, NumberStyles.Number, out result);
        }
        if (typeof(T) == typeof(char))
        {
            return new CultureNumberParser(provider).TryParse(GetCharSpan(), NumberStyles.Number, out result);
        }
        result = default;
        return false;
    }

    /// <summary>Attempts to parse the column as a <see cref="bool"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryParseBoolean(out bool result)
    {
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).TryParseShortBoolean(out result) || TryParseGeneral(GetByteSpan(), out result);
        }
        if (typeof(T) == typeof(char))
        {
            return bool.TryParse(GetCharSpan(), out result);
        }
        result = default;
        return false;
    }

    // The general parsers stay out of the generated binders: inlined, their locals enlarge the stack frame that a
    // binder clears for every record.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseGeneral(ReadOnlySpan<byte> utf8, out int result)
        => Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseGeneral(ReadOnlySpan<byte> utf8, out long result)
        => Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseGeneral(ReadOnlySpan<byte> utf8, out double result)
        => Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseInvariant(ReadOnlySpan<byte> utf8, out decimal result)
        => new PlainDecimal(CultureInfo.InvariantCulture).TryParse(utf8, out result) ||
            (Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseGeneral(ReadOnlySpan<byte> utf8, out bool result)
    {
        while (!utf8.IsEmpty && utf8[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            utf8 = utf8[1..];
        while (!utf8.IsEmpty && utf8[^1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            utf8 = utf8[..^1];

        if (!utf8.IsEmpty && (utf8[0] >= 0x80 || utf8[^1] >= 0x80))
            return bool.TryParse(Encoding.UTF8.GetString(utf8), out result);

        return Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length;
    }
}
