using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ArmCrc32 = System.Runtime.Intrinsics.Arm.Crc32;

namespace HeroParser.Excels.Xlsx;

/// <summary>Running CRC-32 (the IEEE polynomial that ZIP uses).</summary>
internal struct XlsxCrc32
{
    private const uint POLYNOMIAL = 0xEDB88320;
    private const int TABLES = 8;

    private static readonly uint[] table = CreateTable();

    /// <summary>The CRC-32 of everything appended so far.</summary>
    public uint Value { get; private set; }

    public void Append(ReadOnlySpan<byte> data)
    {
        uint crc = ~Value;
        if (Pclmulqdq.IsSupported && data.Length >= 64)
        {
            int folded = data.Length & ~15;
            crc = Fold(crc, data[..folded]);
            data = data[folded..];
        }

        Value = ~(ArmCrc32.Arm64.IsSupported ? AppendArm(crc, data) : AppendTable(crc, data));
    }

    internal static uint AppendTable(uint crc, ReadOnlySpan<byte> data)
    {
        uint[] t = table;
        for (; data.Length >= 8; data = data[8..])
        {
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            uint high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = t[(7 << 8) + (int)(low & 0xFF)] ^ t[(6 << 8) + (int)(low >> 8 & 0xFF)]
                ^ t[(5 << 8) + (int)(low >> 16 & 0xFF)] ^ t[(4 << 8) + (int)(low >> 24)]
                ^ t[(3 << 8) + (int)(high & 0xFF)] ^ t[(2 << 8) + (int)(high >> 8 & 0xFF)]
                ^ t[(1 << 8) + (int)(high >> 16 & 0xFF)] ^ t[(int)(high >> 24)];
        }

        foreach (byte value in data)
            crc = t[(int)((crc ^ value) & 0xFF)] ^ crc >> 8;
        return crc;
    }

    private static uint AppendArm(uint crc, ReadOnlySpan<byte> data)
    {
        for (; data.Length >= 8; data = data[8..])
            crc = ArmCrc32.Arm64.ComputeCrc32(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
        foreach (byte value in data)
            crc = ArmCrc32.ComputeCrc32(crc, value);
        return crc;
    }

    // Folding by carry-less multiplication, from Intel's "Fast CRC Computation for Generic Polynomials Using
    // PCLMULQDQ Instruction". The length must be a multiple of 16 and at least 64.
    private static uint Fold(uint crc, ReadOnlySpan<byte> data)
    {
        ref byte source = ref MemoryMarshal.GetReference(data);
        var a = Vector128.LoadUnsafe(ref source).AsUInt64() ^ Vector128.CreateScalar(crc).AsUInt64();
        var b = Vector128.LoadUnsafe(ref source, 16).AsUInt64();
        var c = Vector128.LoadUnsafe(ref source, 32).AsUInt64();
        var d = Vector128.LoadUnsafe(ref source, 48).AsUInt64();
        nuint offset = 64;
        nuint length = (nuint)data.Length;

        var by64 = Vector128.Create(0x0154442bd4UL, 0x01c6e41596UL);
        for (; offset + 64 <= length; offset += 64)
        {
            a = FoldOnce(a, by64, Vector128.LoadUnsafe(ref source, offset).AsUInt64());
            b = FoldOnce(b, by64, Vector128.LoadUnsafe(ref source, offset + 16).AsUInt64());
            c = FoldOnce(c, by64, Vector128.LoadUnsafe(ref source, offset + 32).AsUInt64());
            d = FoldOnce(d, by64, Vector128.LoadUnsafe(ref source, offset + 48).AsUInt64());
        }

        var by16 = Vector128.Create(0x01751997d0UL, 0x00ccaa009eUL);
        a = FoldOnce(a, by16, b);
        a = FoldOnce(a, by16, c);
        a = FoldOnce(a, by16, d);
        for (; offset + 16 <= length; offset += 16)
            a = FoldOnce(a, by16, Vector128.LoadUnsafe(ref source, offset).AsUInt64());

        // The remaining 128 bits have the same CRC as the input, so the table finishes them from a zero state.
        Span<byte> rest = stackalloc byte[16];
        a.AsByte().CopyTo(rest);
        return AppendTable(0, rest);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> FoldOnce(Vector128<ulong> value, Vector128<ulong> factor, Vector128<ulong> next)
        => Pclmulqdq.CarrylessMultiply(value, factor, 0x00) ^ Pclmulqdq.CarrylessMultiply(value, factor, 0x11) ^ next;

    private static uint[] CreateTable()
    {
        var result = new uint[TABLES << 8];
        for (uint i = 0; i < 256; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? value >> 1 ^ POLYNOMIAL : value >> 1;
            result[i] = value;
        }

        for (int i = 256; i < result.Length; i++)
            result[i] = result[i - 256] >> 8 ^ result[result[i - 256] & 0xFF];
        return result;
    }
}
