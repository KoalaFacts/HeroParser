using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Mutable shared string table used while writing. Identical values share one index in xl/sharedStrings.xml.
/// </summary>
/// <remarks>A hash table in pooled arrays, so that growing it allocates nothing once the pool is warm.</remarks>
internal sealed class XlsxSharedStringTable : IDisposable
{
    internal const int STREAMING_MAX_ENTRIES = 16_384;
    internal const int STREAMING_MAX_TOTAL_CHARS = 2 * 1024 * 1024;
    internal const int STREAMING_MAX_SINGLE_STRING_CHARS = 32_767;
    private const int INITIAL_CAPACITY = 256;

    // Random for each process, because the framework's own string hash is, so chosen input cannot force collisions.
    private static readonly ulong seed0 = CreateSeed("0", "1");
    private static readonly ulong seed1 = CreateSeed("2", "3");

    private readonly int maxEntries;
    private readonly long maxTotalChars;
    private readonly int maxSingleStringChars;
    private long totalChars;

    // A bucket holds the index + 1 of its first string, which links to the next one the same way.
    private int[] buckets = [];
    private Link[] links = [];
    private string[] strings = [];
    // The number of buckets and strings that fit; a power of two, while pooled arrays may be longer.
    private int capacity;

    internal XlsxSharedStringTable(
        int maxEntries = int.MaxValue,
        long maxTotalChars = long.MaxValue,
        int maxSingleStringChars = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(maxTotalChars);
        ArgumentOutOfRangeException.ThrowIfNegative(maxSingleStringChars);

        this.maxEntries = maxEntries;
        this.maxTotalChars = maxTotalChars;
        this.maxSingleStringChars = maxSingleStringChars;
    }

    /// <summary>Total number of unique strings collected.</summary>
    public int Count { get; private set; }

    /// <summary>The unique strings; a position matches the index used in cell XML. Valid until the next addition.</summary>
    public ArraySegment<string> Strings => new(strings, 0, Count);

    /// <summary>Returns the index for the value, adding it if within the configured bounds.</summary>
    public bool TryGetOrAdd(string value, out int index) => TryGetOrAdd(value, value, out index);

    /// <summary>Returns the index for the value, adding it if within the configured bounds.</summary>
    public bool TryGetOrAdd(ReadOnlySpan<char> value, out int index) => TryGetOrAdd(value, null, out index);

    /// <summary>Returns the index for the value, adding it if not present.</summary>
    public int GetOrAdd(string value)
        => TryGetOrAdd(value, out int index)
            ? index
            : throw new InvalidOperationException("Shared string table capacity limit exceeded.");

    /// <summary>Returns the index for the value, adding it if not present.</summary>
    public int GetOrAdd(ReadOnlySpan<char> value)
        => TryGetOrAdd(value, out int index)
            ? index
            : throw new InvalidOperationException("Shared string table capacity limit exceeded.");

    /// <summary>Returns the pooled arrays. The table is empty afterwards.</summary>
    public void Dispose()
    {
        ReturnArrays();
        buckets = [];
        links = [];
        strings = [];
        capacity = 0;
        Count = 0;
        totalChars = 0;
    }

    private bool TryGetOrAdd(ReadOnlySpan<char> value, string? text, out int index)
    {
        int hash = Hash(value);
        if (capacity > 0)
        {
            for (index = buckets[hash & (capacity - 1)] - 1; index >= 0; index = links[index].Next - 1)
            {
                if (links[index].Hash == hash && value.SequenceEqual(strings[index]))
                    return true;
            }
        }

        if (!CanCacheLength(value.Length))
        {
            index = -1;
            return false;
        }

        if (Count == capacity)
            Grow();

        index = Count++;
        ref int bucket = ref buckets[hash & (capacity - 1)];
        links[index] = new Link { Hash = hash, Next = bucket };
        bucket = index + 1;
        strings[index] = text ?? value.ToString();
        totalChars += value.Length;
        return true;
    }

    private static ulong CreateSeed(string high, string low)
        => (ulong)(uint)string.GetHashCode(high) << 32 | (uint)string.GetHashCode(low);

    // Multiplies 16 bytes at a time, like wyhash. For long text that takes a fraction of string.GetHashCode's time.
    private static int Hash(ReadOnlySpan<char> value)
    {
        ref byte input = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(value));
        nuint length = (nuint)value.Length * sizeof(char);
        ulong hash = seed0 ^ length;
        if (length >= 16)
        {
            for (nuint i = 0; i + 16 < length; i += 16)
                hash = Mix(Read64(ref input, i) ^ seed1, Read64(ref input, i + 8) ^ hash);
            hash = Mix(Read64(ref input, length - 16) ^ seed1, Read64(ref input, length - 8) ^ hash);
        }
        else if (length >= 8)
        {
            hash = Mix(Read64(ref input, 0) ^ seed1, Read64(ref input, length - 8) ^ hash);
        }
        else
        {
            ulong text = 0;
            foreach (char c in value)
                text = text << 16 | c;
            hash = Mix(text ^ seed1, hash);
        }

        hash = Mix(hash ^ seed1, 0x9E3779B97F4A7C15);
        return (int)hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read64(ref byte input, nuint offset) => Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref input, offset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong a, ulong b)
    {
        ulong high = Math.BigMul(a, b, out ulong low);
        return high ^ low;
    }

    private bool CanCacheLength(int length)
        => Count < maxEntries
           && length <= maxSingleStringChars
           && length <= maxTotalChars - totalChars;

    private void Grow()
    {
        int newCapacity = capacity == 0 ? INITIAL_CAPACITY : checked(capacity * 2);
        int[] newBuckets = ArrayPool<int>.Shared.Rent(newCapacity);
        Link[] newLinks = ArrayPool<Link>.Shared.Rent(newCapacity);
        string[] newStrings = ArrayPool<string>.Shared.Rent(newCapacity);
        newBuckets.AsSpan(0, newCapacity).Clear();
        strings.AsSpan(0, Count).CopyTo(newStrings);
        for (int i = 0; i < Count; i++)
        {
            ref int bucket = ref newBuckets[links[i].Hash & (newCapacity - 1)];
            newLinks[i] = new Link { Hash = links[i].Hash, Next = bucket };
            bucket = i + 1;
        }

        ReturnArrays();
        buckets = newBuckets;
        links = newLinks;
        strings = newStrings;
        capacity = newCapacity;
    }

    private void ReturnArrays()
    {
        if (capacity == 0)
            return;

        ArrayPool<int>.Shared.Return(buckets);
        ArrayPool<Link>.Shared.Return(links);
        // The pool must not keep the strings alive.
        strings.AsSpan(0, Count).Clear();
        ArrayPool<string>.Shared.Return(strings);
    }

    private struct Link
    {
        public int Hash;
        public int Next;
    }
}
