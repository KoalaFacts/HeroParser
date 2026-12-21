using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser;

/// <summary>
/// Represents a single borrowed CSV row from a <see cref="CsvPipeSequenceReader"/>.
/// </summary>
public readonly ref struct CsvPipeSequenceRow
{
    private readonly CsvReadOptions? parserOptions;
    private readonly ReadOnlySequence<byte> data;
    private readonly ReadOnlySpan<int> columnEnds;
    private readonly int columnCount;
    private readonly bool trimFields;
    private readonly byte quote;
    private readonly byte? escape;
    private readonly int baseOffset;   // subtracted from columnEnds to make them row-relative (batch rows share a window buffer)
    private readonly int dataShift;    // added to columnEnds to index into data (window-backed batch rows vs row-slice rows)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPipeSequenceRow(
        ReadOnlySequence<byte> data,
        ReadOnlySpan<int> columnEnds,
        int columnCount,
        int rowNumber,
        int sourceLineNumber,
        bool trimFields,
        byte quote,
        byte? escape,
        int baseOffset,
        CsvReadOptions? parserOptions = null,
        int dataShift = 0)
    {
        this.data = data;
        this.columnEnds = columnEnds;
        this.columnCount = columnCount;
        this.trimFields = trimFields;
        this.quote = quote;
        this.escape = escape;
        this.baseOffset = baseOffset;
        this.dataShift = dataShift;
        this.parserOptions = parserOptions;
        RowNumber = rowNumber;
        SourceLineNumber = sourceLineNumber;
    }

    /// <summary>Gets the 1-based logical row number.</summary>
    public int RowNumber { get; }

    /// <summary>Gets the 1-based source line number where this row starts.</summary>
    public int SourceLineNumber { get; }

    /// <summary>Gets the number of parsed columns in this row.</summary>
    public int ColumnCount => columnCount;

    /// <summary>Gets the borrowed raw row bytes.</summary>
    public ReadOnlySequence<byte> RawRecord
        => data.Slice(baseOffset + dataShift, columnEnds[columnCount] - baseOffset);

    /// <summary>Gets the column at the specified zero-based index.</summary>
    public CsvPipeSequenceColumn this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)columnCount)
            {
                throw new IndexOutOfRangeException($"Column index {index} is out of range. Row has {columnCount} columns.");
            }

            long start = columnEnds[index] + 1L + dataShift;
            long end = columnEnds[index + 1] + (long)dataShift;

            if (trimFields)
            {
                (start, end) = TrimBounds(start, end);
            }

            return new CsvPipeSequenceColumn(
                data.Slice(start, end - start), quote, escape, parserOptions?.EnableQuotedFields ?? true);
        }
    }

    internal bool TryGetContiguousRow(out CsvRow<byte> row)
    {
        if (data.IsSingleSegment)
        {
            row = CreateContiguousRow(data.FirstSpan.Slice(
                baseOffset + dataShift,
                columnEnds[columnCount] - baseOffset));
            return true;
        }

        row = default;
        return false;
    }

    internal CsvRow<byte> CreateContiguousRow(ReadOnlySpan<byte> contiguousData)
        => new(
            contiguousData,
            columnEnds,
            columnCount,
            RowNumber,
            SourceLineNumber,
            trimFields,
            baseOffset,
            parserOptions);

    internal CsvPipeRow ToOwnedRow()
    {
        ReadOnlySequence<byte> raw = RawRecord;
        int rowLength = checked((int)raw.Length);
        byte[] dataCopy = GC.AllocateUninitializedArray<byte>(rowLength);
        if (raw.IsSingleSegment)
        {
            raw.FirstSpan.CopyTo(dataCopy);
        }
        else
        {
            raw.CopyTo(dataCopy);
        }

        int[] endsCopy = GC.AllocateUninitializedArray<int>(columnCount + 1);
        for (int i = 0; i <= columnCount; i++)
        {
            endsCopy[i] = columnEnds[i] - baseOffset;
        }

        return new CsvPipeRow(
            dataCopy,
            endsCopy,
            endsStart: 0,
            baseOffset: 0,
            columnCount,
            RowNumber,
            SourceLineNumber,
            trimFields,
            parserOptions?.EnableQuotedFields ?? true,
            quote,
            escape);
    }

    private (long start, long end) TrimBounds(long start, long end)
    {
        const byte space = (byte)' ';
        const byte tab = (byte)'\t';

        if (end - start >= 2 &&
            CsvPipeSequenceColumn.GetByteAt(data, start) == quote &&
            CsvPipeSequenceColumn.GetByteAt(data, end - 1) == quote)
        {
            return (start, end);
        }

        while (start < end)
        {
            byte value = CsvPipeSequenceColumn.GetByteAt(data, start);
            if (value != space && value != tab)
            {
                break;
            }

            start++;
        }

        while (end > start)
        {
            byte value = CsvPipeSequenceColumn.GetByteAt(data, end - 1);
            if (value != space && value != tab)
            {
                break;
            }

            end--;
        }

        return (start, end);
    }
}

/// <summary>
/// Represents a single borrowed CSV column from a <see cref="CsvPipeSequenceRow"/>.
/// </summary>
public readonly ref struct CsvPipeSequenceColumn
{
    private readonly ReadOnlySequence<byte> data;
    private readonly byte quote;
    private readonly byte? escape;
    private readonly bool enableQuotedFields;

    internal CsvPipeSequenceColumn(ReadOnlySequence<byte> data, byte quote, byte? escape, bool enableQuotedFields = true)
    {
        this.data = data;
        this.quote = quote;
        this.escape = escape;
        this.enableQuotedFields = enableQuotedFields;
    }

    /// <summary>Gets the length of the column in bytes.</summary>
    public int Length => checked((int)data.Length);

    /// <summary>Gets the borrowed bytes for this column.</summary>
    public ReadOnlySequence<byte> Sequence => data;

    /// <summary>Gets whether the column data is stored in a single contiguous segment.</summary>
    public bool IsSingleSegment => data.IsSingleSegment;

    /// <summary>
    /// Gets the raw column bytes as a span when the column is contiguous.
    /// </summary>
    public ReadOnlySpan<byte> Span
        => data.IsSingleSegment
            ? data.FirstSpan
            : throw new InvalidOperationException("Column data spans multiple segments. Use Sequence, ToArray(), or ToUnquotedString().");

    /// <summary>Copies the column bytes into a new array.</summary>
    public byte[] ToArray() => data.ToArray();

    /// <summary>Copies the column bytes into the destination span.</summary>
    public bool TryCopyTo(Span<byte> destination)
    {
        if (destination.Length < data.Length)
        {
            return false;
        }

        data.CopyTo(destination);
        return true;
    }

    /// <summary>
    /// Decodes the column as UTF-8 text and removes CSV quoting/escaping.
    /// </summary>
    public string ToUnquotedString()
        => new CsvPipeColumnText(quote, escape, enableQuotedFields).Decode(data);

    /// <summary>Returns the decoded, unquoted column text.</summary>
    public override string ToString() => ToUnquotedString();

    internal static byte GetByteAt(ReadOnlySequence<byte> sequence, long index)
        => sequence.Slice(index, 1).FirstSpan[0];
}
