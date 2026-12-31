using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace HeroParser.Htbs.Writing;

public partial class HtbStreamWriter
{
    /// <summary>
    /// Encodes text as UTF-8 and returns the byte count. <paramref name="destination"/> must have room for
    /// 3 bytes per char. ASCII values of 4 to 32 chars, the usual content of a table cell, are narrowed directly
    /// with loads that overlap in the middle; everything else goes through <see cref="Encoding.UTF8"/>, which
    /// gives the same result.
    /// </summary>
    private static int EncodeUtf8(ReadOnlySpan<char> value, Span<byte> destination)
    {
        int length = value.Length;
        if (length is < 4 or > 32 || !Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || destination.Length < length)
            return Encoding.UTF8.GetBytes(value, destination);

        ref ushort from = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value));
        ref byte to = ref MemoryMarshal.GetReference(destination);
        var nonAscii = Vector128.Create((ushort)0xFF80);

        if (length >= 16)
        {
            nuint tail = (nuint)(length - 16);
            var a = Vector128.LoadUnsafe(ref from);
            var b = Vector128.LoadUnsafe(ref from, 8);
            var c = Vector128.LoadUnsafe(ref from, tail);
            var d = Vector128.LoadUnsafe(ref from, tail + 8);
            if (((a | b | c | d) & nonAscii) != Vector128<ushort>.Zero)
                return Encoding.UTF8.GetBytes(value, destination);
            Vector128.Narrow(a, b).StoreUnsafe(ref to);
            Vector128.Narrow(c, d).StoreUnsafe(ref to, tail);
        }
        else if (length >= 8)
        {
            nuint tail = (nuint)(length - 8);
            var a = Vector128.LoadUnsafe(ref from);
            var b = Vector128.LoadUnsafe(ref from, tail);
            if (((a | b) & nonAscii) != Vector128<ushort>.Zero)
                return Encoding.UTF8.GetBytes(value, destination);
            var bytes = Vector128.Narrow(a, b).AsUInt64();
            Unsafe.WriteUnaligned(ref to, bytes.ToScalar());
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, tail), bytes.GetElement(1));
        }
        else
        {
            nuint tail = (nuint)(length - 4);
            var both = Vector128.Create(
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref from)),
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref from, tail)))).AsUInt16();
            if ((both & nonAscii) != Vector128<ushort>.Zero)
                return Encoding.UTF8.GetBytes(value, destination);
            var bytes = Vector128.Narrow(both, both).AsUInt32();
            Unsafe.WriteUnaligned(ref to, bytes.ToScalar());
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, tail), bytes.GetElement(1));
        }

        return length;
    }
}
