using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace HeroParser.Internal;

/// <summary>
/// Text with characters of two and three bytes, which covers nearly every language. The framework's decoder is made for
/// long text; most of its time for a field goes into starting it.
/// </summary>
internal readonly ref partial struct Utf8SpanParser
{
    private const int MAX_USUAL_TEXT_LENGTH = 256;
    private const sbyte LAST_CONTINUATION = -65; // 0xBF; every byte that starts a character is above it

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string DecodeNonAscii()
    {
        if (!Vector128.IsHardwareAccelerated || utf8.Length > MAX_USUAL_TEXT_LENGTH)
            return Encoding.UTF8.GetString(utf8);

        // Decoding into the string itself, and not into a buffer first, avoids reading back what was just stored.
        ref byte source = ref MemoryMarshal.GetReference(utf8);
        int count = CountLeadBytes(ref source, utf8.Length);
        if (count == 0)
            return Encoding.UTF8.GetString(utf8);

        string text = new('\0', count);
        return TryDecodeUsual(ref source, utf8.Length, ref NewStringData(text), count) ? text : Encoding.UTF8.GetString(utf8);
    }

    /// <summary>Counts the bytes that start a character, which is the length of valid text without surrogates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountLeadBytes(ref byte source, int length)
    {
        if (length < Vector128<byte>.Count)
        {
            int few = 0;
            for (int i = 0; i < length; i++)
                few += (sbyte)Unsafe.Add(ref source, i) > LAST_CONTINUATION ? 1 : 0;
            return few;
        }

        // The last chunk may overlap the one before it; the shift drops what was counted already.
        int last = length - Vector128<byte>.Count;
        int count = 0;
        int position = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; position <= length - Vector256<byte>.Count; position += Vector256<byte>.Count)
            {
                var chunk = Vector256.LoadUnsafe(ref source, (nuint)position).AsSByte();
                count += BitOperations.PopCount(Vector256.GreaterThan(chunk, Vector256.Create(LAST_CONTINUATION)).ExtractMostSignificantBits());
            }

            if (position == length)
                return count;
        }

        for (; position < last; position += Vector128<byte>.Count)
            count += BitOperations.PopCount(FindLeadBytes(ref source, position));
        return count + BitOperations.PopCount(FindLeadBytes(ref source, last) >> (position - last));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FindLeadBytes(ref byte source, int position)
        => Vector128.GreaterThan(Vector128.LoadUnsafe(ref source, (nuint)position).AsSByte(), Vector128.Create(LAST_CONTINUATION))
            .ExtractMostSignificantBits();

    /// <summary>
    /// Decodes into <paramref name="total"/> characters. Returns <see langword="false"/> for text that holds a longer or an
    /// invalid sequence.
    /// </summary>
    private static bool TryDecodeUsual(ref byte source, int length, ref ushort target, int total)
    {
        int position = 0;
        int count = 0;
        while (position < length)
        {
            // An invalid sequence can leave more to decode than there is room for.
            if (count == total)
                return false;

            uint lead = Unsafe.Add(ref source, position);
            if (lead < 0x80)
            {
                // Store a whole chunk, of which the characters count up to the first one that isn't ASCII.
                int ascii;
                if (Vector256.IsHardwareAccelerated && length - position >= Vector256<byte>.Count && total - count >= Vector256<byte>.Count)
                {
                    var chunk = Vector256.LoadUnsafe(ref source, (nuint)position);
                    var (low, high) = Vector256.Widen(chunk);
                    low.StoreUnsafe(ref target, (nuint)count);
                    high.StoreUnsafe(ref target, (nuint)(count + Vector256<ushort>.Count));
                    uint others = chunk.ExtractMostSignificantBits();
                    ascii = others == 0 ? Vector256<byte>.Count : BitOperations.TrailingZeroCount(others);
                }
                else if (length - position >= Vector128<byte>.Count && total - count >= Vector128<byte>.Count)
                {
                    var chunk = Vector128.LoadUnsafe(ref source, (nuint)position);
                    var (low, high) = Vector128.Widen(chunk);
                    low.StoreUnsafe(ref target, (nuint)count);
                    high.StoreUnsafe(ref target, (nuint)(count + Vector128<ushort>.Count));
                    ascii = BitOperations.TrailingZeroCount(chunk.ExtractMostSignificantBits() | (1u << Vector128<byte>.Count));
                }
                else if (TryWidenRest(ref Unsafe.Add(ref source, position), length - position, ref Unsafe.Add(ref target, count), total - count))
                {
                    return true;
                }
                else
                {
                    Unsafe.Add(ref target, count) = (ushort)lead;
                    ascii = 1;
                }

                position += ascii;
                count += ascii;
                continue;
            }

            int remaining = length - position;
            if (BitConverter.IsLittleEndian && lead >= 0xE0 && remaining >= Vector128<byte>.Count && total - count >= 4 &&
                TryDecodeFourOfThreeBytes(ref Unsafe.Add(ref source, position), ref Unsafe.Add(ref target, count)))
            {
                position += 12;
                count += 4;
                continue;
            }

            uint character;
            if (lead is >= 0xE0 and < 0xF0 && remaining >= 3)
            {
                uint second = Unsafe.Add(ref source, position + 1) ^ 0x80u;
                uint third = Unsafe.Add(ref source, position + 2) ^ 0x80u;
                character = ((lead & 0x0F) << 12) | (second << 6) | third;
                if ((second | third) > 0x3F || character < 0x800 || character is >= 0xD800 and <= 0xDFFF)
                    return false;
                position += 3;
            }
            else if (lead is >= 0xC2 and < 0xE0 && remaining >= 2)
            {
                uint second = Unsafe.Add(ref source, position + 1) ^ 0x80u;
                if (second > 0x3F)
                    return false;
                character = ((lead & 0x1F) << 6) | second;
                position += 2;
            }
            else
            {
                return false;
            }

            Unsafe.Add(ref target, count++) = (ushort)character;
        }

        return count == total;
    }

    /// <summary>Widens the last bytes, fewer than 16, when all of them are ASCII and <paramref name="room"/> is their number.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryWidenRest(ref byte source, int length, ref ushort target, int room)
    {
        if (length != room || length < 4)
            return false;

        // Two reads that may overlap cover every length.
        if (length >= 8)
        {
            nuint last = (nuint)(length - 8);
            ulong head = Unsafe.ReadUnaligned<ulong>(ref source);
            ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, last));
            if (((head | tail) & 0x8080808080808080) != 0)
                return false;

            Vector128.WidenLower(Vector128.CreateScalarUnsafe(head).AsByte()).StoreUnsafe(ref target);
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(tail).AsByte()).StoreUnsafe(ref target, last);
        }
        else
        {
            nuint last = (nuint)(length - 4);
            uint head = Unsafe.ReadUnaligned<uint>(ref source);
            uint tail = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, last));
            if (((head | tail) & 0x80808080) != 0)
                return false;

            WidenFour(head, ref target);
            WidenFour(tail, ref Unsafe.Add(ref target, last));
        }

        return true;
    }

    /// <summary>Decodes four characters of three bytes each, as in Chinese, Japanese and Korean text. Reads 16 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodeFourOfThreeBytes(ref byte source, ref ushort target)
    {
        // Each character becomes one number with its last byte lowest; the index 0x80 gives a zero.
        var bytes = Vector128.Shuffle(
            Vector128.LoadUnsafe(ref source),
            Vector128.Create(2, 1, 0, 0x80, 5, 4, 3, 0x80, 8, 7, 6, 0x80, 11, 10, 9, 0x80)).AsUInt32();
        if ((bytes & Vector128.Create(0x00F0C0C0u)) != Vector128.Create(0x00E08080u))
            return false;

        var characters = (bytes & Vector128.Create(0x3Fu)) |
            (Vector128.ShiftRightLogical(bytes, 2) & Vector128.Create(0xFC0u)) |
            (Vector128.ShiftRightLogical(bytes, 4) & Vector128.Create(0xF000u));

        // Below 0x800 the sequence is too long for its character, and surrogates are not allowed.
        var group = characters & Vector128.Create(0xF800u);
        if ((Vector128.Equals(group, Vector128<uint>.Zero) | Vector128.Equals(group, Vector128.Create(0xD800u))) != Vector128<uint>.Zero)
            return false;

        Vector128.Narrow(characters, characters).GetLower().StoreUnsafe(ref target);
        return true;
    }
}
