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

public static partial class Csv
{
    /// <summary>
    /// Asynchronously reads CSV rows from a <see cref="PipeReader"/>.
    /// </summary>
    /// <param name="reader">The PipeReader to read from.</param>
    /// <param name="options">Optional parser options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of CSV rows.</returns>
    /// <remarks>
    /// <para>
    /// This method enables efficient CSV parsing from any source that supports
    /// <see cref="System.IO.Pipelines"/> (network sockets, HTTP response bodies, etc.)
    /// without buffering the entire payload in memory.
    /// </para>
    /// <para>
    /// Each row is yielded as soon as a complete row is available from the pipe.
    /// For zero-copy, O(1) low-allocation streaming, the yielded <see cref="CsvPipeRow"/> borrows the active
    /// pipe/pooled buffer directly and is only valid until the next <see cref="IAsyncEnumerator{T}.MoveNextAsync"/>
    /// call or enumerator disposal. Call <see cref="CsvPipeRow.Clone"/> if you need to retain a row past the current iteration.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var pipe = PipeReader.Create(networkStream);
    /// await foreach (var row in Csv.ReadFromPipeReaderAsync(pipe))
    /// {
    ///     Console.WriteLine(row[0].ToString());
    /// }
    /// </code>
    /// </example>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IAsyncEnumerable<CsvPipeRow> ReadFromPipeReaderAsync(
        PipeReader reader,
        CsvReadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= CsvReadOptions.Default;
        options.Validate();
        return new CsvPipeRowAsyncEnumerable(reader, options, cancellationToken);
    }

    /// <summary>
    /// Asynchronously reads CSV rows from a <see cref="PipeReader"/> in synchronous batches.
    /// </summary>
    /// <param name="reader">The PipeReader to read from.</param>
    /// <param name="options">Optional parser options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// An async enumerable of <see cref="CsvPipeRowBlock"/> values, each containing rows already scanned from
    /// one buffered pipe window.
    /// </returns>
    /// <remarks>
    /// <para>
    /// This is the throughput-oriented companion to <see cref="ReadFromPipeReaderAsync(PipeReader, CsvReadOptions?, CancellationToken)"/>.
    /// One asynchronous move returns a block of rows; iterate <see cref="CsvPipeRowBlock.Span"/> synchronously to
    /// avoid a per-row async/lifecycle transition. The rows in a block borrow the active pipe/pooled buffer and
    /// are only valid until the next <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> call or enumerator disposal.
    /// </para>
    /// <para>
    /// The block's row array is rented from <see cref="System.Buffers.ArrayPool{T}"/> and reused by the enumerator;
    /// do not retain a block or its rows beyond the current iteration. Call <see cref="CsvPipeRow.Clone"/> for rows
    /// you need to keep.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IAsyncEnumerable<CsvPipeRowBlock> ReadFromPipeReaderBlocksAsync(
        PipeReader reader,
        CsvReadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= CsvReadOptions.Default;
        options.Validate();
        return new CsvPipeRowBlockAsyncEnumerable(reader, options, cancellationToken);
    }
}

public static partial class Csv
{
    internal static bool TryReadRow(
        ref ReadOnlySequence<byte> buffer,
        CsvReadOptions options,
        byte quote,
        byte? escape,
        bool enableQuotes,
        Span<int> columnEnds,
        bool isCompleted,
        out ReadOnlySequence<byte> rowData,
        out int columnCount,
        out int newlineCount)
        => TryReadRow(
            ref buffer,
            options,
            quote,
            escape,
            enableQuotes,
            columnEnds,
            isCompleted,
            out rowData,
            out columnCount,
            out newlineCount,
            out _);

