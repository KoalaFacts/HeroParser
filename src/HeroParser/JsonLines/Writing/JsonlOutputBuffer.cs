using System.Buffers;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// A pooled buffer that collects serialized records until they go to the stream.
/// </summary>
internal sealed class JsonlOutputBuffer : IBufferWriter<byte>, IDisposable
{
    private const int INITIAL_SIZE = 4 * 1024;

    private byte[] buffer = ArrayPool<byte>.Shared.Rent(INITIAL_SIZE);

    /// <summary>Gets the number of bytes written.</summary>
    public int Length { get; private set; }

    /// <summary>Gets the bytes written.</summary>
    public ReadOnlyMemory<byte> WrittenMemory => buffer.AsMemory(0, Length);

    /// <summary>Drops everything after the first <paramref name="length"/> bytes.</summary>
    public void Truncate(int length) => Length = length;

    /// <summary>Appends bytes.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(GetSpan(bytes.Length));
        Length += bytes.Length;
    }

    /// <inheritdoc/>
    public void Advance(int count) => Length += count;

    /// <inheritdoc/>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureFree(sizeHint);
        return buffer.AsMemory(Length);
    }

    /// <inheritdoc/>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureFree(sizeHint);
        return buffer.AsSpan(Length);
    }

    private void EnsureFree(int size)
    {
        size = Math.Max(size, 1);
        if (buffer.Length - Length >= size)
            return;

        long required = (long)Length + size;
        if (required > Array.MaxLength)
            throw new OutOfMemoryException("A JSONL record is too large to buffer.");
        byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max(required, buffer.Length * 2L), Array.MaxLength));
        buffer.AsSpan(0, Length).CopyTo(larger);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = larger;
    }

    /// <summary>Returns the buffer to the pool.</summary>
    public void Dispose()
    {
        byte[] returned = buffer;
        if (returned.Length == 0)
            return;
        buffer = [];
        Length = 0;
        ArrayPool<byte>.Shared.Return(returned);
    }
}
