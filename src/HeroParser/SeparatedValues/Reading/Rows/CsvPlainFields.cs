using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HeroParser.Internal;

namespace HeroParser.SeparatedValues.Reading.Rows;

/// <summary>
/// The fields of one row that needs no trimming, for source-generated binders. Not meant to be used
/// from other code: the indexes are not checked, and the first field must start 32 bytes or more into the buffer.
/// </summary>
/// <remarks>
/// Each number is first read by a shortcut for its usual form; the methods at the end take every other text. They get
/// variables of their own to write to, so that the values of the usual path can stay in registers.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly ref struct CsvPlainFields
{
    private readonly ref byte buffer;
    private readonly ref readonly int ends;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPlainFields(ref byte buffer, ref readonly int ends)
    {
        this.buffer = ref buffer;
        this.ends = ref ends;
    }

    /// <summary>Gets a field as a column.</summary>
    /// <param name="index">The column index.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CsvColumn<byte> GetColumn(int index)
    {
        ref byte field = ref GetField(index, out _, out int length);
        return new CsvColumn<byte>(MemoryMarshal.CreateReadOnlySpan(ref field, length));
    }

    /// <summary>Decodes a field.</summary>
    /// <param name="index">The column index.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string ReadString(int index)
    {
        ref byte field = ref GetField(index, out _, out int length);
        return Utf8SpanParser.Decode(ref field, length);
    }

    /// <summary>Decodes a field that can be quoted.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="quote">The quote character, or a negative number when the row holds none.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string ReadString(int index, int quote)
    {
        ref byte field = ref GetField(index, out _, out int length);
        return quote < 0 ? Utf8SpanParser.Decode(ref field, length) : Utf8SpanParser.DecodeQuoted(ref field, length, (byte)quote);
    }

    /// <summary>Gets whether a field holds the quote character, so that it is not the value itself.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="quote">The quote character, or a negative number when the row holds none.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool HoldsQuote(int index, int quote)
        => quote >= 0 && GetColumn(index).Span.Contains((byte)quote);

    /// <summary>Reads an <see cref="int"/>.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadInt32(int index, out int value)
    {
        GetField(index, out int start, out int length);
        long number = PlainDigits.ReadInteger(ref buffer, start, length);
        int result = (int)number;
        if (result == number)
        {
            value = result;
            return true;
        }

        bool parsed = TryParseInt32(ref buffer, in ends, index, out int general);
        value = general;
        return parsed;
    }

    /// <summary>Reads a <see cref="long"/>.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadInt64(int index, out long value)
    {
        GetField(index, out int start, out int length);
        long result = PlainDigits.ReadInteger(ref buffer, start, length);
        if (result != PlainDigits.NOT_AN_INTEGER)
        {
            value = result;
            return true;
        }

        bool parsed = TryParseInt64(ref buffer, in ends, index, out long general);
        value = general;
        return parsed;
    }

    /// <summary>Reads a <see cref="double"/> with the invariant culture.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadDouble(int index, out double value)
    {
        GetField(index, out int start, out int length);
        double result = PlainDigits.ReadDouble(ref buffer, start, length);
        if (!double.IsNaN(result))
        {
            value = result;
            return true;
        }

        bool parsed = TryParseDouble(ref buffer, in ends, index, out double general);
        value = general;
        return parsed;
    }

    /// <summary>Reads a <see cref="decimal"/> with the invariant culture.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadDecimal(int index, out decimal value)
    {
        GetField(index, out int start, out int length);
        if (PlainDecimal.TryReadInvariant(ref buffer, start, length, out decimal result))
        {
            value = result;
            return true;
        }

        bool parsed = TryParseDecimal(ref buffer, in ends, index, out decimal general);
        value = general;
        return parsed;
    }

    /// <summary>Reads a <see cref="bool"/>.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadBoolean(int index, out bool value)
    {
        ref byte field = ref GetField(index, out _, out int length);
        if (Utf8SpanParser.TryParseShortBoolean(ref field, length, out bool result))
        {
            value = result;
            return true;
        }

        bool parsed = TryParseBoolean(ref buffer, in ends, index, out bool general);
        value = general;
        return parsed;
    }

    /// <summary>Reads a <see cref="DateTime"/> with the invariant culture.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="value">The value.</param>
    /// <param name="format"><c>yyyy-MM-dd</c>, or <see langword="null"/> for every text that the framework reads.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadDateTime(int index, out DateTime value, string? format = null)
    {
        ref byte field = ref GetField(index, out _, out int length);
        DateTime result = FixedDateTimeFormat.ReadIsoDate(ref field, length);
        if (result != default)
        {
            value = result;
            return true;
        }

        bool parsed = TryParseDateTime(ref buffer, in ends, index, format, out DateTime general);
        value = general;
        return parsed;
    }

    /// <summary>Reads a <see cref="DateOnly"/> with the invariant culture.</summary>
    /// <param name="index">The column index.</param>
    /// <param name="value">The value.</param>
    /// <param name="format"><c>yyyy-MM-dd</c>, or <see langword="null"/> for every text that the framework reads.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadDateOnly(int index, out DateOnly value, string? format = null)
    {
        ref byte field = ref GetField(index, out _, out int length);
        DateTime result = FixedDateTimeFormat.ReadIsoDate(ref field, length);
        if (result != default)
        {
            value = DateOnly.FromDateTime(result);
            return true;
        }

        bool parsed = TryParseDateOnly(ref buffer, in ends, index, format, out DateOnly general);
        value = general;
        return parsed;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseInt32(ref byte buffer, ref readonly int ends, int index, out int value)
        => new CsvPlainFields(ref buffer, in ends).GetColumn(index).TryParseInt32(out value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseInt64(ref byte buffer, ref readonly int ends, int index, out long value)
        => new CsvPlainFields(ref buffer, in ends).GetColumn(index).TryParseInt64(out value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseDouble(ref byte buffer, ref readonly int ends, int index, out double value)
        => new CsvPlainFields(ref buffer, in ends).GetColumn(index).TryParseDouble(out value, CultureInfo.InvariantCulture);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseDecimal(ref byte buffer, ref readonly int ends, int index, out decimal value)
        => new CsvPlainFields(ref buffer, in ends).GetColumn(index).TryParseDecimal(out value, CultureInfo.InvariantCulture);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseBoolean(ref byte buffer, ref readonly int ends, int index, out bool value)
        => new CsvPlainFields(ref buffer, in ends).GetColumn(index).TryParseBoolean(out value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseDateTime(ref byte buffer, ref readonly int ends, int index, string? format, out DateTime value)
    {
        var column = new CsvPlainFields(ref buffer, in ends).GetColumn(index);
        return format is null
            ? column.TryParseDateTime(out value, CultureInfo.InvariantCulture)
            : column.TryParseDateTime(out value, format, CultureInfo.InvariantCulture);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseDateOnly(ref byte buffer, ref readonly int ends, int index, string? format, out DateOnly value)
    {
        var column = new CsvPlainFields(ref buffer, in ends).GetColumn(index);
        return format is null
            ? column.TryParseDateOnly(out value, CultureInfo.InvariantCulture)
            : column.TryParseDateOnly(out value, format, CultureInfo.InvariantCulture);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref byte GetField(int index, out int start, out int length)
    {
        ref int fieldEnds = ref Unsafe.Add(ref Unsafe.AsRef(in ends), (nint)(uint)index);
        start = fieldEnds + 1;
        length = Unsafe.Add(ref fieldEnds, 1) - start;
        return ref Unsafe.Add(ref buffer, (nint)(uint)start);
    }
}
