using System.Diagnostics.CodeAnalysis;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading;

public partial class HtbStreamReader
{
    private const int MAX_REMEMBERED_HEADER_BYTES = 4096;

    // Apps usually read many files of one record type, and parsing the header is a large part of reading a small file.
    private static ParsedHeader? lastHeader;

    /// <summary>Uses the schema of the previous file when this file starts with exactly the same header bytes.</summary>
    [MemberNotNullWhen(true, nameof(schema))]
    private bool TryReuseHeader()
    {
        var last = lastHeader;
        if (last is null || !buffer.AsSpan(bufferPos, bufferLen - bufferPos).StartsWith(last.Bytes))
            return false;

        schema = last.Schema;
        bufferPos += last.Bytes.Length;
        headerParsed = true;
        return true;
    }

    /// <summary>Remembers the header that ends at the current position, if it is small and still buffered.</summary>
    private void RememberHeader(long startOffset)
    {
        long length = BytesRead - startOffset;
        if (length <= MAX_REMEMBERED_HEADER_BYTES && length <= bufferPos)
            lastHeader = new ParsedHeader(buffer.AsSpan(bufferPos - (int)length, (int)length).ToArray(), schema!);
    }

    private sealed record ParsedHeader(byte[] Bytes, HtbSchema Schema);
}
