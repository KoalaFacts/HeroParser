using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace HeroParser.Internal;

/// <summary>
/// Shortcuts for the plain, short values that make up most fields. Each one either gives exactly the result of
/// the general parser or returns <see langword="false"/> and leaves the value to it.
/// </summary>
internal readonly ref partial struct Utf8SpanParser
{
    private const int MAX_SHORT_INT32_DIGITS = 9;
    private const int MAX_SHORT_TEXT_LENGTH = 32;

    /// <summary>Parses an optional minus sign and one to nine digits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParseShortInt32(out int result)
    {
        result = 0;
        int start = utf8.Length > 0 && utf8[0] == (byte)'-' ? 1 : 0;
        if ((uint)(utf8.Length - start - 1) >= MAX_SHORT_INT32_DIGITS)
            return false;

        int value = 0;
        for (int i = start; i < utf8.Length; i++)
        {
            uint digit = (uint)(utf8[i] - '0');
            if (digit > 9)
                return false;
            value = (value * 10) + (int)digit;
        }

        result = start == 0 ? value : -value;
        return true;
    }

    /// <summary>Decodes the UTF-8 span to a managed string.</summary>
    internal string Decode()
    {
        int length = utf8.Length;
        if (!Vector128.IsHardwareAccelerated || (uint)(length - 1) >= MAX_SHORT_TEXT_LENGTH)
            return Encoding.UTF8.GetString(utf8);

        ref byte source = ref MemoryMarshal.GetReference(utf8);
        if (length >= 16)
        {
            var head = Vector128.LoadUnsafe(ref source);
            var tail = Vector128.LoadUnsafe(ref source, (nuint)(length - 16));
            if ((head | tail).ExtractMostSignificantBits() != 0)
                return Encoding.UTF8.GetString(utf8);

            string text = new('\0', length);
            ref ushort target = ref NewStringData(text);
            var (low, high) = Vector128.Widen(head);
            low.StoreUnsafe(ref target);
            high.StoreUnsafe(ref target, 8);
            (low, high) = Vector128.Widen(tail);
            low.StoreUnsafe(ref target, (nuint)(length - 16));
            high.StoreUnsafe(ref target, (nuint)(length - 8));
            return text;
        }

        if (length >= 8)
        {
            ulong head = Unsafe.ReadUnaligned<ulong>(ref source);
            ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, length - 8));
            if (((head | tail) & 0x8080808080808080) != 0)
                return Encoding.UTF8.GetString(utf8);

            string text = new('\0', length);
            ref ushort target = ref NewStringData(text);
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(head).AsByte()).StoreUnsafe(ref target);
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(tail).AsByte()).StoreUnsafe(ref target, (nuint)(length - 8));
            return text;
        }

        uint nonAscii = 0;
        foreach (byte value in utf8)
            nonAscii |= value;
        if (nonAscii >= 0x80)
            return Encoding.UTF8.GetString(utf8);

        string shortText = new('\0', length);
        ref ushort characters = ref NewStringData(shortText);
        for (int i = 0; i < length; i++)
            Unsafe.Add(ref characters, i) = Unsafe.Add(ref source, i);
        return shortText;
    }

    /// <summary>
    /// The characters of a string this method's caller has just allocated and not shared, which is the one time
    /// a string may be written to. <c>string.Create</c> does the same but cannot take a span as its state on .NET 8.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref ushort NewStringData(string text)
        => ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(text.AsSpan()));
}
