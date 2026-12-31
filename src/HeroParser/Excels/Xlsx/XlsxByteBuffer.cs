using System.Buffers;
using System.Runtime.CompilerServices;

namespace HeroParser.Excels.Xlsx;

/// <summary>A growable byte array from the array pool.</summary>
internal sealed class XlsxByteBuffer(int capacity) : IDisposable
{
    private byte[] bytes = ArrayPool<byte>.Shared.Rent(capacity);

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Written => bytes.AsSpan(0, Length);

    public void Truncate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)length, (uint)Length);
        Length = length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(ReadOnlySpan<byte> data)
    {
        data.CopyTo(GetSpan(data.Length));
        Length += data.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(byte value)
    {
        GetSpan(1)[0] = value;
        Length++;
    }

    /// <summary>Returns at least <paramref name="size"/> free bytes; <see cref="Advance"/> commits what was used.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int size)
    {
        if (bytes.Length - Length < size)
            Grow(size);
        return bytes.AsSpan(Length);
    }

    public void Advance(int count) => Length += count;

    /// <summary>Empties the buffer and returns its array to the pool.</summary>
    public void Dispose()
    {
        Length = 0;
        Replace([]);
    }

    private void Grow(int size)
    {
        int required = checked(Length + size);
        var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max((long)bytes.Length * 2, required), Array.MaxLength));
        Written.CopyTo(larger);
        Replace(larger);
    }

    private void Replace(byte[] replacement)
    {
        if (bytes.Length > 0)
            ArrayPool<byte>.Shared.Return(bytes);
        bytes = replacement;
    }
}
