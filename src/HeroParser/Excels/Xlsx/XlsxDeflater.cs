using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// DEFLATE (RFC 1951) compressor for the XML parts of an .xlsx package.
/// </summary>
/// <remarks>
/// Worksheet XML repeats the same tags in every cell, so one lookup by eight bytes and one by four find nearly
/// every useful match. The writer also knows where a row repeats the one before it and passes that on as hints, which
/// saves most lookups. That makes it much faster than a general compressor on this input, at a similar size.
/// The caller owns the input buffer and keeps the last <see cref="WINDOW_SIZE"/> bytes in front of new input.
/// </remarks>
internal sealed partial class XlsxDeflater : IDisposable
{
    /// <summary>How far back a match may reach.</summary>
    internal const int WINDOW_SIZE = 32768;

    /// <summary>Readable bytes the caller must keep after the end of the input.</summary>
    internal const int INPUT_SLACK = 32;

    /// <summary>
    /// Largest input of one <see cref="Compress"/> call. A stored block holds no more, and storing bounds the output.
    /// </summary>
    internal const int MAX_BLOCK_SIZE = 65535;

    private const int MIN_MATCH = 4;
    private const int MAX_MATCH = 258;
    private const int HASH_BITS = 14;
    // After 2^n places without a match, the search looks at every second place, and so on.
    private const int SKIP_SHIFT = 3;
    // Text up to this long between two hinted matches is mostly a number, where searching finds nothing useful.
    private const int MAX_UNSEARCHED_LENGTH = 16;
    // Beyond this, a match of the minimum length takes about as many bits as its bytes.
    private const int MAX_SHORT_MATCH_DISTANCE = 4096;
    private const int END_OF_BLOCK = 256;
    private const int LITERAL_CODES = 286;
    private const int DISTANCE_CODES = 30;
    private const int MAX_CODE_LENGTH = 15;

