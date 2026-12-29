using System.Buffers;
using System.Text;

namespace HeroParser.Internal;

/// <summary>
/// Bytes that a reader owns until it is disposed, in a pooled array where possible. Inputs of a few hundred
/// kilobytes would otherwise put a new array on the large object heap for every read.
/// </summary>
/// <remarks>
/// A class with an idempotent <see cref="Dispose"/>, because ref struct readers are copied by <c>foreach</c> and
/// disposed once for each copy.
/// </remarks>
internal sealed class PooledBytes : IDisposable
{
    private const int DEFAULT_CAPACITY = 16 * 1024;

    private readonly int length;
    private readonly bool isRented;
    private byte[]? array;

    private PooledBytes(byte[] array, int length, bool isRented)
    {
        this.array = array;
        this.length = length;
        this.isRented = isRented;
    }

    internal ReadOnlySpan<byte> Span => (array ?? throw new ObjectDisposedException(nameof(PooledBytes))).AsSpan(0, length);

    /// <summary>Wraps an array that is not returned to the pool.</summary>
    internal static PooledBytes FromArray(byte[] array) => new(array, array.Length, isRented: false);

    /// <summary>Encodes text as UTF-8.</summary>
    internal static PooledBytes FromText(string text)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, Encoding.UTF8.GetByteCount(text)));
        return new PooledBytes(buffer, Encoding.UTF8.GetBytes(text, buffer), isRented: true);
    }

    /// <summary>Reads the rest of a stream.</summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="maxLength">The number of bytes after which the read fails.</param>
    /// <param name="createTooLongException">Creates the exception for a stream that holds more bytes.</param>
    internal static PooledBytes FromStream(Stream stream, int maxLength, Func<Exception> createTooLongException)
    {
        long remaining = stream.CanSeek ? stream.Length - stream.Position : 0;
        if (remaining > maxLength)
            throw createTooLongException();

        // One spare byte lets the read that finds the end of the stream use the same array.
        int capacity = remaining > 0 ? (int)Math.Min(remaining + 1, Array.MaxLength) : DEFAULT_CAPACITY;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        int total = 0;
        try
        {
            int read;
            while ((read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            {
                total += read;
                if (total > maxLength)
                    throw createTooLongException();
                if (total == buffer.Length)
                    buffer = Grow(buffer);
            }

            // Memory streams keep their position, as they did when their array was copied directly.
            if (stream is MemoryStream { CanSeek: true } && remaining == total && stream.Position == total)
                stream.Position = 0;
            return new PooledBytes(buffer, total, isRented: true);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    public void Dispose()
    {
        byte[]? owned = array;
        array = null;
        if (owned is not null && isRented)
            ArrayPool<byte>.Shared.Return(owned);
    }

    private static byte[] Grow(byte[] buffer)
    {
        byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(2L * buffer.Length, Array.MaxLength));
        buffer.AsSpan().CopyTo(larger);
        ArrayPool<byte>.Shared.Return(buffer);
        return larger;
    }
}
