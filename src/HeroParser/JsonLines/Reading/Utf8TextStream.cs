using System.Buffers;
using System.Text.Unicode;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Reads a string as UTF-8, encoding only as much as each read asks for. Lone surrogates become U+FFFD, as with
/// <see cref="System.Text.Encoding.UTF8"/>.
/// </summary>
internal sealed class Utf8TextStream(string text) : Stream
{
    private const int MAX_CHARACTER_BYTES = 4;

    private int position;
    private uint pendingBytes;
    private int pendingCount;

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        int count = CopyPending(buffer);
        count += Encode(buffer[count..]);
        if (count == buffer.Length || position == text.Length)
            return count;

        // The next character does not fit. Encode it aside, and hand it out in parts.
        Span<byte> character = stackalloc byte[MAX_CHARACTER_BYTES];
        int size = char.IsSurrogatePair(text, position) ? 2 : 1;
        Utf8.FromUtf16(text.AsSpan(position, size), character, out _, out pendingCount, replaceInvalidSequences: true, isFinalBlock: true);
        position += size;
        for (int i = pendingCount - 1; i >= 0; i--)
            pendingBytes = (pendingBytes << 8) | character[i];
        return count + CopyPending(buffer[count..]);
    }

    private int CopyPending(Span<byte> buffer)
    {
        int count = Math.Min(pendingCount, buffer.Length);
        for (int i = 0; i < count; i++)
        {
            buffer[i] = (byte)pendingBytes;
            pendingBytes >>= 8;
        }
        pendingCount -= count;
        return count;
    }

    private int Encode(Span<byte> buffer)
    {
        Utf8.FromUtf16(text.AsSpan(position), buffer, out int read, out int written, replaceInvalidSequences: true, isFinalBlock: true);
        position += read;
        return written;
    }

    /// <inheritdoc/>
    public override void Flush() { }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
