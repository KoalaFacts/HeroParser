using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// A pooled buffer that collects serialized records until they go to the stream.
/// </summary>
internal sealed class JsonlOutputBuffer : IBufferWriter<byte>, IDisposable
{
    private const int INITIAL_SIZE = 4 * 1024;

    private byte[] buffer = ArrayPool<byte>.Shared.Rent(INITIAL_SIZE);
    private Utf8JsonWriter? valueWriter;
    private JavaScriptEncoder? valueEncoder;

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

    /// <summary>Appends one value of a record with <see cref="JsonSerializer"/>.</summary>
    /// <param name="value">The value.</param>
    /// <param name="typeInfo">The contract of the value.</param>
    /// <param name="encoder">The encoder for strings.</param>
    /// <param name="depth">How many objects and arrays are open around the value. The serializer limits the total.</param>
    public void Serialize<TValue>(TValue value, JsonTypeInfo<TValue> typeInfo, JavaScriptEncoder encoder, int depth)
    {
        if (valueWriter is null || !ReferenceEquals(valueEncoder, encoder))
        {
            valueWriter?.Dispose();
            valueWriter = new Utf8JsonWriter(this, new JsonWriterOptions { Encoder = encoder });
            valueEncoder = encoder;
        }
        else
        {
            valueWriter.Reset();
        }

        // The brackets and the name only set the writer's depth and let it check the value. The caller has already
        // written the real ones.
        int start = Length;
        for (int i = 1; i < depth; i++)
            valueWriter.WriteStartArray();
        valueWriter.WriteStartObject();
        valueWriter.WritePropertyName(ReadOnlySpan<byte>.Empty);
        valueWriter.Flush();
        Truncate(start);
        JsonSerializer.Serialize(valueWriter, value, typeInfo);
        valueWriter.Flush();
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
