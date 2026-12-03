using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;
using System.Globalization;

namespace HeroParser;

/// <summary>
/// Represents a single CSV row parsed from a <see cref="PipeReader"/>.
/// </summary>
/// <remarks>
/// Provides column access as UTF-8 byte spans. Column values include quote characters
/// which can be stripped using <see cref="CsvPipeColumn.ToUnquotedString"/>.
/// Rows yielded by <see cref="Csv.ReadFromPipeReaderAsync(PipeReader, CsvReadOptions?, CancellationToken)"/>
/// borrow the active pipe/pooled buffer directly and are valid only until the next <c>MoveNextAsync</c> call or
/// enumerator disposal; call <see cref="Clone"/> to retain an independent copy beyond the current iteration.
/// </remarks>
public readonly struct CsvPipeRow
{
    private const int BYTE_PACKED_ROW_LENGTH_MAX = byte.MaxValue - 1;
    private const int UINT16_PACKED_ROW_LENGTH_MAX = ushort.MaxValue - 1;
    private const byte FLAG_TRIM_FIELDS = 1 << 0;
    private const byte FLAG_ENABLE_QUOTES = 1 << 1;
    private const byte FLAG_HAS_ESCAPE = 1 << 2;

    private readonly ReadOnlyMemory<byte> data;
    private readonly int[]? columnEnds;
    private readonly int endsStart;
    private readonly int baseOffset;
    private readonly int columnCount;
    private readonly byte flags;
    private readonly byte quote;
    private readonly byte escapeByte;

    /// <summary>
    /// Gets the 1-based row number.
    /// </summary>
    public int RowNumber { get; }

    /// <summary>
    /// Gets the 1-based physical line where this row starts when
    /// <see cref="CsvReadOptions.TrackSourceLineNumbers"/> is enabled;
    /// otherwise gets the 1-based logical row number.
    /// </summary>
    public int SourceLineNumber { get; }

    /// <summary>
    /// Gets the number of columns in this row.
    /// </summary>
    public int ColumnCount => columnCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPipeRow(
        ReadOnlyMemory<byte> data,
        int[] columnEnds,
        int endsStart,
        int baseOffset,
        int columnCount,
        int rowNumber,
        int sourceLineNumber,
        bool trimFields,
        bool enableQuotedFields,
        byte quote,
        byte? escape)
    {
        this.data = data;
        this.columnEnds = columnEnds;
        this.endsStart = endsStart;
        this.baseOffset = baseOffset;
        this.columnCount = columnCount;
        byte packedFlags = 0;
        if (trimFields) packedFlags |= FLAG_TRIM_FIELDS;
        if (enableQuotedFields) packedFlags |= FLAG_ENABLE_QUOTES;
        if (escape.HasValue) packedFlags |= FLAG_HAS_ESCAPE;
        flags = packedFlags;
        this.quote = quote;
        escapeByte = escape.GetValueOrDefault();
        RowNumber = rowNumber;
        SourceLineNumber = sourceLineNumber;
    }

    private CsvPipeRow(
        ReadOnlyMemory<byte> data,
        int[]? columnEnds,
        int endsStart,
        int baseOffset,
        int columnCount,
        int rowNumber,
        int sourceLineNumber,
        byte flags,
        byte quote,
        byte escapeByte)
    {
        this.data = data;
        this.columnEnds = columnEnds;
        this.endsStart = endsStart;
        this.baseOffset = baseOffset;
        this.columnCount = columnCount;
        this.flags = flags;
        this.quote = quote;
        this.escapeByte = escapeByte;
        RowNumber = rowNumber;
        SourceLineNumber = sourceLineNumber;
    }

    /// <summary>
    /// Gets the column at the specified index.
    /// </summary>
    /// <param name="index">The zero-based column index.</param>
    /// <returns>The column value as a <see cref="CsvPipeColumn"/>.</returns>
    public CsvPipeColumn this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)columnCount)
                throw new IndexOutOfRangeException($"Column index {index} is out of range. Row has {columnCount} columns.");

            int start;
            int end;
            int dataOffset;
            if (columnEnds is { } ends)
            {
                int offset = endsStart + index;
                start = ends[offset] + 1 - baseOffset;
                end = ends[offset + 1] - baseOffset;
                dataOffset = 0;
            }
            else
            {
                dataOffset = endsStart;
                ReadOnlySpan<byte> packedSpan = data.Span;
                start = ReadPackedColumnEnd(packedSpan, baseOffset, index) + 1;
                end = ReadPackedColumnEnd(packedSpan, baseOffset, index + 1);
            }

            if ((flags & FLAG_TRIM_FIELDS) != 0)
            {
                (start, end) = TrimBounds(data.Span[dataOffset..], start, end);
            }

            byte? escape = (flags & FLAG_HAS_ESCAPE) != 0 ? escapeByte : null;
            return new CsvPipeColumn(data[(dataOffset + start)..(dataOffset + end)], quote, escape, (flags & FLAG_ENABLE_QUOTES) != 0);
        }
    }

    private (int start, int end) TrimBounds(ReadOnlySpan<byte> rowSpan, int start, int end)
    {
        const byte space = (byte)' ';
        const byte tab = (byte)'\t';

        if (end - start >= 2 && rowSpan[start] == quote && rowSpan[end - 1] == quote)
        {
            return (start, end);
        }

        while (start < end && (rowSpan[start] == space || rowSpan[start] == tab))
        {
            start++;
        }

        while (end > start && (rowSpan[end - 1] == space || rowSpan[end - 1] == tab))
        {
            end--;
        }

        return (start, end);
    }

    /// <summary>
    /// Creates an independent copy of this row whose memory remains valid after the enumerator advances or is disposed.
    /// </summary>
    /// <returns>A detached <see cref="CsvPipeRow"/> owning its own backing buffer.</returns>
    public CsvPipeRow Clone()
    {
        if (columnEnds is not { } ends)
        {
            return data.IsEmpty ? default : this;
        }

        int rowLength = data.Length;
        int headerElementSize = GetHeaderElementSize(rowLength);
        int endsCount = columnCount + 1;
        int headerBytes = checked(endsCount * headerElementSize);
        byte[] packed = GC.AllocateUninitializedArray<byte>(checked(headerBytes + rowLength));

        switch (headerElementSize)
        {
            case 1:
                for (int i = 0; i < endsCount; i++)
                {
                    packed[i] = (byte)(ends[endsStart + i] - baseOffset + 1);
                }

                break;
            case 2:
                for (int i = 0; i < endsCount; i++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(
                        packed.AsSpan(i * sizeof(ushort), sizeof(ushort)),
                        (ushort)(ends[endsStart + i] - baseOffset + 1));
                }

                break;
            default:
                for (int i = 0; i < endsCount; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(
                        packed.AsSpan(i * sizeof(int), sizeof(int)),
                        ends[endsStart + i] - baseOffset + 1);
                }

                break;
        }

        data.Span.CopyTo(packed.AsSpan(headerBytes, rowLength));

        return new CsvPipeRow(
            packed,
            columnEnds: null,
            endsStart: headerBytes,
            baseOffset: headerElementSize,
            columnCount,
            RowNumber,
            SourceLineNumber,
            flags,
            quote,
            escapeByte);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPackedColumnEnd(ReadOnlySpan<byte> packed, int headerElementSize, int index)
    {
        int offset = index * headerElementSize;
        return headerElementSize switch
        {
            1 => packed[offset] - 1,
            2 => BinaryPrimitives.ReadUInt16LittleEndian(packed.Slice(offset, sizeof(ushort))) - 1,
            _ => BinaryPrimitives.ReadInt32LittleEndian(packed.Slice(offset, sizeof(int))) - 1
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetHeaderElementSize(int rowLength)
    {
        if (rowLength <= BYTE_PACKED_ROW_LENGTH_MAX)
        {
            return 1;
        }

        if (rowLength <= UINT16_PACKED_ROW_LENGTH_MAX)
        {
            return 2;
        }

        return sizeof(int);
    }
}

/// <summary>
/// Represents a single column value from a <see cref="CsvPipeRow"/>.
/// </summary>
public readonly struct CsvPipeColumn
{
    private readonly ReadOnlyMemory<byte> data;
    private readonly bool enableQuotedFields;
    private readonly byte quote;
    private readonly byte? escape;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPipeColumn(ReadOnlyMemory<byte> data, byte quote, byte? escape, bool enableQuotedFields = true)
    {
        this.data = data;
        this.enableQuotedFields = enableQuotedFields;
        this.quote = quote;
        this.escape = escape;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPipeColumn(byte[] data, int start, int length, byte quote, byte? escape, bool enableQuotedFields = true)
        : this(data.AsMemory(start, length), quote, escape, enableQuotedFields)
    {
    }

    /// <summary>
    /// Gets the raw UTF-8 byte span for this column.
    /// </summary>
    public ReadOnlySpan<byte> Span => data.Span;

    /// <summary>
    /// Converts the column value to a string, stripping quote characters.
    /// </summary>
    public string ToUnquotedString()
        => new CsvPipeColumnText(quote, escape, enableQuotedFields).Decode(Span);

    /// <summary>
    /// Converts the column value to decoded, unquoted text.
    /// </summary>
    public override string ToString()
    {
        return ToUnquotedString();
    }
}
