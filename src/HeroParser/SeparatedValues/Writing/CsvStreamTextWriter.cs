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
        bytes = ArrayPool<byte>.Shared.Rent(
            Math.Max(BYTE_BUFFER_SIZE, encoding.Preamble.Length + encoding.GetMaxByteCount(2)));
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
    public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        => EncodeAsync(buffer, flush: false, cancellationToken);

    /// <inheritdoc/>
    public override void Flush()
    {
        Encode([], flush: false);
        stream.Flush();
    }

    /// <inheritdoc/>
    public override Task FlushAsync() => FlushAsync(CancellationToken.None);

    /// <inheritdoc/>
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await EncodeAsync(default, flush: false, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Encode(ReadOnlySpan<char> chars, bool flush)
    {
        byte[] destination = bytes ?? throw new ObjectDisposedException(nameof(CsvStreamTextWriter));
        bool completed;
        do
        {
            int count = EncodeBlock(ref chars, destination, flush, out completed);
            if (count > 0)
                stream.Write(destination, 0, count);
        }
        while (!completed);
    }

    private async Task EncodeAsync(ReadOnlyMemory<char> chars, bool flush, CancellationToken cancellationToken)
    {
        byte[] destination = bytes ?? throw new ObjectDisposedException(nameof(CsvStreamTextWriter));
        cancellationToken.ThrowIfCancellationRequested();
        bool completed;
        do
        {
            var remaining = chars.Span;
            int count = EncodeBlock(ref remaining, destination, flush, out completed);
            chars = chars[^remaining.Length..];
            if (count > 0)
                await stream.WriteAsync(destination.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        while (!completed);
    }

    // Returns the number of bytes to write, and removes the encoded characters from the input.
    private int EncodeBlock(ref ReadOnlySpan<char> chars, byte[] destination, bool flush, out bool completed)
    {
        int start = 0;
        if (preamblePending)
        {
            preamblePending = false;
            ReadOnlySpan<byte> preamble = Encoding.Preamble;
            preamble.CopyTo(destination);
            start = preamble.Length;
        }

        encoder.Convert(chars, destination.AsSpan(start), flush, out int charsUsed, out int bytesUsed, out completed);
        chars = chars[charsUsed..];
        return start + bytesUsed;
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

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        if (bytes is not { } rented)
            return;

        try
        {
            await EncodeAsync(default, flush: true, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            bytes = null;
            ArrayPool<byte>.Shared.Return(rented);
            if (!leaveOpen)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
