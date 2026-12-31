using System.Buffers.Binary;
using System.Diagnostics;

namespace HeroParser.Excels.Xlsx;

internal sealed partial class XlsxDeflater
{
    // How a block is encoded: its size in each form, the code length header, and the bits themselves.
    private int CountExtraBits()
    {
        int total = 0;
        for (int i = 0; i < LengthExtraBits.Length; i++)
            total += literalCounts[257 + i] * LengthExtraBits[i];
        for (int i = 0; i < DISTANCE_CODES; i++)
            total += distanceCounts[i] * DistanceExtraBits[i];
        return total;
    }

    // Run-length encodes both code length tables (RFC 1951, 3.2.7) and builds the code that carries them.
    private int CollectCodeLengths(out int literalCodeCount, out int distanceCodeCount, out int codeLengthCount, out int headerBits)
    {
        literalCodeCount = LITERAL_CODES;
        while (literalCodeCount > 257 && literals.Lengths[literalCodeCount - 1] == 0)
            literalCodeCount--;
        distanceCodeCount = DISTANCE_CODES;
        while (distanceCodeCount > 1 && distances.Lengths[distanceCodeCount - 1] == 0)
            distanceCodeCount--;

        Span<byte> all = stackalloc byte[LITERAL_CODES + DISTANCE_CODES];
        literals.Lengths.AsSpan(0, literalCodeCount).CopyTo(all);
        distances.Lengths.AsSpan(0, distanceCodeCount).CopyTo(all[literalCodeCount..]);
        all = all[..(literalCodeCount + distanceCodeCount)];

        Span<int> counts = stackalloc int[19];
        counts.Clear();
        int symbols = 0;
        headerBits = 3 + 5 + 5 + 4;
        for (int i = 0; i < all.Length;)
        {
            byte value = all[i];
            int run = 1;
            while (i + run < all.Length && all[i + run] == value)
                run++;

            byte symbol = value;
            int repeat = 0;
            int length = 1;
            if (value == 0 && run >= 3)
            {
                length = Math.Min(run, 138);
                symbol = length <= 10 ? (byte)17 : (byte)18;
                repeat = length - (length <= 10 ? 3 : 11);
                headerBits += length <= 10 ? 3 : 7;
            }
            else if (value != 0 && i > 0 && all[i - 1] == value && run >= 3)
            {
                length = Math.Min(run, 6);
                symbol = 16;
                repeat = length - 3;
                headerBits += 2;
            }

            codeLengthSymbols[symbols] = symbol;
            codeLengthRepeats[symbols++] = (byte)repeat;
            counts[symbol]++;
            i += length;
        }

        codeLengths.Build(counts, 7);
        codeLengthCount = 19;
        while (codeLengthCount > 4 && codeLengths.Lengths[CodeLengthOrder[codeLengthCount - 1]] == 0)
            codeLengthCount--;
        headerBits += codeLengthCount * 3 + (int)codeLengths.Cost(counts);
        return symbols;
    }

    private void WriteDynamicHeader(int symbolCount, int literalCodeCount, int distanceCodeCount, int codeLengthCount, Span<byte> output, ref int written)
    {
        WriteBits(output, ref written, (uint)(literalCodeCount - 257), 5);
        WriteBits(output, ref written, (uint)(distanceCodeCount - 1), 5);
        WriteBits(output, ref written, (uint)(codeLengthCount - 4), 4);
        for (int i = 0; i < codeLengthCount; i++)
            WriteBits(output, ref written, codeLengths.Lengths[CodeLengthOrder[i]], 3);

        for (int i = 0; i < symbolCount; i++)
        {
            int symbol = codeLengthSymbols[i];
            WriteBits(output, ref written, codeLengths.Codes[symbol], codeLengths.Lengths[symbol]);
            if (symbol >= 16)
                WriteBits(output, ref written, codeLengthRepeats[i], symbol == 16 ? 2 : symbol == 17 ? 3 : 7);
        }
    }

    private void WriteStored(ReadOnlySpan<byte> input, bool final, Span<byte> output, ref int written)
    {
        WriteBits(output, ref written, final ? 1u : 0u, 3);
        for (; bitCount > 0; bitCount -= 8, bits >>= 8)
            output[written++] = (byte)bits;
        bits = 0;
        bitCount = 0;

        BinaryPrimitives.WriteUInt16LittleEndian(output[written..], (ushort)input.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(output[(written + 2)..], (ushort)~input.Length);
        input.CopyTo(output[(written + 4)..]);
        written += 4 + input.Length;
    }

    private void WriteTokens(int tokenCount, XlsxHuffmanCode literalCode, XlsxHuffmanCode distanceCode, Span<byte> output, ref int written)
    {
        ulong pending = bits;
        int pendingCount = bitCount;
        int position = written;
        var literalEntries = literalCode.Entries;
        var distanceEntries = distanceCode.Entries;

        uint[] lengths = lengthEntries;
        for (int length = MIN_MATCH; length < lengths.Length; length++)
        {
            int code = lengthCode[length];
            uint entry = literalEntries[257 + code];
            int codeBits = (byte)entry;
            lengths[length] = (entry >> 8 | (uint)(length - lengthBase[code]) << codeBits) << 8 | (uint)(codeBits + LengthExtraBits[code]);
        }

        foreach (uint token in tokens.AsSpan(0, tokenCount))
        {
            // At most 7 bits are pending here and a token adds at most 48 (15 + 5 + 15 + 13).
            if ((int)token >= 0)
            {
                uint entry = literalEntries[(int)token];
                pending |= (ulong)(entry >> 8) << pendingCount;
                pendingCount += (byte)entry;
            }
            else
            {
                uint entry = lengths[(int)(token >> 16) & 0x7FFF];
                pending |= (ulong)(entry >> 8) << pendingCount;
                pendingCount += (byte)entry;

                int distance = (int)(token & 0xFFFF) + 1;
                int code = DistanceCode(distance);
                entry = distanceEntries[code];
                pending |= (ulong)(entry >> 8) << pendingCount;
                pendingCount += (byte)entry;
                pending |= (ulong)(uint)(distance - distanceBase[code]) << pendingCount;
                pendingCount += DistanceExtraBits[code];
            }

            BinaryPrimitives.WriteUInt64LittleEndian(output[position..], pending);
            int whole = pendingCount >> 3;
            position += whole;
            pending >>= whole << 3;
            pendingCount &= 7;
        }

        bits = pending;
        bitCount = pendingCount;
        written = position;
        WriteBits(output, ref written, literalCode.Codes[END_OF_BLOCK], literalCode.Lengths[END_OF_BLOCK]);
    }

    private void WriteBits(Span<byte> output, ref int written, uint value, int count)
    {
        Debug.Assert(bitCount < 8 && count <= 16);
        bits |= (ulong)value << bitCount;
        bitCount += count;
        for (; bitCount >= 8; bitCount -= 8, bits >>= 8)
            output[written++] = (byte)bits;
    }
}
