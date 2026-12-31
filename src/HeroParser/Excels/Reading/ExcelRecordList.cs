using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HeroParser.Excels.Reading;

/// <summary>Collects records in pooled arrays, so that the returned list is the only one allocated.</summary>
internal sealed class ExcelRecordList<T> : IDisposable
{
    private T[] items = [];
    private int count;

    public void Add(T item)
    {
        if (count == items.Length)
            Grow();
        items[count++] = item;
    }

    public List<T> ToList()
    {
        var result = new List<T>(count);
        CollectionsMarshal.SetCount(result, count);
        items.AsSpan(0, count).CopyTo(CollectionsMarshal.AsSpan(result));
        return result;
    }

    public void Dispose()
    {
        Return();
        items = [];
        count = 0;
    }

    private void Grow()
    {
        var larger = ArrayPool<T>.Shared.Rent(Math.Max(64, checked(count * 2)));
        items.AsSpan(0, count).CopyTo(larger);
        Return();
        items = larger;
    }

    private void Return()
    {
        if (items.Length == 0)
            return;

        // The pool must not keep the records alive.
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            items.AsSpan(0, count).Clear();
        ArrayPool<T>.Shared.Return(items);
    }
}
