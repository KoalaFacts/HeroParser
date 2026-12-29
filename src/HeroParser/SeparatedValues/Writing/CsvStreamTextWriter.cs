using System.Buffers;
using System.Text;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// Encodes the large blocks that <see cref="CsvStreamWriter"/> flushes straight into a stream, through one
/// pooled byte buffer. A <see cref="StreamWriter"/> would copy each block into a second character buffer first,
/// and allocate both of its buffers for every output.
/// </summary>
/// <remarks>Like <see cref="StreamWriter"/>, it writes the encoding's preamble at the start of a new stream.</remarks>
internal sealed class CsvStreamTextWriter : TextWriter
{
    private const int BYTE_BUFFER_SIZE = 32 * 1024;

    private readonly Stream stream;
    private readonly Encoder encoder;
    private readonly bool leaveOpen;
    private byte[]? bytes;
    private bool preamblePending;

    internal CsvStreamTextWriter(Stream stream, Encoding encoding, bool leaveOpen)
    {
        if (!stream.CanWrite)
            throw new ArgumentException("Stream was not writable.", nameof(stream));

        this.stream = stream;
        Encoding = encoding;
        encoder = encoding.GetEncoder();
        this.leaveOpen = leaveOpen;
        preamblePending = !stream.CanSeek || stream.Position == 0;
        // Room for at least one surrogate pair in any encoding, however small a buffer the pool returns.
        bytes = ArrayPool<byte>.Shared.Rent(Math.Max(BYTE_BUFFER_SIZE, encoding.GetMaxByteCount(2)));
    }

    /// <inheritdoc/>
    public override Encoding Encoding { get; }

    /// <inheritdoc/>
    public override void Write(char value) => Encode([value], flush: false);

    /// <inheritdoc/>
    public override void Write(char[] buffer, int index, int count) => Encode(buffer.AsSpan(index, count), flush: false);

    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<char> buffer) => Encode(buffer, flush: false);

    /// <inheritdoc/>
    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(bytes is null, this);
        WritePreamble();
        stream.Flush();
    }

    private void Encode(ReadOnlySpan<char> chars, bool flush)
    {
        byte[] destination = bytes ?? throw new ObjectDisposedException(nameof(CsvStreamTextWriter));
        WritePreamble();

        bool completed;
        do
        {
            encoder.Convert(chars, destination, flush, out int charsUsed, out int bytesUsed, out completed);
            chars = chars[charsUsed..];
            if (bytesUsed > 0)
                stream.Write(destination, 0, bytesUsed);
        }
        while (!completed);
    }

    private void WritePreamble()
    {
        if (!preamblePending)
            return;

        preamblePending = false;
        ReadOnlySpan<byte> preamble = Encoding.Preamble;
        if (!preamble.IsEmpty)
            stream.Write(preamble);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!disposing || bytes is not { } rented)
            return;

        try
        {
            Encode([], flush: true);
            stream.Flush();
        }
        finally
        {
            bytes = null;
            ArrayPool<byte>.Shared.Return(rented);
            if (!leaveOpen)
                stream.Dispose();
        }
    }
}