    // Arrays, because a constant span of a type wider than a byte can allocate at each use on .NET 8.
    private static readonly ushort[] lengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    private static readonly ushort[] distanceBase = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];
    private static readonly byte[] lengthCode = new byte[MAX_MATCH + 1];
    private static readonly byte[] distanceCodeLow = new byte[256];
    private static readonly byte[] distanceCodeHigh = new byte[256];
    private static readonly XlsxHuffmanCode fixedLiterals = XlsxHuffmanCode.CreateFixedLiterals();
    private static readonly XlsxHuffmanCode fixedDistances = XlsxHuffmanCode.CreateFixedDistances();

    private static ReadOnlySpan<byte> LengthExtraBits => [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
    private static ReadOnlySpan<byte> DistanceExtraBits => [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
    private static ReadOnlySpan<byte> CodeLengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    // Absolute position + 1 of the last occurrence per hash. Positions keep growing across parts, so entries of an
    // earlier part are out of reach and the tables need no clearing.
    private uint[] longTable = ArrayPool<uint>.Shared.Rent(1 << HASH_BITS);
    private uint[] shortTable = ArrayPool<uint>.Shared.Rent(1 << HASH_BITS);
    // A literal is its byte value; a match is length << 16 | distance, with bit 31 set.
    private uint[] tokens = ArrayPool<uint>.Shared.Rent(MAX_BLOCK_SIZE);
    // Code and extra bits of each match length in the current block, as value << 8 | bit count.
    private readonly uint[] lengthEntries = new uint[MAX_MATCH + 1];
    private readonly int[] literalCounts = new int[LITERAL_CODES];
    private readonly int[] distanceCounts = new int[DISTANCE_CODES];
    private readonly XlsxHuffmanCode literals = new(LITERAL_CODES);
    private readonly XlsxHuffmanCode distances = new(DISTANCE_CODES);
    private readonly XlsxHuffmanCode codeLengths = new(19);
    private readonly byte[] codeLengthSymbols = new byte[LITERAL_CODES + DISTANCE_CODES];
    private readonly byte[] codeLengthRepeats = new byte[LITERAL_CODES + DISTANCE_CODES];

    private uint partStart = WINDOW_SIZE + 1;
    private uint consumed;
    private ulong bits;
    private int bitCount;

    public XlsxDeflater()
    {
        RestartPositions();
    }

    static XlsxDeflater()
    {
        for (int code = 0; code < lengthBase.Length; code++)
        {
            int count = code == lengthBase.Length - 1 ? 1 : 1 << LengthExtraBits[code];
            for (int i = 0; i < count && lengthBase[code] + i <= MAX_MATCH; i++)
                lengthCode[lengthBase[code] + i] = (byte)code;
        }

        for (int code = 0; code < distanceBase.Length; code++)
        {
            for (int i = 0; i < 1 << DistanceExtraBits[code]; i++)
            {
                int distance = distanceBase[code] + i - 1;
                if (distance < 256)
                    distanceCodeLow[distance] = (byte)code;
                else
                    distanceCodeHigh[distance >> 7] = (byte)code;
            }
        }
    }

    /// <summary>Largest output of one <see cref="Compress"/> call for the given input length.</summary>
    internal static int MaxOutputSize(int inputLength) => inputLength + 64;

    /// <summary>Returns the pooled buffers. The instance cannot be used afterwards.</summary>
    public void Dispose()
    {
        if (tokens.Length == 0)
            return;

        ArrayPool<uint>.Shared.Return(longTable);
        ArrayPool<uint>.Shared.Return(shortTable);
        ArrayPool<uint>.Shared.Return(tokens);
        longTable = shortTable = tokens = [];
    }

    /// <summary>Starts a new, independent stream.</summary>
    public void Reset()
    {
        // Leaves every earlier position further back than the window reaches.
        partStart += consumed + WINDOW_SIZE;
        consumed = 0;
        bits = 0;
        bitCount = 0;
        if (partStart > int.MaxValue)
            RestartPositions();
    }

    /// <summary>
    /// Compresses <c>buffer[start..end]</c> as one block. Bytes before <paramref name="start"/> are the input that
    /// preceded it, at most <see cref="WINDOW_SIZE"/> of which are used.
    /// </summary>
    /// <param name="buffer">The input, preceded by its window and followed by <see cref="INPUT_SLACK"/> bytes.</param>
    /// <param name="start">Where the new input starts.</param>
    /// <param name="end">Where the new input ends.</param>
    /// <param name="final">Whether this is the last block of the stream.</param>
    /// <param name="output">At least <see cref="MaxOutputSize"/> bytes.</param>
    /// <param name="hints">Likely matches in input order, from <see cref="CreateHint"/>. A wrong one costs only size.</param>
    /// <returns>The number of bytes written to <paramref name="output"/>.</returns>
    public int Compress(byte[] buffer, int start, int end, bool final, Span<byte> output, ReadOnlySpan<uint> hints = default)
    {
        ObjectDisposedException.ThrowIf(tokens.Length == 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(end - start, MAX_BLOCK_SIZE);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(end, buffer.Length - INPUT_SLACK);
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, MaxOutputSize(end - start));

        if (partStart + consumed > int.MaxValue)
            RestartPositions();

        int tokenCount = FindTokens(buffer, start, end, hints);
        consumed += (uint)(end - start);

        literalCounts[END_OF_BLOCK] = 1;
        literals.Build(literalCounts, MAX_CODE_LENGTH);
        distances.Build(distanceCounts, MAX_CODE_LENGTH);

        int extraBits = CountExtraBits();
        int symbolCount = CollectCodeLengths(out int literalCodeCount, out int distanceCodeCount, out int codeLengthCount, out int headerBits);
        long dynamicSize = headerBits + extraBits + literals.Cost(literalCounts) + distances.Cost(distanceCounts);
        long fixedSize = extraBits + fixedLiterals.Cost(literalCounts) + fixedDistances.Cost(distanceCounts);
        long storedSize = ((long)(end - start) + 4) * 8 + 7;

        int written = 0;
        if (storedSize <= Math.Min(dynamicSize, fixedSize))
        {
            WriteStored(buffer.AsSpan(start, end - start), final, output, ref written);
        }
        else if (fixedSize <= dynamicSize)
        {
            WriteBits(output, ref written, final ? 0b011u : 0b010u, 3);
            WriteTokens(tokenCount, fixedLiterals, fixedDistances, output, ref written);
        }
        else
        {
            WriteBits(output, ref written, final ? 0b101u : 0b100u, 3);
            WriteDynamicHeader(symbolCount, literalCodeCount, distanceCodeCount, codeLengthCount, output, ref written);
            WriteTokens(tokenCount, literals, distances, output, ref written);
        }

        if (final)
        {
            for (; bitCount > 0; bitCount -= 8, bits >>= 8)
                output[written++] = (byte)bits;
            bits = 0;
            bitCount = 0;
        }

        return written;
    }

    private void RestartPositions()
    {
        longTable.AsSpan(0, 1 << HASH_BITS).Clear();
        shortTable.AsSpan(0, 1 << HASH_BITS).Clear();
        partStart = WINDOW_SIZE + 1;
        // The window restarts with this block, so nothing before it can be matched.
        consumed = 0;
    }

    /// <summary>
    /// States that the input at <paramref name="offset"/> from the start of a block probably repeats what came
    /// <paramref name="distance"/> bytes earlier, 1 to <see cref="WINDOW_SIZE"/>.
    /// </summary>
    internal static uint CreateHint(int offset, int distance) => (uint)offset << 16 | (uint)(distance - 1);

    private int FindTokens(byte[] buffer, int start, int end, ReadOnlySpan<uint> hints)
    {
        Array.Clear(literalCounts);
        Array.Clear(distanceCounts);

        ref byte input = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint token = ref MemoryMarshal.GetArrayDataReference(tokens);
        ref int literalCount = ref MemoryMarshal.GetArrayDataReference(literalCounts);
        int count = 0;
        int position = start;
        foreach (uint hint in hints)
        {
            int hinted = start + (int)(hint >> 16);
            int distance = (int)(hint & 0xFFFF) + 1;
            // Hints inside the previous match are used up. The others are compared, so none is trusted.
            if (hinted < position || hinted > end - MIN_MATCH || distance > Math.Min(hinted, WINDOW_SIZE))
                continue;
            int length = MatchLength(ref input, hinted, hinted - distance, Math.Min(MAX_MATCH, end - hinted));
            if (length < MIN_MATCH)
                continue;

            if (hinted - position > MAX_UNSEARCHED_LENGTH)
            {
                count = FindMatches(buffer, start, position, hinted, count);
            }
            else
            {
                for (; position < hinted; position++)
                {
                    byte literal = Unsafe.Add(ref input, position);
                    Unsafe.Add(ref token, count++) = literal;
                    Unsafe.Add(ref literalCount, literal)++;
                }
            }

            Unsafe.Add(ref token, count++) = 0x8000_0000u | (uint)length << 16 | (uint)(distance - 1);
            Unsafe.Add(ref literalCount, 257 + lengthCode[length])++;
            distanceCounts[DistanceCode(distance)]++;
            position = hinted + length;
        }

        return FindMatches(buffer, start, position, end, count);
    }

    // Searches buffer[position..end], a piece of the block that starts at blockStart, and returns the new token count.
    private int FindMatches(byte[] buffer, int blockStart, int position, int end, int count)
    {
        // Table entries hold bias + index. Every candidate is checked to lie in the window and at or after the
        // start of the buffer before it is read, and reads past `end` stay within INPUT_SLACK.
        uint bias = partStart + consumed - (uint)blockStart;
        ref byte input = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint longs = ref MemoryMarshal.GetArrayDataReference(longTable);
        ref uint shorts = ref MemoryMarshal.GetArrayDataReference(shortTable);
        ref uint token = ref MemoryMarshal.GetArrayDataReference(tokens);
        ref int literalCount = ref MemoryMarshal.GetArrayDataReference(literalCounts);

        int lastMatchStart = end - MIN_MATCH;
        int misses = 0;
        while (position <= lastMatchStart)
        {
            ulong current = Read64(ref input, position);
            ref uint longSlot = ref Unsafe.Add(ref longs, HashLong(current));
            ref uint shortSlot = ref Unsafe.Add(ref shorts, HashShort(current));
            uint absolute = bias + (uint)position;
            uint longCandidate = longSlot;
            uint shortCandidate = shortSlot;
            longSlot = absolute;
            shortSlot = absolute;

            uint maxDistance = (uint)Math.Min(position, WINDOW_SIZE);
            int limit = Math.Min(MAX_MATCH, end - position);
            int length = 0;
            uint distance = absolute - longCandidate;
            if (distance - 1 < maxDistance)
                length = MatchLength(ref input, position, position - (int)distance, limit);
            if (length < 8)
            {
                uint shortDistance = absolute - shortCandidate;
                if (shortDistance - 1 < maxDistance)
                {
                    int shortLength = MatchLength(ref input, position, position - (int)shortDistance, limit);
                    if (shortLength > length)
                    {
                        length = shortLength;
                        distance = shortDistance;
                    }
                }
            }

            if (length < MIN_MATCH || (length == MIN_MATCH && distance > MAX_SHORT_MATCH_DISTANCE))
            {
                // Where nothing has repeated for a while, look at fewer places.
                int step = Math.Min(1 + (misses++ >> SKIP_SHIFT), end - position);
                do
                {
                    byte literal = Unsafe.Add(ref input, position++);
                    Unsafe.Add(ref token, count++) = literal;
                    Unsafe.Add(ref literalCount, literal)++;
                }
                while (--step > 0);
                continue;
            }

            misses = 0;

            Unsafe.Add(ref token, count++) = 0x8000_0000u | (uint)length << 16 | (distance - 1);
            Unsafe.Add(ref literalCount, 257 + lengthCode[length])++;
            distanceCounts[DistanceCode((int)distance)]++;

            // Index the second byte and the last few of the match: later matches often start just before its end.
            int next = position + length;
            if (next <= lastMatchStart)
            {
                ulong inside = Read64(ref input, position + 1);
                Unsafe.Add(ref longs, HashLong(inside)) = absolute + 1;
                Unsafe.Add(ref shorts, HashShort(inside)) = absolute + 1;
                inside = Read64(ref input, next - 2);
                Unsafe.Add(ref longs, HashLong(inside)) = bias + (uint)next - 2;
                Unsafe.Add(ref shorts, HashShort(inside)) = bias + (uint)next - 2;
            }

            position = next;
        }

        for (; position < end; position++)
        {
            byte literal = buffer[position];
            Unsafe.Add(ref token, count++) = literal;
            Unsafe.Add(ref literalCount, literal)++;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read64(ref byte input, int index)
    {
        ulong value = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref input, index));
        return BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashLong(ulong value) => (int)((value * 0x9E3779B185EBCA87UL) >> (64 - HASH_BITS));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashShort(ulong value) => (int)(((uint)value * 2654435761u) >> (32 - HASH_BITS));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchLength(ref byte input, int position, int candidate, int limit)
    {
        int length = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; length < limit; length += Vector256<byte>.Count)
            {
                uint equal = Vector256.Equals(
                    Vector256.LoadUnsafe(ref input, (nuint)(position + length)),
                    Vector256.LoadUnsafe(ref input, (nuint)(candidate + length))).ExtractMostSignificantBits();
                if (equal != uint.MaxValue)
                    return Math.Min(limit, length + BitOperations.TrailingZeroCount(~equal));
            }

            return limit;
        }

        while (length < limit)
        {
            ulong difference = Read64(ref input, position + length) ^ Read64(ref input, candidate + length);
            if (difference != 0)
                return Math.Min(limit, length + (BitOperations.TrailingZeroCount(difference) >> 3));
            length += 8;
        }

        return limit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DistanceCode(int distance)
        => distance <= 256 ? distanceCodeLow[distance - 1] : distanceCodeHigh[(distance - 1) >> 7];
}
