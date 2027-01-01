using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Unicode;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    private bool multiByteDecodingFailed;

    /// <summary>
    /// Decodes text with characters of up to three bytes, such as Chinese or accented letters, straight into the new
    /// string. Text with an emoji or an invalid byte goes to <see cref="Encoding.UTF8"/>.
    /// </summary>
    private string DecodeMultiByte(byte[] source, int start, int length)
    {
        var bytes = source.AsSpan(start, length);

        // No start at all means that every byte is invalid; string.Create would not run the decoder for it.
        if (!TryCountCharacters(bytes, out int count) || count == 0)
            return Encoding.UTF8.GetString(bytes);

        multiByteDecodingFailed = false;
        string text = string.Create(count, (reader: this, source, start, length), static (chars, state) =>
        {
            var utf8 = state.source.AsSpan(state.start, state.length);
            state.reader.multiByteDecodingFailed = !(IsMostlyAscii(utf8.Length, chars.Length)
                ? Utf8.ToUtf16(utf8, chars, out int read, out int written, replaceInvalidSequences: false) == OperationStatus.Done
                    && read == utf8.Length && written == chars.Length
                : TryDecodeMultiByte(utf8, chars));
        });
        return multiByteDecodingFailed ? Encoding.UTF8.GetString(bytes) : text;
    }

    /// <summary>Whether the decoder of the framework, which is fastest at long ASCII runs, suits the text better.</summary>
    private static bool IsMostlyAscii(int bytes, int characters) => characters >= 64 && bytes - characters <= bytes / 8;

    /// <summary>
    /// Counts the bytes that start a character. Returns <see langword="false"/> when one starts a character of four bytes.
    /// </summary>
    private static bool TryCountCharacters(ReadOnlySpan<byte> bytes, out int count)
    {
        count = 0;
        var fourByteStartsOfPairs = Vector256<byte>.Zero;
        ref byte first = ref MemoryMarshal.GetReference(bytes);
        int position = 0;
        for (; position <= bytes.Length - 32; position += 32)
        {
            var pair = Vector256.LoadUnsafe(ref first, (nuint)position);
            uint continuations = Vector256.LessThan(pair.AsSByte(), Vector256.Create((sbyte)-64)).ExtractMostSignificantBits();
            count += 32 - BitOperations.PopCount(continuations);
            fourByteStartsOfPairs |= Vector256.GreaterThanOrEqual(pair, Vector256.Create((byte)0xF0));
        }

        bytes = bytes[position..];
        var fourByteStarts = fourByteStartsOfPairs.GetLower() | fourByteStartsOfPairs.GetUpper();
        while (!bytes.IsEmpty)
        {
            // Zeros after the end are not continuation bytes, so they don't change the count.
            int size = Math.Min(bytes.Length, 16);
            var block = size == 16 ? Vector128.Create(bytes) : LoadFewerThan16(bytes);
            uint continuations = Vector128.LessThan(block.AsSByte(), Vector128.Create((sbyte)-64)).ExtractMostSignificantBits();
            count += size - BitOperations.PopCount(continuations);
            fourByteStarts |= Vector128.GreaterThanOrEqual(block, Vector128.Create((byte)0xF0));
            bytes = bytes[size..];
        }

        return fourByteStarts == Vector128<byte>.Zero;
    }

    /// <summary>Loads 1 to 15 bytes, followed by zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadFewerThan16(ReadOnlySpan<byte> bytes)
    {
        int length = bytes.Length;
        ref byte first = ref MemoryMarshal.GetReference(bytes);
        if (length >= 8)
        {
            ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, length - 8));
            return Vector128.Create(Unsafe.ReadUnaligned<ulong>(ref first), length == 8 ? 0 : tail >> ((16 - length) * 8)).AsByte();
        }

        if (length >= 4)
        {
            ulong tail = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref first, length - 4));
            return Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref first) | (tail << ((length - 4) * 8))).AsByte();
        }

        uint few = first | ((uint)Unsafe.Add(ref first, length / 2) << (length / 2 * 8)) | ((uint)Unsafe.Add(ref first, length - 1) << ((length - 1) * 8));
        return Vector128.CreateScalar((ulong)few).AsByte();
    }

    /// <summary>
    /// Fills <paramref name="chars"/> exactly from <paramref name="bytes"/>, or returns <see langword="false"/> at the
    /// first invalid byte.
    /// </summary>
    private static bool TryDecodeMultiByte(ReadOnlySpan<byte> bytes, Span<char> chars)
    {
        while (!bytes.IsEmpty)
        {
            if (chars.IsEmpty)
                return false;

            byte first = bytes[0];
            if (first < 0x80 && bytes.Length >= 16 && chars.Length >= 16)
            {
                // Widens 16 bytes; the next step overwrites what follows the ASCII run.
                var block = Vector128.Create(bytes);
                Vector256.WidenLower(block.ToVector256Unsafe()).CopyTo(MemoryMarshal.Cast<char, ushort>(chars));
                int run = BitOperations.TrailingZeroCount(block.ExtractMostSignificantBits() | 0x10000);
                bytes = bytes[run..];
                chars = chars[run..];
                continue;
            }

            if (first < 0x80 && bytes.Length >= 8 && chars.Length >= 8)
            {
                // Widens 8 bytes; the next step overwrites what follows the ASCII run.
                ulong block = MemoryMarshal.Read<ulong>(bytes);
                Vector128.WidenLower(Vector128.CreateScalarUnsafe(block).AsByte()).CopyTo(MemoryMarshal.Cast<char, ushort>(chars));
                int run = BitOperations.TrailingZeroCount(block & NON_ASCII_BITS) / 8;
                bytes = bytes[run..];
                chars = chars[run..];
                continue;
            }

            if (first >= 0xE0 && bytes.Length >= 16 && chars.Length >= 4 && TryDecodeFourOfThreeBytes(Vector128.Create(bytes), chars))
            {
                bytes = bytes[12..];
                chars = chars[4..];
                continue;
            }

            int size = DecodeCharacter(bytes, out chars[0]);
            if (size == 0)
                return false;

            bytes = bytes[size..];
            chars = chars[1..];
        }

        return chars.IsEmpty;
    }

    /// <summary>Decodes a character of one to three bytes, or returns 0 for anything else, invalid bytes included.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DecodeCharacter(ReadOnlySpan<byte> bytes, out char character)
    {
        uint first = bytes[0];
        character = (char)first;
        if (first < 0x80)
            return 1;

        if (bytes.Length >= 3)
        {
            // 1110aaaa 10bbbbbb 10cccccc
            uint three = (first << 16) | ((uint)bytes[1] << 8) | bytes[2];
            if ((three & 0xF0C0C0) == 0xE08080)
            {
                uint value = ((three >> 4) & 0xF000) | ((three >> 2) & 0x0FC0) | (three & 0x3F);
                character = (char)value;
                return value >= 0x800 && !char.IsSurrogate(character) ? 3 : 0;
            }
        }

        if (bytes.Length >= 2 && first is >= 0xC2 and <= 0xDF && (bytes[1] & 0xC0) == 0x80)
        {
            character = (char)(((first & 0x1F) << 6) | (bytes[1] & 0x3Fu));
            return 2;
        }

        return 0;
    }

    /// <summary>Decodes the first 12 bytes when they are four valid characters of three bytes each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodeFourOfThreeBytes(Vector128<byte> block, Span<char> chars)
    {
        // One character per 32-bit lane: 1110aaaa 10bbbbbb 10cccccc becomes aaaabbbb bbcccccc.
        var lanes = Vector128.Shuffle(block, Vector128.Create(2, 1, 0, 255, 5, 4, 3, 255, 8, 7, 6, 255, 11, 10, 9, 255)).AsUInt32();
        if ((lanes & Vector128.Create(0x00F0C0C0u)) != Vector128.Create(0x00E08080u))
            return false;

        var values = ((lanes >> 4) & Vector128.Create(0xF000u)) | ((lanes >> 2) & Vector128.Create(0x0FC0u)) | (lanes & Vector128.Create(0x003Fu));

        // Below 0x800 is an overlong form; 0xD800 to 0xDFFF are surrogates. UTF-8 allows neither.
        var highBits = values & Vector128.Create(0xF800u);
        if (Vector128.EqualsAny(highBits, Vector128<uint>.Zero) || Vector128.EqualsAny(highBits, Vector128.Create(0xD800u)))
            return false;

        return Vector128.Narrow(values, values).GetLower().TryCopyTo(MemoryMarshal.Cast<char, ushort>(chars));
    }
}
