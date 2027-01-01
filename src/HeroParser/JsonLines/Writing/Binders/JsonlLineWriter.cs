using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.Unicode;

namespace HeroParser.JsonLines.Writing.Binders;

/// <summary>
/// Writes one JSON object, used by generated record writers. Every value has the same form as with
/// <see cref="Utf8JsonWriter"/>. This type supports generated code and is not meant to be used directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[StructLayout(LayoutKind.Auto)]
public ref partial struct JsonlLineWriter
{
    private const int STACK_BYTES = 256;

    // The serializer's default limit. It reports deeper records itself.
    private const int MAX_DEPTH = 64;

    private readonly JsonlOutputBuffer output;
    private readonly JavaScriptEncoder encoder;
    private readonly bool usesDefaultEncoder;
    private Span<byte> free;
    private int written;
    private int depth;

    internal JsonlLineWriter(JsonlOutputBuffer output, JavaScriptEncoder? encoder)
    {
        this.output = output;
        this.encoder = encoder ?? JavaScriptEncoder.Default;
        usesDefaultEncoder = ReferenceEquals(this.encoder, JavaScriptEncoder.Default);
        free = output.GetSpan();
    }

    /// <summary>Writes bytes that are already valid JSON, such as <c>,"Name":</c>.</summary>
    /// <param name="token">The bytes.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteToken(scoped ReadOnlySpan<byte> token)
    {
        if (free.Length - written < token.Length)
            Grow(token.Length);
        token.CopyTo(free[written..]);
        written += token.Length;
    }

    /// <summary>Writes a string or <c>null</c>.</summary>
    /// <param name="value">The value.</param>
    public void WriteString(string? value)
    {
        if (value is null)
        {
            WriteToken("null"u8);
            return;
        }

        if (free.Length - written < value.Length + 2)
            Grow(value.Length + 2);
        if (!usesDefaultEncoder)
        {
            WriteEncodedString(value);
            return;
        }

        Span<byte> target = free[written..];
        int copied = CopyUnescaped(value, target.Slice(1, value.Length));
        if (copied != value.Length)
        {
            WriteEscapedString(value, copied);
            return;
        }
        target[0] = (byte)'"';
        target[value.Length + 1] = (byte)'"';
        written += value.Length + 2;
    }

    /// <summary>Makes sure that <see cref="WriteReserved"/> has enough space.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Reserve(int size)
    {
        if (free.Length - written < size)
            Grow(size);
    }

    /// <summary>Writes part of a constant token into reserved space. Padding after the token is overwritten later.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly void WriteReserved(long bytes, int offset)
        => Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetReference(free), written + offset), bytes);

    /// <summary>Counts the bytes of a token written with <see cref="WriteReserved"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CommitReserved(int length) => written += length;

    /// <summary>Counts an object or array that starts here.</summary>
    /// <returns><see langword="false"/> when the nesting is too deep.</returns>
    internal bool TryEnterContainer() => ++depth < MAX_DEPTH;

    /// <summary>Returns to the object or array around the one that has ended.</summary>
    internal void LeaveContainer() => depth--;

    /// <summary>Writes a value with <see cref="JsonSerializer"/>, which also reports its errors.</summary>
    /// <returns><see langword="false"/> when a converter did not write exactly one value.</returns>
    internal bool TryWriteSerialized<TValue>(TValue value, JsonTypeInfo<TValue> typeInfo, bool mustCheck)
    {
        output.Advance(written);
        written = 0;
        int start = output.Length;
        output.Serialize(value, typeInfo, encoder, depth);
        bool isComplete = !mustCheck || IsOneValue(output.WrittenMemory.Span[start..]);
        free = output.GetSpan();
        return isComplete;
    }

    /// <summary>Checks the output of a converter. For invalid JSON the reader throws, which also declines the record.</summary>
    private static bool IsOneValue(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = int.MaxValue });
        reader.Read();
        reader.Skip();
        return !reader.Read();
    }

    /// <summary>Hands the written bytes to the output.</summary>
    internal void Commit()
    {
        output.Advance(written);
        written = 0;
        free = default;
    }

    private void WriteEncodedString(string value)
    {
        int maxBytes = checked(value.Length * 3);
        byte[]? rented = maxBytes <= STACK_BYTES ? null : ArrayPool<byte>.Shared.Rent(maxBytes);
        Span<byte> utf8 = rented is null ? stackalloc byte[STACK_BYTES] : rented;
        try
        {
            if (Utf8.FromUtf16(value, utf8, out _, out int length, replaceInvalidSequences: false) != OperationStatus.Done)
            {
                WriteWithSerializer(value);
                return;
            }
            WriteEncoded(utf8[..length]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void WriteEncoded(scoped ReadOnlySpan<byte> utf8)
    {
        WriteToken("\""u8);
        while (true)
        {
            OperationStatus status = encoder.EncodeUtf8(utf8, free[written..], out int consumed, out int count);
            written += count;
            if (status == OperationStatus.Done)
                break;
            if (status != OperationStatus.DestinationTooSmall)
                throw new InvalidOperationException("The encoder rejected valid UTF-8 text.");
            utf8 = utf8[consumed..];
            // One character can take two UTF-16 units. Asking for more than is free now always makes progress.
            int available = free.Length - written;
            Grow(Math.Max(utf8.Length, available + (2 * encoder.MaxOutputCharactersPerInputCharacter)));
        }
        WriteToken("\""u8);
    }

    /// <summary>Writes a rare value, such as text with a lone surrogate, the way <see cref="Utf8JsonWriter"/> does.</summary>
    private void WriteWithSerializer(string value)
    {
        // JsonEncodedText refuses such text, while the writer puts U+FFFD in its place.
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = encoder }))
            writer.WriteStringValue(value);
        WriteToken(buffer.WrittenSpan);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int size)
    {
        output.Advance(written);
        written = 0;
        free = output.GetSpan(size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteFormatted<TValue>(TValue value, int maxLength, ReadOnlySpan<char> format = default)
        where TValue : IUtf8SpanFormattable
    {
        int count;
        while (!value.TryFormat(free[written..], out count, format, CultureInfo.InvariantCulture))
            Grow(maxLength);
        written += count;
    }
}
