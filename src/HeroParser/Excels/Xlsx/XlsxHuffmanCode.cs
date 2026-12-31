using System.Buffers.Binary;
using System.Numerics;

namespace HeroParser.Excels.Xlsx;

/// <summary>A canonical Huffman code as DEFLATE defines it (RFC 1951, 3.2.2), with bit-reversed codes ready to write.</summary>
internal sealed class XlsxHuffmanCode
{
    private const int MAX_LENGTH = 15;

    private readonly uint[] sorted;
    private readonly int[] depths;

    public XlsxHuffmanCode(int symbolCount)
    {
        Lengths = new byte[symbolCount];
        Codes = new ushort[symbolCount];
        Entries = new uint[symbolCount];
        sorted = new uint[symbolCount];
        depths = new int[symbolCount];
    }

    /// <summary>Code length per symbol; 0 for an unused symbol.</summary>
    public byte[] Lengths { get; }

    /// <summary>Code per symbol, first bit lowest.</summary>
    public ushort[] Codes { get; }

    /// <summary>Code and length per symbol in one value: code &lt;&lt; 8 | length.</summary>
    public uint[] Entries { get; }

    public static XlsxHuffmanCode CreateFixedLiterals()
    {
        var code = new XlsxHuffmanCode(288);
        for (int i = 0; i < 288; i++)
            code.Lengths[i] = i < 144 ? (byte)8 : i < 256 ? (byte)9 : i < 280 ? (byte)7 : (byte)8;
        code.AssignCodes();
        return code;
    }

    public static XlsxHuffmanCode CreateFixedDistances()
    {
        var code = new XlsxHuffmanCode(32);
        Array.Fill(code.Lengths, (byte)5);
        code.AssignCodes();
        return code;
    }

    /// <summary>Total code bits for the given symbol counts.</summary>
    public long Cost(ReadOnlySpan<int> counts)
    {
        long total = 0;
        for (int i = 0; i < counts.Length; i++)
            total += (long)counts[i] * Lengths[i];
        return total;
    }

    /// <summary>Builds a code for the given counts whose lengths do not exceed <paramref name="maxLength"/>.</summary>
    public void Build(ReadOnlySpan<int> counts, int maxLength)
    {
        Array.Clear(Lengths);
        int used = 0;
        for (int symbol = 0; symbol < counts.Length; symbol++)
        {
            // Counts are at most MAX_BLOCK_SIZE, so count and symbol fit one sortable value.
            if (counts[symbol] > 0)
                sorted[used++] = (uint)counts[symbol] << 9 | (uint)symbol;
        }

        if (used <= 1)
        {
            // Decoders accept a single one-bit code, and an unused distance code must still be declared.
            Lengths[used == 0 ? 0 : (int)(sorted[0] & 0x1FF)] = 1;
            AssignCodes();
            return;
        }

        var symbols = sorted.AsSpan(0, used);
        symbols.Sort();
        ComputeDepths(symbols);

        Span<int> perLength = stackalloc int[MAX_LENGTH + 1];
        perLength.Clear();
        for (int i = 0; i < used; i++)
            perLength[Math.Min(depths[i], maxLength)]++;
        LimitLengths(perLength, maxLength);

        // The rarest symbols come first and get the longest codes.
        int next = 0;
        for (int length = maxLength; length > 0; length--)
        {
            for (int i = 0; i < perLength[length]; i++)
                Lengths[(int)(symbols[next++] & 0x1FF)] = (byte)length;
        }

        AssignCodes();
    }

    // Moffat and Katajainen's in-place calculation of minimum-redundancy code lengths.
    private void ComputeDepths(ReadOnlySpan<uint> symbols)
    {
        int n = symbols.Length;
        var a = depths.AsSpan(0, n);
        for (int i = 0; i < n; i++)
            a[i] = (int)(symbols[i] >> 9);

        a[0] += a[1];
        int root = 0;
        int leaf = 2;
        for (int next = 1; next < n - 1; next++)
        {
            if (leaf >= n || a[root] < a[leaf])
            {
                a[next] = a[root];
                a[root++] = next;
            }
            else
            {
                a[next] = a[leaf++];
            }

            if (leaf >= n || (root < next && a[root] < a[leaf]))
            {
                a[next] += a[root];
                a[root++] = next;
            }
            else
            {
                a[next] += a[leaf++];
            }
        }

        a[n - 2] = 0;
        for (int next = n - 3; next >= 0; next--)
            a[next] = a[a[next]] + 1;

        int available = 1;
        int internalNodes = 0;
        int depth = 0;
        root = n - 2;
        int target = n - 1;
        while (available > 0)
        {
            while (root >= 0 && a[root] == depth)
            {
                internalNodes++;
                root--;
            }
            while (available > internalNodes)
            {
                a[target--] = depth;
                available--;
            }
            available = 2 * internalNodes;
            depth++;
            internalNodes = 0;
        }
    }

    // Clamping long codes oversubscribes the code space. Each step takes one unit back by turning a shorter code
    // into two that are one bit longer, one of which replaces a code of maximum length.
    private static void LimitLengths(Span<int> perLength, int maxLength)
    {
        int total = 0;
        for (int length = 1; length <= maxLength; length++)
            total += perLength[length] << (maxLength - length);

        for (; total > 1 << maxLength; total--)
        {
            perLength[maxLength]--;
            int length = maxLength - 1;
            while (perLength[length] == 0)
                length--;
            perLength[length]--;
            perLength[length + 1] += 2;
        }
    }

    private void AssignCodes()
    {
        Span<int> next = stackalloc int[MAX_LENGTH + 2];
        next.Clear();
        foreach (byte length in Lengths)
            next[length + 1]++;
        next[1] = 0;
        for (int length = 1; length <= MAX_LENGTH; length++)
            next[length] = (next[length] + next[length - 1]) << 1;

        for (int symbol = 0; symbol < Lengths.Length; symbol++)
        {
            int length = Lengths[symbol];
            if (length == 0)
            {
                Entries[symbol] = 0;
                continue;
            }

            uint code = (uint)next[length]++;
            ushort reversed = (ushort)(Reverse16(code) >> (16 - length));
            Codes[symbol] = reversed;
            Entries[symbol] = (uint)reversed << 8 | (uint)length;
        }
    }

    private static uint Reverse16(uint value)
    {
        value = (value & 0x5555) << 1 | (value >> 1 & 0x5555);
        value = (value & 0x3333) << 2 | (value >> 2 & 0x3333);
        value = (value & 0x0F0F) << 4 | (value >> 4 & 0x0F0F);
        return (value & 0x00FF) << 8 | value >> 8;
    }
}