    internal static bool TryReadRow(
        ref ReadOnlySequence<byte> buffer,
        CsvReadOptions options,
        byte quote,
        byte? escape,
        bool enableQuotes,
        Span<int> columnEnds,
        bool isCompleted,
        out ReadOnlySequence<byte> rowData,
        out int columnCount,
        out int newlineCount,
        out bool pendingTerminalCr)
    {
        const byte lf = (byte)'\n';
        const byte cr = (byte)'\r';
        const byte space = (byte)' ';
        const byte tab = (byte)'\t';

        rowData = default;
        columnCount = 0;
        newlineCount = 0;
        pendingTerminalCr = false;

        var reader = new SequenceReader<byte>(buffer);
        byte delimiter = (byte)options.Delimiter;
        bool inQuotes = false;
        bool skipNext = false;
        bool pendingCrInQuotes = false;
        bool isCommentLine = false;
        byte? commentCharacter = options.CommentCharacter is { } comment ? (byte)comment : null;
        bool commentCandidate = commentCharacter.HasValue;
        int currentStart = 0;

        columnEnds[0] = -1;

        while (reader.Remaining > 0)
        {
            if (!reader.TryRead(out byte current))
                break;

            int index = checked((int)(reader.Consumed - 1));

            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (commentCandidate)
            {
                if (current == space || current == tab)
                {
                    // Still a comment candidate, but whitespace is also part of the raw row.
                }
                else if (commentCharacter.HasValue && current == commentCharacter.Value)
                {
                    isCommentLine = true;
                    continue;
                }
                else
                {
                    commentCandidate = false;
                }
            }

            if (escape.HasValue && current == escape.Value)
            {
                if (reader.Remaining == 0 && !isCompleted)
                {
                    return false;
                }
                if (reader.Remaining > 0)
                {
                    skipNext = true;
                    continue;
                }
            }

            if (isCommentLine)
            {
                if (current == cr)
                {
                    if (reader.Remaining == 0 && !isCompleted)
                    {
                        pendingTerminalCr = true;
                        return false;
                    }
                    long consumed = reader.Consumed;
                    bool hasLf = reader.TryPeek(out byte next) && next == lf;
                    if (hasLf)
                    {
                        reader.Advance(1);
                        consumed++;
                    }

                    rowData = buffer.Slice(0, consumed - (hasLf ? 2 : 1));
                    buffer = buffer.Slice(consumed);
                    columnCount = 0;
                    newlineCount = 1;
                    return true;
                }

                if (current == lf)
                {
                    long consumed = reader.Consumed;
                    rowData = buffer.Slice(0, consumed - 1);
                    buffer = buffer.Slice(consumed);
                    columnCount = 0;
                    newlineCount = 1;
                    return true;
                }

                continue;
            }

            if (enableQuotes && current == quote)
            {
                if (inQuotes)
                {
                    if (reader.Remaining == 0 && !isCompleted)
                    {
                        return false;
                    }
                    if (reader.TryPeek(out byte next) && next == quote)
                    {
                        reader.Advance(1);
                        continue;
                    }
                }

                inQuotes = !inQuotes;
                pendingCrInQuotes = false;
                continue;
            }

            if (enableQuotes && inQuotes && !options.AllowNewlinesInsideQuotes &&
                (current == cr || current == lf))
            {
                throw new CsvException(
                    CsvErrorCode.ParseError,
                    "Newlines inside quoted fields are disabled. Enable AllowNewlinesInsideQuotes to parse them.");
            }

            if (enableQuotes && inQuotes)
            {
                if (pendingCrInQuotes)
                {
                    pendingCrInQuotes = false;
                    if (current == lf)
                    {
                        continue;
                    }
                }

                if (current == cr)
                {
                    newlineCount++;
                    pendingCrInQuotes = true;
                }
                else if (current == lf)
                {
                    newlineCount++;
                }

                continue;
            }

            if (current == delimiter)
            {
                AppendPipeColumn(index, ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
                continue;
            }

            if (current == cr)
            {
                if (reader.Remaining == 0 && !isCompleted)
                {
                    pendingTerminalCr = true;
                    return false;
                }
                long consumed = reader.Consumed;
                bool hasLf = reader.TryPeek(out byte next) && next == lf;
                if (hasLf)
                {
                    reader.Advance(1);
                    consumed++;
                }

                int rowLength = index;
                rowData = buffer.Slice(0, rowLength);
                buffer = buffer.Slice(consumed);
                if (rowLength == 0)
                {
                    columnCount = 0;
                    newlineCount++;
                    return true;
                }

                AppendFinalPipeColumn(rowLength, ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
                newlineCount++;
                return true;
            }

            if (current == lf)
            {
                long consumed = reader.Consumed;
                int rowLength = index;
                rowData = buffer.Slice(0, rowLength);
                buffer = buffer.Slice(consumed);
                if (rowLength == 0)
                {
                    columnCount = 0;
                    newlineCount++;
                    return true;
                }

                AppendFinalPipeColumn(rowLength, ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
                newlineCount++;
                return true;
            }
        }

        return false;
    }

    internal static bool TryReadRow(
        ref ReadOnlySequence<byte> buffer,
        byte quote,
        byte? escape,
        bool enableQuotes,
        byte? commentCharacter,
        bool isCompleted,
        out ReadOnlySequence<byte> rowData)
        => TryReadRow(
            ref buffer,
            quote,
            escape,
            enableQuotes,
            commentCharacter,
            isCompleted,
            out rowData,
            out _);

    internal static bool TryReadRow(
        ref ReadOnlySequence<byte> buffer,
        byte quote,
        byte? escape,
        bool enableQuotes,
        byte? commentCharacter,
        bool isCompleted,
        out ReadOnlySequence<byte> rowData,
        out bool pendingTerminalCr)
    {
        var reader = new SequenceReader<byte>(buffer);
        bool inQuotes = false;
        bool skipNext = false;
        bool commentCandidate = commentCharacter.HasValue;
        bool isCommentLine = false;
        pendingTerminalCr = false;

        while (reader.Remaining > 0)
        {
            if (!reader.TryRead(out byte current))
                break;

            // A comment line ends at its first physical newline. Its content is not CSV:
            // quotes and backslashes must never consume the following data record.
            if (commentCandidate)
            {
                if (current == commentCharacter.GetValueOrDefault())
                {
                    isCommentLine = true;
                    commentCandidate = false;
                    inQuotes = false;
                }
                else if (current != (byte)' ' && current != (byte)'\t')
                {
                    commentCandidate = false;
                }
            }

            if (isCommentLine)
            {
                if (current != (byte)'\r' && current != (byte)'\n')
                    continue;
            }
            else
            {
                if (skipNext)
                {
                    skipNext = false;
                    continue;
                }

                if (escape.HasValue && current == escape.Value)
                {
                    if (reader.Remaining == 0 && !isCompleted)
                    {
                        rowData = default;
                        return false;
                    }
                    if (reader.Remaining > 0)
                    {
                        skipNext = true;
                        continue;
                    }
                }

                if (enableQuotes && current == quote)
                {
                    if (inQuotes)
                    {
                        if (reader.Remaining == 0 && !isCompleted)
                        {
                            rowData = default;
                            return false;
                        }
                        if (reader.TryPeek(out byte next) && next == quote)
                        {
                            reader.Advance(1);
                            continue;
                        }
                    }

                    inQuotes = !inQuotes;
                    continue;
                }
            }

            if (!inQuotes && current == (byte)'\r')
            {
                if (reader.Remaining == 0 && !isCompleted)
                {
                    pendingTerminalCr = true;
                    rowData = default;
                    return false;
                }
                long consumed = reader.Consumed;
                bool hasLf = reader.TryPeek(out byte next) && next == (byte)'\n';
                if (hasLf)
                {
                    reader.Advance(1);
                    consumed++;
                }

                long rowEnd = consumed - (hasLf ? 2 : 1);
                rowData = buffer.Slice(0, rowEnd);
                buffer = buffer.Slice(consumed);
                return true;
            }

            if (!inQuotes && current == (byte)'\n')
            {
                long consumed = reader.Consumed;
                long rowEnd = consumed - 1;
                rowData = buffer.Slice(0, rowEnd);
                buffer = buffer.Slice(consumed);
                return true;
            }
        }

        rowData = default;
        return false;
    }

    internal static void EnsureCanAddRow(int currentRowCount, int maxRowCount)
    {
        if (currentRowCount >= maxRowCount)
        {
            throw new CsvException(
                CsvErrorCode.TooManyRows,
                $"CSV exceeds maximum row limit of {maxRowCount}");
        }
    }

    internal static void EnsureRowCount(int rowNumber, int maxRowCount)
    {
        if (rowNumber > maxRowCount)
        {
            throw new CsvException(
                CsvErrorCode.TooManyRows,
                $"CSV exceeds maximum row limit of {maxRowCount}");
        }
    }

    internal static void EnsureRowSize(long rowSize, int? maxRowSize)
    {
        if (maxRowSize.HasValue && rowSize > maxRowSize.Value)
        {
            throw new CsvException(
                CsvErrorCode.ParseError,
                string.Create(CultureInfo.InvariantCulture, $"Row exceeds maximum size of {maxRowSize.Value:N0} bytes. Ensure rows have proper line endings."));
        }
    }
}
