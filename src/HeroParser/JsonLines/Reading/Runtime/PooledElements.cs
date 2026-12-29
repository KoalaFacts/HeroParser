using System.Buffers;
using System.Runtime.CompilerServices;

namespace HeroParser.JsonLines.Reading.Runtime;

/// <summary>Collects array elements in a pooled buffer until their number is known.</summary>
internal struct PooledElements<TElement>
{
    private const int INITIAL_SIZE = 16;

    private TElement[] buffer;
    private int count;

    public PooledElements()
    {
        buffer = ArrayPool<TElement>.Shared.Rent(INITIAL_SIZE);
    }

    public void Add(TElement element)
    {
        if (count == buffer.Length)
            Grow();
        buffer[count++] = element;
    }

    public readonly TElement[] ToArray() => buffer.AsSpan(0, count).ToArray();

    /// <summary>Gives the buffer back. Call it exactly once.</summary>
    public readonly void Return() => Return(buffer, count);

    private void Grow()
    {
        TElement[] larger = ArrayPool<TElement>.Shared.Rent(buffer.Length * 2);
        buffer.AsSpan(0, count).CopyTo(larger);
        Return(buffer, count);
        buffer = larger;
    }

    private static void Return(TElement[] buffer, int count)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TElement>())
            Array.Clear(buffer, 0, count);
        ArrayPool<TElement>.Shared.Return(buffer);
    }
}
