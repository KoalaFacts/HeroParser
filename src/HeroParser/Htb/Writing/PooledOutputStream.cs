using System.Buffers;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// Collects output of any size in pooled blocks, for callers that want an array in the end. A <see cref="MemoryStream"/>
/// would allocate and copy everything again each time it grows.
/// </summary>
internal sealed class PooledOutputStream : Stream
{
    private const int BLOCK_BYTES = 1024 * 1024;

    private readonly List<byte[]> blocks = [];
    private long length;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => length;

    public override long Position
    {
        get => length;
        set => throw new NotSupportedException();
    }

    public override void Write(ReadOnlySpan<byte> source)
    {
        if (length + source.Length > Array.MaxLength)
            throw new IOException("The output is too large for an array.");

        while (!source.IsEmpty)
        {
            int used = (int)(length % BLOCK_BYTES);
            if (used == 0)
                blocks.Add(ArrayPool<byte>.Shared.Rent(BLOCK_BYTES));

            int count = Math.Min(source.Length, BLOCK_BYTES - used);
            source[..count].CopyTo(blocks[^1].AsSpan(used));
            source = source[count..];
            length += count;
        }
    }

    public override void Write(byte[] source, int offset, int count) => Write(source.AsSpan(offset, count));

    public override Task WriteAsync(byte[] source, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(source.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);

        Write(source.Span);
        return default;
    }

    public override void Flush()
    {
    }

    /// <summary>Gets everything written so far, followed by <paramref name="last"/>.</summary>
    public byte[] ToArray(ReadOnlySpan<byte> last)
    {
        byte[] output = GC.AllocateUninitializedArray<byte>(checked((int)(length + last.Length)));
        for (int i = 0; i < blocks.Count; i++)
        {
            int start = i * BLOCK_BYTES;
            blocks[i].AsSpan(0, (int)Math.Min(BLOCK_BYTES, length - start)).CopyTo(output.AsSpan(start));
        }

        last.CopyTo(output.AsSpan((int)length));
        return output;
    }

    public override int Read(byte[] destination, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        foreach (byte[] block in blocks)
            ArrayPool<byte>.Shared.Return(block);
        blocks.Clear();
        length = 0;
        base.Dispose(disposing);
    }
}
