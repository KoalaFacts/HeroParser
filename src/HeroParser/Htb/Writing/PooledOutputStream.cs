using System.Buffers;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// Collects output of any size in pooled blocks, for callers that want an array in the end. A <see cref="MemoryStream"/>
/// would allocate and copy everything again each time it grows.
/// </summary>
internal sealed class PooledOutputStream : Stream
{
    private readonly List<ArraySegment<byte>> blocks = [];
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
        if (source.IsEmpty)
            return;

        byte[] block = ArrayPool<byte>.Shared.Rent(source.Length);
        source.CopyTo(block);
        Append(block, source.Length);
    }

    /// <summary>
    /// Adds the first <paramref name="count"/> bytes of an array from the shared pool without copying them. The array
    /// belongs to this stream from then on.
    /// </summary>
    public void Append(byte[] pooled, int count)
    {
        if (length + count > Array.MaxLength)
            throw new IOException("The output is too large for an array.");

        blocks.Add(new ArraySegment<byte>(pooled, 0, count));
        length += count;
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
        int position = 0;
        foreach (var block in blocks)
        {
            block.AsSpan().CopyTo(output.AsSpan(position));
            position += block.Count;
        }

        last.CopyTo(output.AsSpan(position));
        return output;
    }

    public override int Read(byte[] destination, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        foreach (var block in blocks)
            ArrayPool<byte>.Shared.Return(block.Array!);
        blocks.Clear();
        length = 0;
        base.Dispose(disposing);
    }
}
