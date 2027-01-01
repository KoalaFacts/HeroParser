using System.Runtime.CompilerServices;
using HeroParser.Internal;

namespace HeroParser.FixedWidths;

/// <summary>
/// A ref struct reader that iterates over fixed-width records in a character span.
/// </summary>
/// <remarks>
/// By default, records are delimited by newlines. When <see cref="FixedWidthReadOptions.RecordLength"/>
/// is specified, records are read as fixed-length blocks instead.
/// </remarks>
public ref struct FixedWidthCharSpanReader
{
    private readonly FixedWidthReadOptions options;
    // Gives the text block by block; null when chars holds all of it.
    private readonly PooledText? source;
    private ReadOnlySpan<char> chars;
    private int position;
    private int recordCount;
    private int sourceLineNumber;
    private bool previousRecordEndedWithCr;

    /// <summary>
    /// Initializes a new instance of the <see cref="FixedWidthCharSpanReader"/> struct.
    /// </summary>
    /// <param name="chars">The character span containing fixed-width data.</param>
    /// <param name="options">Parser options.</param>
    /// <remarks>
    /// This constructor is internal to ensure proper initialization through factory methods.
    /// Use <see cref="FixedWidth.ReadFromText"/>, <see cref="FixedWidth.ReadFromCharSpan"/>,
    /// <see cref="FixedWidth.ReadFromFile"/>, or <see cref="FixedWidth.ReadFromStream"/> to create instances.
    /// </remarks>
    internal FixedWidthCharSpanReader(ReadOnlySpan<char> chars, FixedWidthReadOptions options)
        : this(chars, source: null, options)
    {
    }

    /// <summary>
    /// Reads from a text that may still have to be loaded. A row is then valid only until the next call of
    /// <see cref="MoveNext"/>, so this is not for readers that are given to callers.
    /// </summary>
    internal FixedWidthCharSpanReader(PooledText source, FixedWidthReadOptions options)
        : this(source.Span, source, options)
    {
    }

    private FixedWidthCharSpanReader(ReadOnlySpan<char> chars, PooledText? source, FixedWidthReadOptions options)
    {
        this.chars = chars;
        this.source = source;
        this.options = options;
        position = 0;
        recordCount = 0;
        sourceLineNumber = options.TrackSourceLineNumbers ? 1 : 0;
        previousRecordEndedWithCr = false;
        Current = default;

        if (source is not null)
            LoadMore();

        // Skip initial rows if configured
        if (options.SkipRows > 0)
        {
            SkipInitialRows(options.SkipRows);
        }

        // Skip header row after any SkipRows (header is not used for binding in fixed-width)
        if (options.HasHeaderRow)
        {
            SkipInitialRows(1);
        }
    }

    private void SkipInitialRows(int rowsToSkip)
    {
        if (options.RecordLength is { } fixedLength)
        {
            SkipInitialFixedLengthRows(rowsToSkip, fixedLength);
            return;
        }

        int skipped = 0;
        while (skipped < rowsToSkip && (position < chars.Length || LoadMore()))
        {
            int lineEnd = FindLineEnd();
            var remaining = chars[position..];

            if (lineEnd == -1)
            {
                // Last line without newline - skip to end
                position = chars.Length;
            }
            else
            {
                // Skip the newline character(s)
                position += lineEnd + 1;
                if (lineEnd < remaining.Length - 1 && remaining[lineEnd] == '\r' && remaining[lineEnd + 1] == '\n')
                {
                    position++;
                }
            }

            if (options.TrackSourceLineNumbers)
                sourceLineNumber++;

            skipped++;
        }
    }

    private void SkipInitialFixedLengthRows(int rowsToSkip, int recordLength)
    {
        int skipped = 0;
        while (skipped < rowsToSkip && (position < chars.Length || LoadMore()))
        {
            if (!HasLength(recordLength))
            {
                position = chars.Length;
                return;
            }

            if (options.TrackSourceLineNumbers)
            {
                sourceLineNumber += new FixedWidthLineScanner().CountNewlines(chars.Slice(position, recordLength), ref previousRecordEndedWithCr);
            }

            position += recordLength;
            skipped++;
        }
    }

    // Loads the next block. The text moves in the buffer, but position still points at the same character.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool LoadMore()
    {
        if (source is null)
            return false;

        bool loaded = source.ReadMore(position);
        chars = source.Span;
        position = 0;
        return loaded;
    }

    private bool HasLength(int length)
    {
        while (length > chars.Length - position)
        {
            if (!LoadMore())
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns the length of the current line, or -1 if no line ending follows. The character after the line ending
    /// is loaded too, if there is one, because it can belong to it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindLineEnd()
    {
        var remaining = chars[position..];
        int lineEnd = new FixedWidthLineScanner().FindLineEnd(remaining);
        return source is null || (lineEnd >= 0 && lineEnd + 1 < remaining.Length)
            ? lineEnd
            : FindLineEndInNextBlocks(lineEnd);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int FindLineEndInNextBlocks(int lineEnd)
    {
        while (lineEnd < 0)
        {
            int scanned = chars.Length - position;
            if (!LoadMore())
                return -1;

            lineEnd = new FixedWidthLineScanner().FindLineEnd(chars[scanned..]);
            if (lineEnd >= 0)
                lineEnd += scanned;
        }

        if (position + lineEnd + 1 == chars.Length)
            LoadMore();
        return lineEnd;
    }

    /// <summary>Gets the current record.</summary>
    public FixedWidthCharSpanRow Current { get; private set; }

    /// <summary>
    /// Estimates the number of rows remaining in the input.
    /// Used for pre-allocating collection capacity.
    /// </summary>
    internal readonly int EstimateRowCount()
    {
        int loaded = chars.Length - position;
        if (loaded <= 0) return 0;

        long remaining = loaded + (source?.EstimateUnreadLength() ?? 0);
        if (options.RecordLength is { } fixedLength)
        {
            // Exact count for fixed-length records
            return (int)Math.Min(remaining / fixedLength, Array.MaxLength);
        }

        int lineEnd = new FixedWidthLineScanner().FindLineEnd(chars[position..]);
        if (lineEnd < 0) return 1;

        // Lines of a fixed-width file have the same length, so the first one gives the count. The minimum keeps
        // a blank first line from asking for one record per character.
        const int minimumLineLength = 16;
        int nextLine = position + lineEnd + 1;
        bool endsWithCrLf = nextLine < chars.Length && chars[nextLine - 1] == '\r' && chars[nextLine] == '\n';
        int lineLength = Math.Max(minimumLineLength, lineEnd + (endsWithCrLf ? 2 : 1));

        // Rounded up, because the last line may have no line ending.
        return (int)Math.Min((remaining + lineLength - 1) / lineLength, Array.MaxLength);
    }

    /// <summary>Returns this instance as an enumerator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly FixedWidthCharSpanReader GetEnumerator() => this;

    /// <summary>
    /// Advances to the next record.
    /// </summary>
    /// <returns><see langword="true"/> if a record was read; <see langword="false"/> if at end of data.</returns>
    public bool MoveNext()
    {
        if (position >= chars.Length && !LoadMore())
            return false;

        if (options.RecordLength is { } fixedLength)
        {
            if (recordCount >= options.MaxRecordCount)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRecords,
                    $"Maximum record count of {options.MaxRecordCount} exceeded.");
            }

            return MoveNextFixedLength(fixedLength);
        }

        return MoveNextLineBased();
    }

    private bool MoveNextFixedLength(int recordLength)
    {
        // Check if we have enough data for another record
        if (!HasLength(recordLength))
        {
            // Handle partial record at end
            if (position < chars.Length)
            {
                var remaining = chars.Length - position;
                throw new FixedWidthException(
                    FixedWidthErrorCode.InvalidRecordLength,
                    $"Expected record length of {recordLength}, but only {remaining} characters remaining.",
                    recordCount + 1);
            }
            return false;
        }

        recordCount++;
        var recordSpan = chars.Slice(position, recordLength);
        Current = new FixedWidthCharSpanRow(recordSpan, recordCount, sourceLineNumber, options);
        position += recordLength;

        // Track newlines within the record for source line tracking
        if (options.TrackSourceLineNumbers)
        {
            sourceLineNumber += new FixedWidthLineScanner().CountNewlines(recordSpan, ref previousRecordEndedWithCr);
        }

        return true;
    }

    private bool MoveNextLineBased()
    {
        while (position < chars.Length || LoadMore())
        {
            int lineEnd = FindLineEnd();
            var remaining = chars[position..];

            ReadOnlySpan<char> line;
            int consumed;

            if (lineEnd == -1)
            {
                // Last line without newline
                line = remaining;
                consumed = remaining.Length;
            }
            else
            {
                line = remaining[..lineEnd];
                // Skip the newline character(s)
                consumed = lineEnd + 1;
                if (lineEnd < remaining.Length - 1 && remaining[lineEnd] == '\r' && remaining[lineEnd + 1] == '\n')
                {
                    consumed++;
                }
            }

            position += consumed;

            // Handle empty lines
            if (line.IsEmpty && options.SkipEmptyLines)
            {
                if (options.TrackSourceLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            // Handle comment lines
            if (options.CommentCharacter is { } commentChar && line.Length > 0 && line[0] == commentChar)
            {
                if (options.TrackSourceLineNumbers)
                    sourceLineNumber++;
                continue;
            }

            // Ignored blank/comment lines do not count against the record limit.
            if (recordCount >= options.MaxRecordCount)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.TooManyRecords,
                    $"Maximum record count of {options.MaxRecordCount} exceeded.");
            }

            recordCount++;
            Current = new FixedWidthCharSpanRow(line, recordCount, sourceLineNumber, options);

            if (options.TrackSourceLineNumbers)
                sourceLineNumber++;

            return true;
        }

        return false;
    }

    /// <summary>Disposes the reader.</summary>
    public readonly void Dispose()
    {
        // No-op for span-based reader
    }
}

