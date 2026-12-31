using System.Buffers;
using System.Text;

namespace HeroParser.Internal;

/// <summary>
/// Text in a growing pooled buffer, for readers and writers that finish with it before they return.
/// </summary>
internal sealed class PooledText : IDisposable
{
    private const int MIN_LENGTH = 4 * 1024;
    private const int MAX_INITIAL_LENGTH = 64 * 1024 * 1024;
    private const int BYTE_BUFFER_SIZE = 32 * 1024;
    private const int LONGEST_BYTE_ORDER_MARK = 4;

    private char[]? buffer;
    private int length;

    /// <summary>Creates an empty text with room for about <paramref name="expectedLength"/> characters.</summary>
    internal PooledText(long expectedLength)
    {
        buffer = ArrayPool<char>.Shared.Rent((int)Math.Clamp(expectedLength, MIN_LENGTH, MAX_INITIAL_LENGTH));
    }

    /// <summary>Gets the text. It is valid until the instance changes or is disposed.</summary>
    internal ReadOnlySpan<char> Span => Buffer.AsSpan(0, length);

    private char[] Buffer => buffer ?? throw new ObjectDisposedException(nameof(PooledText));

    /// <summary>
    /// Reads to the end of <paramref name="stream"/> and leaves it open. Like a <see cref="StreamReader"/>, it lets a
    /// byte order mark override <paramref name="encoding"/>, but without allocating the buffers of one.
    /// </summary>
    internal static PooledText FromStream(Stream stream, Encoding encoding)
    {
        // The usual encodings never decode to more characters than bytes, so with room to spare the buffer does not grow.
        int spare = Math.Max(64, encoding.GetMaxCharCount(LONGEST_BYTE_ORDER_MARK));
        long expected = stream.CanSeek ? Math.Max(0, stream.Length - stream.Position) + spare : 0;
        byte[] bytes = ArrayPool<byte>.Shared.Rent(BYTE_BUFFER_SIZE);
        var text = new PooledText(expected);
        try
        {
            int count = stream.ReadAtLeast(bytes, LONGEST_BYTE_ORDER_MARK, throwOnEndOfStream: false);
            var pending = SkipByteOrderMark(bytes.AsSpan(0, count), ref encoding);
            var decoder = encoding.GetDecoder();
            while (count > 0)
            {
                text.Decode(decoder, pending, spare, flush: false);
                count = stream.Read(bytes, 0, bytes.Length);
                pending = bytes.AsSpan(0, count);
            }

            text.Decode(decoder, [], spare, flush: true);
            return text;
        }
        catch
        {
            text.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    /// <summary>Reads to the end of <paramref name="reader"/>.</summary>
    internal static PooledText FromReader(TextReader reader)
    {
        var text = new PooledText(0);
        try
        {
            int read;
            while ((read = reader.Read(text.Buffer.AsSpan(text.length))) > 0)
            {
                text.length += read;
                text.Reserve(1);
            }

            return text;
        }
        catch
        {
            text.Dispose();
            throw;
        }
    }

    /// <summary>Adds characters at the end.</summary>
    internal void Append(ReadOnlySpan<char> value)
    {
        Reserve(value.Length);
        value.CopyTo(Buffer.AsSpan(length));
        length += value.Length;
    }

    private static ReadOnlySpan<byte> SkipByteOrderMark(ReadOnlySpan<byte> start, ref Encoding encoding)
    {
        var preamble = encoding.Preamble;
        if (!preamble.IsEmpty && start.StartsWith(preamble))
            return start[preamble.Length..];

        // The whole input is a cut-off mark of this encoding, which StreamReader decodes instead of guessing another.
        if (preamble.StartsWith(start))
            return start;

        var detected = EncodingBomSniffer.Detect(start);
        encoding = detected.Encoding ?? encoding;
        return start[detected.BomLength..];
    }

    private void Decode(Decoder decoder, ReadOnlySpan<byte> bytes, int spare, bool flush)
    {
        bool completed;
        do
        {
            Reserve(spare);
            decoder.Convert(bytes, Buffer.AsSpan(length), flush, out int bytesUsed, out int charsUsed, out completed);
            bytes = bytes[bytesUsed..];
            length += charsUsed;
        }
        while (!completed);
    }

    private void Reserve(int count)
    {
        char[] current = Buffer;
        if (current.Length - length >= count)
            return;

        long required = (long)length + count;
        if (required > Array.MaxLength)
            throw new OutOfMemoryException("The text is too large to hold in memory.");

        char[] larger = ArrayPool<char>.Shared.Rent((int)Math.Min(Math.Max(2L * current.Length, required), Array.MaxLength));
        current.AsSpan(0, length).CopyTo(larger);
        buffer = larger;
        Return(current, length);
    }

    private static void Return(char[] array, int usedLength)
    {
        array.AsSpan(0, usedLength).Clear();
        ArrayPool<char>.Shared.Return(array);
    }

    /// <summary>Clears the text and returns the buffer to the pool.</summary>
    public void Dispose()
    {
        if (buffer is not { } rented)
            return;

        buffer = null;
        Return(rented, length);
        length = 0;
    }
}
