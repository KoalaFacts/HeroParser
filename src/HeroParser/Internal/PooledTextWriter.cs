using System.Buffers;
using System.Text;

namespace HeroParser.Internal;

/// <summary>
/// Collects text in one pooled array. Unlike a <see cref="StringBuilder"/>, it allocates only the final string.
/// </summary>
internal sealed class PooledTextWriter : TextWriter
{
    private const int INITIAL_CAPACITY = 16 * 1024;

    private char[] buffer = ArrayPool<char>.Shared.Rent(INITIAL_CAPACITY);
    private int length;
    private bool disposed;

    /// <inheritdoc/>
    public override Encoding Encoding => Encoding.Unicode;

    /// <inheritdoc/>
    public override void Write(char value) => Write([value]);

    /// <inheritdoc/>
    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<char> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (buffer.Length > this.buffer.Length - length)
            Grow(buffer.Length);

        buffer.CopyTo(this.buffer.AsSpan(length));
        length += buffer.Length;
    }

    /// <inheritdoc/>
    public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override Task FlushAsync() => Task.CompletedTask;

    /// <inheritdoc/>
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The text written so far.</summary>
    public override string ToString() => new(buffer, 0, length);

    private void Grow(int required)
    {
        int minimum = checked(length + required);
        char[] larger = ArrayPool<char>.Shared.Rent((int)Math.Min(Math.Max(2L * buffer.Length, minimum), Array.MaxLength));
        buffer.AsSpan(0, length).CopyTo(larger);
        ArrayPool<char>.Shared.Return(buffer);
        buffer = larger;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposed)
            return;

        disposed = true;
        length = 0;
        ArrayPool<char>.Shared.Return(buffer);
        buffer = [];
    }
}
