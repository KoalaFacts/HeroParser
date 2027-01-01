using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.JsonLines.Writing.Binders;

/// <content>Writes text the way the default encoder does.</content>
public ref partial struct JsonlLineWriter
{
    // Long text is escaped in parts, so that the space reserved for it stays small.
    private const int ESCAPED_PART = 1024;
    private const int MAX_ESCAPE = 6;
    private const int NEAR = 12;

    /// <summary>Marks for each ASCII character whether the default encoder leaves it unchanged.</summary>
    private static ReadOnlySpan<byte> Unescaped =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 1, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 1, 1, 1, 1, // "  &  '  +
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 1, 0, 1, // <  >
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 1, 1, 1, // \
        0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, // `
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0
    ];

    // A character is escaped when its entries in both tables share a bit. Each bit stands for one or more rows of
    // Unescaped: 1 for row 2, 2 for row 3, 4 for row 5, 8 for row 6, 16 for row 7, and 32 for the rows that are
    // escaped completely, which include everything from 0x80.
    private static Vector128<byte> EscapedByLowDigit
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector128.Create((byte)40, 32, 33, 32, 32, 32, 33, 33, 32, 32, 32, 33, 38, 32, 34, 48);
    }

    private static Vector128<byte> EscapedByHighDigit
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector128.Create((byte)32, 32, 1, 2, 0, 4, 8, 16, 32, 32, 32, 32, 32, 32, 32, 32);
    }

    /// <summary>Writes the rest of a string, of which the first characters are already in place.</summary>
    /// <param name="text">The whole string.</param>
    /// <param name="index">How many characters are in place after the quotation mark.</param>
    private void WriteEscapedString(string text, int index)
    {
        free[written] = (byte)'"';
        written += index + 1;
        while (index < text.Length)
        {
            int end = Math.Min(text.Length, index + ESCAPED_PART);
            // The second half of a surrogate pair can lie after the end.
            Reserve(((end - index + 1) * MAX_ESCAPE) + 1);
            Span<byte> target = free[written..];
            int count = 0;
            while (index < end)
            {
                // Vectors only pay off when the next escape is not close.
                int near = Math.Min(end, index + NEAR);
                while (index < near)
                {
                    char c = text[index];
                    if (!IsEscaped(c))
                    {
                        target[count++] = (byte)c;
                        index++;
                        continue;
                    }
                    count += WriteEscape(text, ref index, target[count..]);
                    near = Math.Min(end, index + NEAR);
                }
                if (index < end)
                {
                    int copied = CopyUnescaped(text.AsSpan(index, end - index), target[count..]);
                    index += copied;
                    count += copied;
                }
            }
            written += count;
        }
        WriteToken("\""u8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsEscaped(char c) => c >= 128 || Unescaped[c] == 0;

    /// <summary>Escapes one character, or both halves of a surrogate pair.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteEscape(string text, ref int index, Span<byte> target)
    {
        char c = text[index++];
        if (char.IsSurrogate(c))
        {
            if (char.IsHighSurrogate(c) && index < text.Length && char.IsLowSurrogate(text[index]))
            {
                WriteHexEscape(c, target);
                WriteHexEscape(text[index++], target[MAX_ESCAPE..]);
                return 2 * MAX_ESCAPE;
            }
            c = '\uFFFD';
        }

        byte letter = c switch
        {
            '\n' => (byte)'n',
            '\r' => (byte)'r',
            '\t' => (byte)'t',
            '\\' => (byte)'\\',
            '\b' => (byte)'b',
            '\f' => (byte)'f',
            _ => 0
        };
        if (letter == 0)
        {
            WriteHexEscape(c, target);
            return MAX_ESCAPE;
        }
        target[1] = letter;
        target[0] = (byte)'\\';
        return 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHexEscape(char c, Span<byte> target)
    {
        // One digit per byte, the last one in the lowest byte.
        uint digits = c;
        digits = (digits | (digits << 8)) & 0x00FF00FF;
        digits = (digits | (digits << 4)) & 0x0F0F0F0F;
        // Adding 6 carries into the upper half of a byte only for the digits A to F, which start 7 after '9'.
        uint letters = ((digits + 0x06060606) >> 4) & 0x01010101;
        digits += 0x30303030 + (letters * 7);
        BinaryPrimitives.WriteUInt32BigEndian(target[2..], digits);
        target[1] = (byte)'u';
        target[0] = (byte)'\\';
    }

    /// <summary>
    /// Copies text up to the first character that the default encoder escapes, and returns how many characters that is.
    /// May overwrite more of the target, but no more than the length of the text.
    /// </summary>
    private static int CopyUnescaped(ReadOnlySpan<char> text, Span<byte> target)
    {
        target = target[..text.Length];
        if (text.Length < Vector128<ushort>.Count || !Vector128.IsHardwareAccelerated)
        {
            int i = 0;
            while (i < text.Length && i < target.Length && !IsEscaped(text[i]))
            {
                target[i] = (byte)text[i];
                i++;
            }
            return i;
        }

        ref ushort source = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(text));
        ref byte destination = ref MemoryMarshal.GetReference(target);
        if (text.Length < Vector128<byte>.Count)
            return CopyShort(ref source, ref destination, text.Length);

        if (Avx2.IsSupported && text.Length >= Vector256<byte>.Count)
        {
            int lastWide = text.Length - Vector256<byte>.Count;
            for (int i = 0; ; i += Vector256<byte>.Count)
            {
                // The last step overlaps the one before it, so no remainder is left over.
                i = Math.Min(i, lastWide);
                Vector256<byte> bytes = Avx2.Permute4x64(
                    Avx2.PackUnsignedSaturate(
                        Vector256.LoadUnsafe(ref source, (nuint)i).AsInt16(),
                        Vector256.LoadUnsafe(ref source, (nuint)(i + Vector256<ushort>.Count)).AsInt16()).AsUInt64(),
                    0b11_01_10_00).AsByte();
                bytes.StoreUnsafe(ref destination, (nuint)i);
                Vector256<byte> escaped =
                    Avx2.Shuffle(Vector256.Create(EscapedByLowDigit, EscapedByLowDigit), bytes & Vector256.Create((byte)15))
                    & Avx2.Shuffle(
                        Vector256.Create(EscapedByHighDigit, EscapedByHighDigit),
                        Vector256.ShiftRightLogical(bytes.AsUInt16(), 4).AsByte() & Vector256.Create((byte)15));
                if (escaped != Vector256<byte>.Zero)
                    return i + BitOperations.TrailingZeroCount(~Vector256.Equals(escaped, Vector256<byte>.Zero).ExtractMostSignificantBits());
                if (i == lastWide)
                    return text.Length;
            }
        }

        int last = text.Length - Vector128<byte>.Count;
        for (int i = 0; ; i += Vector128<byte>.Count)
        {
            i = Math.Min(i, last);
            Vector128<byte> bytes = Narrow(
                Vector128.LoadUnsafe(ref source, (nuint)i),
                Vector128.LoadUnsafe(ref source, (nuint)(i + Vector128<ushort>.Count)));
            bytes.StoreUnsafe(ref destination, (nuint)i);
            Vector128<byte> escaped = FindEscaped(bytes);
            if (escaped != Vector128<byte>.Zero)
                return i + IndexOfFirst(escaped);
            if (i == last)
                return text.Length;
        }
    }

    /// <summary>Copies 8 to 15 characters. Both halves of the vector can hold the same characters.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CopyShort(ref ushort source, ref byte destination, int length)
    {
        int second = length - Vector128<ushort>.Count;
        Vector128<byte> bytes = Narrow(Vector128.LoadUnsafe(ref source), Vector128.LoadUnsafe(ref source, (nuint)second));
        bytes.GetLower().StoreUnsafe(ref destination);
        bytes.GetUpper().StoreUnsafe(ref destination, (nuint)second);
        Vector128<byte> escaped = FindEscaped(bytes);
        if (escaped == Vector128<byte>.Zero)
            return length;
        int index = IndexOfFirst(escaped);
        return index < Vector128<ushort>.Count ? index : index - Vector128<ushort>.Count + second;
    }

    /// <summary>Keeps ASCII characters. All others turn into bytes that are escaped too.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Narrow(Vector128<ushort> lower, Vector128<ushort> upper)
    {
        // On x86 the instruction takes signed numbers, so characters from 0x8000 turn into 0.
        if (Sse2.IsSupported)
            return Sse2.PackUnsignedSaturate(lower.AsInt16(), upper.AsInt16());
        if (AdvSimd.IsSupported)
            return AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(lower), upper);
        var max = Vector128.Create((ushort)255);
        return Vector128.Narrow(Vector128.Min(lower, max), Vector128.Min(upper, max));
    }

    /// <summary>Gets a byte other than zero for each character that is escaped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> FindEscaped(Vector128<byte> bytes)
        => LookUp(EscapedByLowDigit, bytes & Vector128.Create((byte)15))
            & LookUp(EscapedByHighDigit, Vector128.ShiftRightLogical(bytes.AsUInt16(), 4).AsByte() & Vector128.Create((byte)15));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LookUp(Vector128<byte> table, Vector128<byte> indexes)
    {
        if (Ssse3.IsSupported)
            return Ssse3.Shuffle(table, indexes);
        return AdvSimd.Arm64.IsSupported
            ? AdvSimd.Arm64.VectorTableLookup(table, indexes)
            : Vector128.Shuffle(table, indexes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IndexOfFirst(Vector128<byte> escaped)
        => BitOperations.TrailingZeroCount(~Vector128.Equals(escaped, Vector128<byte>.Zero).ExtractMostSignificantBits());
}
