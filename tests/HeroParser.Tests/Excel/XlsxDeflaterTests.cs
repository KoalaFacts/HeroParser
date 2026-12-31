using System.IO.Compression;
using System.Text;
using HeroParser.Excels.Xlsx;
using Xunit;

namespace HeroParser.Tests.Excel;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class XlsxDeflaterTests
{
    [Fact]
    public void Compress_RandomInputs_InflateToTheSameBytes()
    {
        // One instance compresses every stream, as one workbook does for its parts.
        using var deflater = new XlsxDeflater();
        for (int seed = 0; seed < 250; seed++)
        {
            var random = new Random(seed);
            byte[] data = CreateRepetitiveData(random, random.Next(4) == 0 ? random.Next(300) : random.Next(200_000));
            int blockSize = random.Next(3) == 0 ? random.Next(1, XlsxDeflater.MAX_BLOCK_SIZE) : XlsxDeflater.MAX_BLOCK_SIZE;

            byte[] compressed = Compress(deflater, data, blockSize);

            Assert.True(Inflate(compressed).AsSpan().SequenceEqual(data), $"Seed {seed} did not round-trip.");
        }
    }

    // Hints only say where to look, so wrong ones must not change what comes out.
    [Fact]
    public void Compress_ArbitraryHints_InflateToTheSameBytes()
    {
        var random = new Random(11);
        using var deflater = new XlsxDeflater();
        for (int round = 0; round < 300; round++)
        {
            byte[] data = CreateRepetitiveData(random, random.Next(1, 100_000));
            int blockSize = random.Next(1, XlsxDeflater.MAX_BLOCK_SIZE + 1);
            int usualDistance = random.Next(1, 400);
            byte[] compressed = Compress(deflater, data, blockSize, length =>
            {
                var hints = new List<uint>();
                for (int offset = random.Next(40); offset <= ushort.MaxValue; offset += random.Next(1, 80))
                    hints.Add(XlsxDeflater.CreateHint(offset, random.Next(3) == 0 ? random.Next(1, XlsxDeflater.WINDOW_SIZE + 1) : usualDistance));
                return [.. hints];
            });

            Assert.Equal(data, Inflate(compressed));
        }
    }

    [Fact]
    public void Compress_CorrectHints_AreUsed()
    {
        // Every record differs from the one before it in one digit.
        byte[] data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(1000, 5000).Select(i => $"<c r=\"B{i}\"><v>1")));
        const int RECORD_LENGTH = 16;
        using var deflater = new XlsxDeflater();
        byte[] compressed = Compress(deflater, data, XlsxDeflater.MAX_BLOCK_SIZE, length =>
            [.. Enumerable.Range(1, (length / RECORD_LENGTH) - 1).Select(i => XlsxDeflater.CreateHint(i * RECORD_LENGTH, RECORD_LENGTH))]);

        Assert.Equal(data, Inflate(compressed));
        Assert.True(compressed.Length < data.Length / 6, $"{data.Length} bytes became {compressed.Length}.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(XlsxDeflater.MAX_BLOCK_SIZE - 1)]
    [InlineData(XlsxDeflater.MAX_BLOCK_SIZE)]
    [InlineData(XlsxDeflater.MAX_BLOCK_SIZE + 1)]
    [InlineData(3 * XlsxDeflater.MAX_BLOCK_SIZE)]
    public void Compress_IncompressibleInput_StaysWithinTheOutputBound(int size)
    {
        var data = new byte[size];
        new Random(1).NextBytes(data);
        using var deflater = new XlsxDeflater();

        byte[] compressed = Compress(deflater, data, XlsxDeflater.MAX_BLOCK_SIZE);

        Assert.True(Inflate(compressed).AsSpan().SequenceEqual(data));
        Assert.True(compressed.Length <= size + 6 * (size / XlsxDeflater.MAX_BLOCK_SIZE + 1), $"{size} bytes became {compressed.Length}.");
    }

    [Theory]
    [InlineData(7)]
    [InlineData(15)]
    public void HuffmanCode_SkewedCounts_RespectsTheLengthLimitAndFillsTheCodeSpace(int maxLength)
    {
        // Fibonacci counts give the deepest possible tree.
        var counts = new int[19];
        counts[0] = counts[1] = 1;
        for (int i = 2; i < counts.Length; i++)
            counts[i] = counts[i - 1] + counts[i - 2];
        var code = new XlsxHuffmanCode(counts.Length);

        code.Build(counts, maxLength);

        Assert.All(code.Lengths, length => Assert.InRange(length, 1, maxLength));
        Assert.Equal(1 << maxLength, code.Lengths.Sum(length => 1 << (maxLength - length)));
    }

    [Fact]
    public void Crc32_CheckValue_MatchesTheStandard()
    {
        var crc = new XlsxCrc32();
        crc.Append("123456789"u8);

        Assert.Equal(0xCBF43926u, crc.Value);
    }

    [Fact]
    public void Crc32_EveryLengthAndSplit_MatchesTheBitwiseDefinition()
    {
        var data = new byte[400];
        new Random(2).NextBytes(data);
        for (int length = 0; length <= data.Length; length++)
        {
            var bytes = data.AsSpan(0, length);
            uint expected = BitwiseCrc32(bytes);
            int split = length * 2 / 3;

            var crc = new XlsxCrc32();
            crc.Append(bytes[..split]);
            crc.Append(bytes[split..]);

            Assert.Equal(expected, crc.Value);
            // The portable path, which machines with CRC instructions do not take.
            Assert.Equal(expected, ~XlsxCrc32.AppendTable(uint.MaxValue, bytes));
        }
    }

    private static uint BitwiseCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }

        return ~crc;
    }

    private static byte[] CreateRepetitiveData(Random random, int size)
    {
        var data = new byte[size];
        int alphabet = random.Next(1, random.Next(2) == 0 ? 4 : 257);
        int repetition = random.Next(4);
        int at = 0;
        while (at < size)
        {
            if (repetition == 0 || at == 0 || random.Next(repetition * 4) == 0)
            {
                data[at++] = (byte)random.Next(alphabet);
                continue;
            }

            int distance = random.Next(1, Math.Min(at, random.Next(2) == 0 ? 40_000 : 40) + 1);
            int length = Math.Min(size - at, random.Next(1, random.Next(8) == 0 ? 2000 : 30));
            for (int end = at + length; at < end; at++)
                data[at] = data[at - distance];
        }

        return data;
    }

    private static byte[] Compress(XlsxDeflater deflater, byte[] data, int blockSize, Func<int, uint[]>? createHints = null)
    {
        deflater.Reset();
        var buffer = new byte[data.Length + XlsxDeflater.INPUT_SLACK];
        data.CopyTo(buffer, 0);
        var output = new byte[XlsxDeflater.MaxOutputSize(blockSize)];
        using var result = new MemoryStream();
        int start = 0;
        bool final;
        do
        {
            int end = Math.Min(data.Length, start + blockSize);
            final = end == data.Length;
            result.Write(output, 0, deflater.Compress(buffer, start, end, final, output, createHints?.Invoke(end - start)));
            start = end;
        }
        while (!final);
        return result.ToArray();
    }

    private static byte[] Inflate(byte[] compressed)
    {
        using var source = new MemoryStream(compressed);
        using var inflater = new DeflateStream(source, CompressionMode.Decompress);
        using var result = new MemoryStream();
        inflater.CopyTo(result);
        return result.ToArray();
    }
}
