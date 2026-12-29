using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.Internal;

/// <summary>
/// Shortcuts for the plain, short values that make up most fields. Each one either gives exactly the result of
/// the general parser or returns <see langword="false"/> and leaves the value to it.
/// </summary>
internal readonly ref partial struct Utf8SpanParser
{
    private const int MAX_SHORT_TEXT_LENGTH = 32;

    /// <summary>Parses an optional minus sign and up to sixteen digits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseShortInt32(out int result)
    {
        long value = PlainDigits.ReadInteger(ref MemoryMarshal.GetReference(utf8), utf8.Length);
        result = (int)value;
        return result == value;
    }

    /// <summary>Parses an optional minus sign and up to sixteen digits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseShortInt64(out long result)
    {
        result = PlainDigits.ReadInteger(ref MemoryMarshal.GetReference(utf8), utf8.Length);
        return result != PlainDigits.NOT_AN_INTEGER;
    }

    /// <summary>Parses "true" and "false" in any case.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseShortBoolean(out bool result)
        => TryParseShortBoolean(ref MemoryMarshal.GetReference(utf8), utf8.Length, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryParseShortBoolean(ref byte source, int length, out bool result)
    {
        result = false;
        if (length is not (4 or 5))
            return false;

        uint letters = Unsafe.ReadUnaligned<uint>(ref source) & 0xDFDFDFDF;
        if (!BitConverter.IsLittleEndian)
            return false;

        result = letters == 0x45555254; // TRUE
        return length == 4 ? result : letters == 0x534C4146 && (Unsafe.Add(ref source, 4) & 0xDF) == 'E'; // FALSE
    }

    /// <summary>Decodes the UTF-8 span to a managed string.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal string Decode() => Decode(ref MemoryMarshal.GetReference(utf8), utf8.Length);

    // Reference and length arrive in registers; a span would pass through memory for every field.
    internal static string Decode(ref byte source, int length)
    {
        if (!Vector128.IsHardwareAccelerated || length is 0 or > MAX_SHORT_TEXT_LENGTH)
            return new Utf8SpanParser(MemoryMarshal.CreateReadOnlySpan(ref source, length)).DecodeLong();

        // Two reads that may overlap cover every length of a class, so there is no loop over the characters.
        if (length >= 16)
        {
            nuint last = (nuint)(length - 16);
            if ((Vector128.LoadUnsafe(ref source) | Vector128.LoadUnsafe(ref source, last)).ExtractMostSignificantBits() == 0)
            {
                string text = new('\0', length);
                ref ushort target = ref NewStringData(text);
                Widen128(ref source, ref target, 0);
                Widen128(ref source, ref target, last);
                return text;
            }
        }
        else if (length >= 8)
        {
            nuint last = (nuint)(length - 8);
            ulong head = Unsafe.ReadUnaligned<ulong>(ref source);
            ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, last));
            if (((head | tail) & 0x8080808080808080) == 0)
            {
                string text = new('\0', length);
                ref ushort target = ref NewStringData(text);
                Vector128.WidenLower(Vector128.CreateScalarUnsafe(head).AsByte()).StoreUnsafe(ref target);
                Vector128.WidenLower(Vector128.CreateScalarUnsafe(tail).AsByte()).StoreUnsafe(ref target, last);
                return text;
            }
        }
        else if (length >= 4)
        {
            nuint last = (nuint)(length - 4);
            uint head = Unsafe.ReadUnaligned<uint>(ref source);
            uint tail = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, last));
            if (((head | tail) & 0x80808080) == 0)
            {
                string text = new('\0', length);
                ref ushort target = ref NewStringData(text);
                WidenFour(head, ref target);
                WidenFour(tail, ref Unsafe.Add(ref target, last));
                return text;
            }
        }
        else
        {
            byte first = source, middle = Unsafe.Add(ref source, length >> 1), final = Unsafe.Add(ref source, length - 1);
            if ((first | middle | final) < 0x80)
            {
                string text = new('\0', length);
                ref ushort target = ref NewStringData(text);
                target = first;
                Unsafe.Add(ref target, length >> 1) = middle;
                Unsafe.Add(ref target, length - 1) = final;
                return text;
            }
        }

        return new Utf8SpanParser(MemoryMarshal.CreateReadOnlySpan(ref source, length)).DecodeNonAscii();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WidenFour(uint ascii, ref ushort target)
        => Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref target),
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(ascii).AsByte()).AsUInt64().ToScalar());

    /// <summary>Decodes text of any length; quick above <see cref="MAX_SHORT_TEXT_LENGTH"/> bytes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string DecodeLong()
    {
        // Encoding.GetString validates and counts, then converts. Checking for ASCII is all the counting plain text needs.
        if (!Vector128.IsHardwareAccelerated || utf8.Length <= MAX_SHORT_TEXT_LENGTH)
            return Encoding.UTF8.GetString(utf8);
        return IsAsciiWithout(ref MemoryMarshal.GetReference(utf8), utf8.Length, 0x80) ? WidenLong() : DecodeNonAscii();
    }

    /// <summary>Decodes a CSV field that starts and ends with a quote, or holds none.</summary>
    internal static string DecodeQuoted(ref byte source, int length, byte quote)
    {
        ref byte value = ref source;
        int valueLength = length;
        if (length >= 2 && source == quote && Unsafe.Add(ref source, length - 1) == quote)
        {
            value = ref Unsafe.Add(ref source, 1);
            valueLength -= 2;
        }

        if (!Vector128.IsHardwareAccelerated || valueLength <= MAX_SHORT_TEXT_LENGTH)
        {
            if (!MemoryMarshal.CreateReadOnlySpan(ref value, valueLength).Contains(quote))
                return Decode(ref value, valueLength);
        }
        else if (IsAsciiWithout(ref value, valueLength, quote))
        {
            return new Utf8SpanParser(MemoryMarshal.CreateReadOnlySpan(ref value, valueLength)).WidenLong();
        }

        return new CsvPipeColumnText(quote, escape: null).Decode(MemoryMarshal.CreateReadOnlySpan(ref source, length));
    }

    /// <summary>Checks <paramref name="length"/> bytes, more than <see cref="MAX_SHORT_TEXT_LENGTH"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWithout(ref byte source, int length, byte excluded)
    {
        // A byte of the result has its high bit set for a character that isn't ASCII and for the excluded one.
        if (Vector256.IsHardwareAccelerated)
        {
            nuint last = (nuint)(length - Vector256<byte>.Count);
            var excluded256 = Vector256.Create(excluded);
            var tail = Vector256.LoadUnsafe(ref source, last);
            var found = tail | Vector256.Equals(tail, excluded256);
            for (nuint i = 0; i < last; i += (nuint)Vector256<byte>.Count)
            {
                var chunk = Vector256.LoadUnsafe(ref source, i);
                found |= chunk | Vector256.Equals(chunk, excluded256);
            }

            return found.ExtractMostSignificantBits() == 0;
        }
        else
        {
            nuint last = (nuint)(length - Vector128<byte>.Count);
            var excluded128 = Vector128.Create(excluded);
            var tail = Vector128.LoadUnsafe(ref source, last);
            var found = tail | Vector128.Equals(tail, excluded128);
            for (nuint i = 0; i < last; i += (nuint)Vector128<byte>.Count)
            {
                var chunk = Vector128.LoadUnsafe(ref source, i);
                found |= chunk | Vector128.Equals(chunk, excluded128);
            }

            return found.ExtractMostSignificantBits() == 0;
        }
    }

    /// <summary>Widens ASCII text of more than <see cref="MAX_SHORT_TEXT_LENGTH"/> bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string WidenLong()
    {
        string text = new('\0', utf8.Length);
        ref byte source = ref MemoryMarshal.GetReference(utf8);
        ref ushort target = ref NewStringData(text);
        if (Vector256.IsHardwareAccelerated)
        {
            nuint last = (nuint)(utf8.Length - Vector256<byte>.Count);
            for (nuint i = 0; i < last; i += (nuint)Vector256<byte>.Count)
                Widen256(ref source, ref target, i);
            Widen256(ref source, ref target, last);
        }
        else
        {
            nuint last = (nuint)(utf8.Length - Vector128<byte>.Count);
            for (nuint i = 0; i < last; i += (nuint)Vector128<byte>.Count)
                Widen128(ref source, ref target, i);
            Widen128(ref source, ref target, last);
        }

        return text;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Widen256(ref byte source, ref ushort target, nuint offset)
    {
        var (low, high) = Vector256.Widen(Vector256.LoadUnsafe(ref source, offset));
        low.StoreUnsafe(ref target, offset);
        high.StoreUnsafe(ref target, offset + (nuint)Vector256<ushort>.Count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Widen128(ref byte source, ref ushort target, nuint offset)
    {
        var (low, high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, offset));
        low.StoreUnsafe(ref target, offset);
        high.StoreUnsafe(ref target, offset + (nuint)Vector128<ushort>.Count);
    }

    /// <summary>
    /// The characters of a string this method's caller has just allocated and not shared, which is the one time
    /// a string may be written to. <c>string.Create</c> does the same but cannot take a span as its state on .NET 8.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref ushort NewStringData(string text)
        => ref Unsafe.As<char, ushort>(ref Unsafe.AsRef(in text.GetPinnableReference()));
}
