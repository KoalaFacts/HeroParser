using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    private const ulong NON_ASCII_BITS = 0x8080808080808080;

    // Longer text is rare in a table, and the methods of the framework catch up with the loop below.
    private const int MAX_DIRECT_LENGTH = 1024;

    /// <summary>
    /// Decodes UTF-8 bytes to the same string as <see cref="Encoding.UTF8"/>. ASCII values up to
    /// <see cref="MAX_DIRECT_LENGTH"/> bytes, the usual content of a table cell, are widened directly. Loads that
    /// overlap cover lengths that don't fill a vector.
    /// </summary>
    private string DecodeUtf8(byte[] source, int start, int length)
    {
        var bytes = source.AsSpan(start, length);
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian)
            return Encoding.UTF8.GetString(bytes);
        if (length > MAX_DIRECT_LENGTH)
            return Ascii.IsValid(bytes) ? Encoding.Latin1.GetString(bytes) : DecodeMultiByte(source, start, length);
        if (length < 4)
            return DecodeMultiByte(source, start, length);

        ref byte first = ref MemoryMarshal.GetReference(bytes);
        if (length > 32)
        {
            return IsAscii33OrMore(ref first, length)
                ? string.Create(length, (source, start), static (chars, ascii) =>
                    Widen33OrMore(chars, ref MemoryMarshal.GetReference(ascii.source.AsSpan(ascii.start, chars.Length))))
                : DecodeMultiByte(source, start, length);
        }

        if (length >= 16)
        {
            var head = Vector128.LoadUnsafe(ref first);
            var tail = Vector128.LoadUnsafe(ref first, (nuint)(length - 16));
            return (head | tail).ExtractMostSignificantBits() == 0
                ? string.Create(length, (head, tail), static (chars, ascii) => Widen16To32(chars, ascii.head, ascii.tail))
                : DecodeMultiByte(source, start, length);
        }

        if (length >= 8)
        {
            ulong head = Unsafe.ReadUnaligned<ulong>(ref first);
            ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, length - 8));
            return ((head | tail) & NON_ASCII_BITS) == 0
                ? string.Create(length, (head, tail), static (chars, ascii) => Widen8To15(chars, ascii.head, ascii.tail))
                : DecodeMultiByte(source, start, length);
        }

        ulong headAndTail = Unsafe.ReadUnaligned<uint>(ref first)
            | ((ulong)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref first, length - 4)) << 32);
        return (headAndTail & NON_ASCII_BITS) == 0
            ? string.Create(length, headAndTail, static (chars, ascii) => Widen4To7(chars, ascii))
            : DecodeMultiByte(source, start, length);
    }

    private static bool IsAscii33OrMore(ref byte source, int length)
    {
        nuint i = 0;
        for (; i + 128 <= (nuint)length; i += 128)
        {
            var block = Vector256.LoadUnsafe(ref source, i) | Vector256.LoadUnsafe(ref source, i + 32)
                | Vector256.LoadUnsafe(ref source, i + 64) | Vector256.LoadUnsafe(ref source, i + 96);
            if (block.ExtractMostSignificantBits() != 0)
                return false;
        }

        nuint last = (nuint)(length - 32);
        var rest = Vector256.LoadUnsafe(ref source, last);
        for (; i < last; i += 32)
            rest |= Vector256.LoadUnsafe(ref source, i);
        return rest.ExtractMostSignificantBits() == 0;
    }

    private static void Widen33OrMore(Span<char> chars, ref byte source)
    {
        ref ushort target = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(chars));
        nuint last = (nuint)(chars.Length - 32);
        for (nuint i = 0; i < last; i += 32)
            Widen32(ref source, ref target, i);
        Widen32(ref source, ref target, last);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Widen32(ref byte source, ref ushort target, nuint offset)
    {
        var (lower, upper) = Vector256.Widen(Vector256.LoadUnsafe(ref source, offset));
        lower.StoreUnsafe(ref target, offset);
        upper.StoreUnsafe(ref target, offset + 16);
    }

    private static void Widen16To32(Span<char> chars, Vector128<byte> head, Vector128<byte> tail)
    {
        ref ushort target = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(chars));
        nuint tailStart = (nuint)(chars.Length - 16);
        Vector128.WidenLower(head).StoreUnsafe(ref target);
        Vector128.WidenUpper(head).StoreUnsafe(ref target, 8);
        Vector128.WidenLower(tail).StoreUnsafe(ref target, tailStart);
        Vector128.WidenUpper(tail).StoreUnsafe(ref target, tailStart + 8);
    }

    private static void Widen8To15(Span<char> chars, ulong head, ulong tail)
    {
        ref ushort target = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(chars));
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(head).AsByte()).StoreUnsafe(ref target);
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(tail).AsByte()).StoreUnsafe(ref target, (nuint)(chars.Length - 8));
    }

    private static void Widen4To7(Span<char> chars, ulong headAndTail)
    {
        ref byte target = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(chars));
        var wide = Vector128.WidenLower(Vector128.CreateScalarUnsafe(headAndTail).AsByte()).AsUInt64();
        Unsafe.WriteUnaligned(ref target, wide.ToScalar());
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, (chars.Length - 4) * sizeof(char)), wide.GetElement(1));
    }
}
