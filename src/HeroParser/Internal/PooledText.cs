using System.Buffers;
using System.Text;

namespace HeroParser.Internal;

/// <summary>
/// Text in a growing pooled buffer, for readers that finish with it before they return. It holds all of a source, or
/// one block at a time, so that the text of a large source stays in the processor's cache.
/// </summary>
internal sealed class PooledText : IDisposable
{
    private const int BLOCK_SIZE = 8 * 1024;
    private const int MAX_INITIAL_LENGTH = 64 * 1024 * 1024;
    private const int LONGEST_BYTE_ORDER_MARK = 4;

    private readonly Stream? stream;
    private readonly int spare;
    private Encoding? encoding;
    private Decoder? decoder;
    private byte[]? bytes;
    private char[]? buffer;
    private int length;
    private int highestLength;
    private bool ended;

    // For the estimate of the text that is still to come.
    private long decodedBytes;
    private long decodedChars;

    private PooledText(Stream stream, Encoding encoding, bool inBlocks)
    {
        this.stream = stream;
        this.encoding = encoding;
        // The usual encodings never decode to more characters than bytes, so with room to spare the buffer does not grow.
        spare = Math.Max(64, encoding.GetMaxCharCount(LONGEST_BYTE_ORDER_MARK));
        long expected = inBlocks || !stream.CanSeek ? 0 : stream.Length - stream.Position;
        buffer = Rent(Math.Clamp(expected, BLOCK_SIZE, MAX_INITIAL_LENGTH) + spare);
        bytes = ArrayPool<byte>.Shared.Rent(BLOCK_SIZE);
    }

    private PooledText()
    {
        ended = true;
        buffer = Rent(BLOCK_SIZE);
    }

    /// <summary>Gets the text that is in the buffer. It is valid until the instance changes or is disposed.</summary>
    internal ReadOnlySpan<char> Span => Buffer.AsSpan(0, length);

    private char[] Buffer => buffer ?? throw new ObjectDisposedException(nameof(PooledText));

    /// <summary>
    /// Reads to the end of <paramref name="stream"/> and leaves it open. Like a <see cref="StreamReader"/>, it lets a
    /// byte order mark override <paramref name="encoding"/>, but without allocating the buffers of one.
    /// </summary>
    internal static PooledText FromStream(Stream stream, Encoding encoding)
    {
        var text = new PooledText(stream, encoding, inBlocks: false);
        try
        {
            while (text.ReadMore(used: 0))
            {
            }

            return text;
        }
        catch
        {
            text.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Like <see cref="FromStream"/>, but reads only as <see cref="ReadMore"/> asks for it. A stream of unknown length
    /// is read to its end, because the number of rows cannot be estimated from one block.
    /// </summary>
    internal static PooledText FromStreamInBlocks(Stream stream, Encoding encoding)
        => stream.CanSeek ? new PooledText(stream, encoding, inBlocks: true) : FromStream(stream, encoding);

    /// <summary>Reads to the end of <paramref name="reader"/>.</summary>
    internal static PooledText FromReader(TextReader reader)
    {
        var text = new PooledText();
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

    /// <summary>
    /// Drops the first <paramref name="used"/> characters and adds the next block behind the others.
    /// Returns <see langword="false"/> if the source has no more text.
    /// </summary>
    internal bool ReadMore(int used)
    {
        char[] current = Buffer;
        highestLength = Math.Max(highestLength, length);
        current.AsSpan(used, length - used).CopyTo(current);
        length -= used;

        int before = length;
        while (length == before && !ended)
        {
            int count = decoder is null
                ? stream!.ReadAtLeast(bytes.AsSpan(0, BLOCK_SIZE), LONGEST_BYTE_ORDER_MARK, throwOnEndOfStream: false)
                : stream!.Read(bytes!, 0, BLOCK_SIZE);
            var block = bytes.AsSpan(0, count);
            decoder ??= CreateDecoder(ref block);
            ended = count == 0;
            Decode(block, flush: ended);
            decodedBytes += count;
        }

        decodedChars += length - before;
        return length > before;
    }

    /// <summary>
    /// Estimates how many characters are still to come after those in the buffer. Exact for text with one byte for
    /// each character, and otherwise more likely too high than too low.
    /// </summary>
    internal long EstimateUnreadLength()
    {
        if (ended || stream is not { CanSeek: true })
            return 0;

        long unread = Math.Max(0, stream.Length - stream.Position);
        if (decodedBytes == decodedChars || decodedBytes == 0)
            return unread;

        double estimate = unread * ((double)decodedChars / decodedBytes);
        return (long)(estimate * 1.02);
    }

    private Decoder CreateDecoder(ref Span<byte> start)
    {
        encoding = SkipByteOrderMark(ref start, encoding!);
        return encoding.GetDecoder();
    }

    private static Encoding SkipByteOrderMark(ref Span<byte> start, Encoding encoding)
    {
        var preamble = encoding.Preamble;
        if (!preamble.IsEmpty && start.StartsWith(preamble))
        {
            start = start[preamble.Length..];
            return encoding;
        }

        // The whole input is a cut-off mark of this encoding, which StreamReader decodes instead of guessing another.
        if (preamble.StartsWith(start))
            return encoding;

        var detected = EncodingBomSniffer.Detect(start);
        start = start[detected.BomLength..];
        return detected.Encoding ?? encoding;
    }

    private void Decode(ReadOnlySpan<byte> block, bool flush)
    {
        bool completed;
        do
        {
            Reserve(spare);
            decoder!.Convert(block, Buffer.AsSpan(length), flush, out int bytesUsed, out int charsUsed, out completed);
            block = block[bytesUsed..];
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

        char[] larger = Rent(Math.Max(2L * current.Length, required));
        current.AsSpan(0, length).CopyTo(larger);
        buffer = larger;
        Return(current, Math.Max(highestLength, length));
        highestLength = length;
    }

    private static char[] Rent(long minimumLength)
        => ArrayPool<char>.Shared.Rent((int)Math.Min(minimumLength, Array.MaxLength));

    private static void Return(char[] array, int usedLength)
    {
        array.AsSpan(0, usedLength).Clear();
        ArrayPool<char>.Shared.Return(array);
    }

    /// <summary>Clears the text and returns the buffers to the pool.</summary>
    public void Dispose()
    {
        if (buffer is not { } rented)
            return;

        buffer = null;
        Return(rented, Math.Max(highestLength, length));
        length = 0;
        ended = true;
        if (bytes is { } rentedBytes)
        {
            bytes = null;
            ArrayPool<byte>.Shared.Return(rentedBytes);
        }
    }
}
