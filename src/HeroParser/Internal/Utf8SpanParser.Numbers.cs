using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace HeroParser.Internal;

internal readonly ref partial struct Utf8SpanParser
{
    /// <summary>Attempts to parse the UTF-8 span as an <see cref="int"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseInt32(IFormatProvider? provider, out int result)
    {
        if (IsInvariant(provider) &&
            (TryParseShortInt32(out result) || (Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length)))
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => new CultureNumberParser(p).TryParse(chars, NumberStyles.Integer, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="long"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseInt64(IFormatProvider? provider, out long result)
    {
        if (IsInvariant(provider) &&
            (TryParseShortInt64(out result) || (Utf8Parser.TryParse(utf8, out result, out int consumed) && consumed == utf8.Length)))
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => new CultureNumberParser(p).TryParse(chars, NumberStyles.Integer, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="short"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseInt16(IFormatProvider? provider, out short result)
    {
        if (IsInvariant(provider) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => new CultureNumberParser(p).TryParse(chars, NumberStyles.Integer, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="byte"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseByte(IFormatProvider? provider, out byte result)
    {
        if (IsInvariant(provider) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => new CultureNumberParser(p).TryParse(chars, NumberStyles.Integer, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="uint"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseUInt32(IFormatProvider? provider, out uint result)
    {
        if (IsInvariant(provider) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => uint.TryParse(chars, NumberStyles.Integer, p, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="ulong"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseUInt64(IFormatProvider? provider, out ulong result)
    {
        if (IsInvariant(provider) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => ulong.TryParse(chars, NumberStyles.Integer, p, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="ushort"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseUInt16(IFormatProvider? provider, out ushort result)
    {
        if (IsInvariant(provider) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => ushort.TryParse(chars, NumberStyles.Integer, p, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as an <see cref="sbyte"/> using the specified culture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseSByte(IFormatProvider? provider, out sbyte result)
    {
        if (IsInvariant(provider) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            provider,
            static (chars, p, out parsed) => new CultureNumberParser(p).TryParse(chars, NumberStyles.Integer, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="decimal"/> using the specified culture and styles.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseDecimal(IFormatProvider? provider, NumberStyles styles, out decimal result)
    {
        if (styles == NumberStyles.Number && new PlainDecimal(provider).TryParse(utf8, out result))
            return true;

        if (IsInvariant(provider) &&
            styles == NumberStyles.Number &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => new CultureNumberParser(state.Provider).TryParse(chars, state.Styles, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="double"/> using the specified culture and styles.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseDouble(IFormatProvider? provider, NumberStyles styles, out double result)
    {
        if (IsInvariant(provider) && styles == (NumberStyles.Float | NumberStyles.AllowThousands) && TryParsePlainDouble(out result))
            return true;

        return TryParseDoubleGeneral(provider, styles, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryParseDoubleGeneral(IFormatProvider? provider, NumberStyles styles, out double result)
    {
        if (IsInvariant(provider) &&
            styles == (NumberStyles.Float | NumberStyles.AllowThousands) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => new CultureNumberParser(state.Provider).TryParse(chars, state.Styles, out parsed),
            out result);
    }

    /// <summary>Attempts to parse the UTF-8 span as a <see cref="float"/> using the specified culture and styles.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseSingle(IFormatProvider? provider, NumberStyles styles, out float result)
    {
        if (IsInvariant(provider) && styles == (NumberStyles.Float | NumberStyles.AllowThousands) && TryParsePlainSingle(out result))
            return true;

        return TryParseSingleGeneral(provider, styles, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryParseSingleGeneral(IFormatProvider? provider, NumberStyles styles, out float result)
    {
        if (IsInvariant(provider) &&
            styles == (NumberStyles.Float | NumberStyles.AllowThousands) &&
            Utf8Parser.TryParse(utf8, out result, out int consumed) &&
            consumed == utf8.Length)
        {
            return true;
        }

        return TryParseDecoded(
            utf8,
            (Styles: styles, Provider: provider),
            static (chars, state, out parsed) => new CultureNumberParser(state.Provider).TryParse(chars, state.Styles, out parsed),
            out result);
    }

    /// <summary>Parses a number with only digits, a minus and a point; <see langword="false"/> means "not handled here".</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParsePlainDouble(out double result)
    {
        result = PlainDigits.ReadDouble(ref MemoryMarshal.GetReference(utf8), utf8.Length);
        return !double.IsNaN(result);
    }

    /// <summary>Parses a number with only digits, a minus and a point; <see langword="false"/> means "not handled here".</summary>
    internal bool TryParsePlainSingle(out float result)
    {
        if (PlainDigits.TryRead(utf8, out ulong digits, out int scale, out bool negative))
            return PlainDigits.TryToSingle(digits, scale, negative, out result);

        result = 0;
        return false;
    }
}
