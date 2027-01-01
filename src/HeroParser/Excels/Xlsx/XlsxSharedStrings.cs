using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// The shared string table (xl/sharedStrings.xml) of an .xlsx file, kept as UTF-8. Strings are created on first use.
/// </summary>
internal sealed class XlsxSharedStrings : IDisposable
{
    // Cap for the pre-allocation capacity derived from the attacker-controlled `uniqueCount`
    // attribute. Excel's own limit on distinct strings per workbook is well below this; values
    // above the cap let the list grow naturally instead of pre-reserving gigabytes.
    private const int MAX_PREALLOCATED_CAPACITY = 65_536;

    private readonly XlsxByteBuffer text = new(4096);
    // End offset of each string in the text.
    private int[] ends = [];
    private string?[] strings = [];

    private XlsxSharedStrings()
    {
    }

    /// <summary>Creates an empty shared strings instance.</summary>
    public static XlsxSharedStrings Empty => new();

    /// <summary>Number of shared strings.</summary>
    public int Count { get; private set; }

    /// <summary>Gets the shared string at the specified index. Every call returns the same instance.</summary>
    public string this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            if (strings.Length < Count)
            {
                strings = ArrayPool<string?>.Shared.Rent(Count);
                // Other users of the pool may have left strings behind.
                Array.Clear(strings);
            }
            return strings[index] ??= Encoding.UTF8.GetString(GetUtf8(index));
        }
    }

    /// <summary>Gets the UTF-8 text of the shared string at the specified index.</summary>
    public ReadOnlySpan<byte> GetUtf8(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
        int start = index == 0 ? 0 : ends[index - 1];
        return text.Written[start..ends[index]];
    }

    /// <summary>Returns the strings as a read-only list.</summary>
    public IReadOnlyList<string> ToList()
    {
        var result = new string[Count];
        for (int i = 0; i < result.Length; i++)
            result[i] = this[i];
        return result;
    }

    /// <summary>Parses the shared string table from the given stream.</summary>
    public static XlsxSharedStrings Parse(Stream stream)
    {
        using var reader = new XlsxXmlReader(stream, XlsxXml.MAX_CHARACTERS_IN_DOCUMENT);
        var result = new XlsxSharedStrings();

        while (reader.ReadTag())
        {
            if (!reader.IsStart)
                continue;

            if (reader.LocalName.SequenceEqual("si"u8))
            {
                ReadStringItem(reader, result.text);
                result.EndString();
            }
            else if (reader.LocalName.SequenceEqual("sst"u8)
                && reader.TryGetAttribute("uniqueCount"u8, out var uniqueCount)
                && Utf8Parser.TryParse(uniqueCount, out int count, out int consumed) && consumed == uniqueCount.Length && count > 0)
            {
                result.EnsureCapacity(Math.Min(count, MAX_PREALLOCATED_CAPACITY));
            }
        }

        return result;
    }

    /// <summary>Returns the pooled buffers. The table is empty afterwards.</summary>
    public void Dispose()
    {
        if (strings.Length > 0)
            ArrayPool<string?>.Shared.Return(strings, clearArray: true);
        strings = [];
        ReplaceEnds([]);
        Count = 0;
        text.Dispose();
    }

    private void EndString()
    {
        if (Count == ends.Length)
            EnsureCapacity(Math.Max(64, checked(Count * 2)));
        ends[Count++] = text.Length;
    }

    private void EnsureCapacity(int capacity)
    {
        if (ends.Length >= capacity)
            return;

        int[] larger = ArrayPool<int>.Shared.Rent(capacity);
        ends.AsSpan(0, Count).CopyTo(larger);
        ReplaceEnds(larger);
    }

    private void ReplaceEnds(int[] replacement)
    {
        if (ends.Length > 0)
            ArrayPool<int>.Shared.Return(ends);
        ends = replacement;
    }

    // A string item holds one <t>, or one per rich text run.
    private static void ReadStringItem(XlsxXmlReader reader, XlsxByteBuffer text)
    {
        if (reader.IsEmptyElement)
            return;

        int depth = reader.Depth;
        while (reader.ReadTag() && reader.Depth >= depth)
        {
            if (reader.IsStart && !reader.IsEmptyElement && reader.LocalName.SequenceEqual("t"u8))
                reader.ReadText(text);
        }
    }
}
