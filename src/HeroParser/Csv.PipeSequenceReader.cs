using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser;

public static partial class Csv
{
    /// <summary>
    /// Creates a borrowed CSV reader over a <see cref="PipeReader"/> without copying each row.
    /// </summary>
    /// <param name="reader">The pipe reader to read from.</param>
    /// <param name="options">Optional parser options.</param>
    /// <returns>
    /// A reader whose <see cref="CsvPipeSequenceReader.Current"/> row is backed by the underlying
    /// <see cref="ReadOnlySequence{T}"/> and is only valid until the next <c>MoveNextAsync</c> call.
    /// </returns>
    public static CsvPipeSequenceReader CreatePipeSequenceReader(
        PipeReader reader,
        CsvReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= CsvReadOptions.Default;
        options.Validate();
        return new CsvPipeSequenceReader(reader, options);
    }

    internal static bool TryProcessUtf8Bom(ref ReadOnlySequence<byte> buffer, bool isCompleted, ref bool bomProcessed)
    {
        if (bomProcessed)
        {
            return true;
        }

        if (buffer.Length < 3)
        {
            // A live pipe need not wait for three bytes if the available prefix
            // already rules out a BOM. Only EF and EF BB remain ambiguous.
            if (!buffer.IsEmpty)
            {
                var probe = new SequenceReader<byte>(buffer);
                if (probe.TryRead(out byte firstByte) &&
                    (firstByte != 0xEF || (probe.TryPeek(out byte secondByte) && secondByte != 0xBB)))
                {
                    bomProcessed = true;
                    return true;
                }
            }

            if (!isCompleted)
            {
                return false;
            }

            bomProcessed = true;
            return true;
        }

        Span<byte> prefix = stackalloc byte[3];
        buffer.Slice(0, 3).CopyTo(prefix);
        if (prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF)
        {
            buffer = buffer.Slice(3);
        }

        bomProcessed = true;
        return true;
    }

    internal static int CountNewlines(ReadOnlySequence<byte> sequence)
    {
        int count = 0;
        bool previousWasCr = false;

        foreach (var segment in sequence)
        {
            var span = segment.Span;
            if (span.IsEmpty)
            {
                // Empty sequence segments must not break a CRLF pair between non-empty segments.
                continue;
            }

            int start = 0;

            if (previousWasCr)
            {
                if (!span.IsEmpty && span[0] == (byte)'\n')
                {
                    start = 1;
                }

                previousWasCr = false;
            }

            for (int i = start; i < span.Length; i++)
            {
                if (span[i] == (byte)'\n')
                {
                    count++;
                }
                else if (span[i] == (byte)'\r')
                {
                    count++;
                    if (i + 1 < span.Length && span[i + 1] == (byte)'\n')
                    {
                        i++;
                    }
                    else if (i + 1 == span.Length)
                    {
                        previousWasCr = true;
                    }
                }
            }
        }

        return count;
    }

    internal static bool IsLineTerminated(ReadOnlySpan<byte> span, int consumed)
    {
        if ((uint)(consumed - 1) >= (uint)span.Length)
        {
            return false;
        }

        byte last = span[consumed - 1];
        return last is (byte)'\n' or (byte)'\r';
    }

    internal static int ParsePipeSequenceRow(
        ReadOnlySequence<byte> rowData,
        CsvReadOptions options,
        int rowNumber,
        byte quote,
        byte? escape,
        Span<int> columnEnds)
    {
        if (rowData.IsEmpty)
        {
            return 0;
        }

        if (rowData.IsSingleSegment)
        {
            var parseResult = new CsvRowParser(options).ParseRow<byte, NoTrackLineNumbers>(
                rowData.FirstSpan,
                columnEnds);

            return parseResult.ColumnCount;
        }

        const byte space = (byte)' ';
        const byte tab = (byte)'\t';
        byte delimiter = (byte)options.Delimiter;
        bool enableQuotes = options.EnableQuotedFields;

        if (options.CommentCharacter is { } commentChar)
        {
            var commentReader = new SequenceReader<byte>(rowData);
            while (commentReader.TryRead(out byte value))
            {
                if (value == (byte)commentChar)
                {
                    return 0;
                }

                if (value != space && value != tab)
                {
                    break;
                }
            }
        }

        columnEnds[0] = -1;

        var reader = new SequenceReader<byte>(rowData);
        int columnCount = 0;
        int currentStart = 0;
        bool inQuotes = false;
        int quoteStartPosition = -1;

        while (reader.TryRead(out byte current))
        {
            int index = checked((int)(reader.Consumed - 1));

            if (escape.HasValue && current == escape.Value && reader.Remaining > 0)
            {
                reader.Advance(1);
                continue;
            }

            if (enableQuotes && current == quote)
            {
                if (inQuotes && reader.TryPeek(out byte next) && next == quote)
                {
                    reader.Advance(1);
                    continue;
                }

                if (!inQuotes)
                {
                    quoteStartPosition = index;
                }

                inQuotes = !inQuotes;
                continue;
            }

            if (enableQuotes && inQuotes && !options.AllowNewlinesInsideQuotes &&
                (current == (byte)'\r' || current == (byte)'\n'))
            {
                throw new CsvException(
                    CsvErrorCode.ParseError,
                    "Newlines inside quoted fields are disabled. Enable AllowNewlinesInsideQuotes to parse them.");
            }

            if (enableQuotes && inQuotes)
            {
                continue;
            }

            if (current == delimiter)
            {
                AppendPipeColumn(index, ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
            }
        }

        if (enableQuotes && inQuotes)
        {
            throw CsvException.UnterminatedQuote(
                "Unterminated quoted field detected while parsing CSV data.",
                rowNumber,
                quoteStartPosition);
        }

        AppendFinalPipeColumn(checked((int)rowData.Length), ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
        return columnCount;
    }

    private static void AppendPipeColumn(
        int delimiterIndex,
        ref int columnCount,
        ref int currentStart,
        Span<int> columnEnds,
        int maxColumns,
        int? maxFieldLength)
    {
        if (columnCount + 1 > maxColumns)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumns,
                $"Row has more than {maxColumns} columns");
        }

        int fieldLength = delimiterIndex - currentStart;
        if (maxFieldLength.HasValue && fieldLength > maxFieldLength.Value)
        {
            throw new CsvException(
                CsvErrorCode.ParseError,
                $"Field length {fieldLength} exceeds maximum allowed length of {maxFieldLength.Value}");
        }

        columnEnds[columnCount + 1] = delimiterIndex;
        columnCount++;
        currentStart = delimiterIndex + 1;
    }

    private static void AppendFinalPipeColumn(
        int rowLength,
        ref int columnCount,
        ref int currentStart,
        Span<int> columnEnds,
        int maxColumns,
        int? maxFieldLength)
    {
        if (columnCount + 1 > maxColumns)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumns,
                $"Row has more than {maxColumns} columns");
        }

        int fieldLength = rowLength - currentStart;
        if (maxFieldLength.HasValue && fieldLength > maxFieldLength.Value)
        {
            throw new CsvException(
                CsvErrorCode.ParseError,
                $"Field length {fieldLength} exceeds maximum allowed length of {maxFieldLength.Value}");
        }

        columnEnds[columnCount + 1] = rowLength;
        columnCount++;
    }
}

/// <summary>
/// Async CSV reader over a <see cref="PipeReader"/> that borrows row data directly from the pipe buffer.
/// </summary>
/// <remarks>
/// The <see cref="Current"/> row is only valid until the next <see cref="MoveNextAsync"/> call.
/// If you need an owning row object that remains valid after advancing, call <see cref="CsvPipeRow.Clone"/>
/// on rows yielded by <see cref="Csv.ReadFromPipeReaderAsync(PipeReader, CsvReadOptions?, CancellationToken)"/>
/// or copy the field values before advancing.
/// </remarks>
public sealed class CsvPipeSequenceReader : IAsyncDisposable
{
    private sealed class MaxInputSizeState
    {
        public long TotalBytesConsumed;
        public long BufferedReadLength;
    }

    private readonly PipeReader reader;
    private readonly CsvReadOptions options;
    private int[] columnEndsBuffer;
    private readonly byte quote;
    private readonly byte? escape;
    private readonly bool enableQuotes;
    private readonly bool trackLineNumbers;
    private readonly int skipRows;
    private readonly int? maxRowSize;
    private readonly CsvRowBatchCursor? cursor;   // scan-ahead over a single-segment buffer; null when the options need the per-row path
    private readonly MaxInputSizeState? maxInputSizeState;
    private PendingRead? pendingRead;

    private bool disposed;
    private bool hasDeferredResult;
    private bool deferredResult;
    private bool deferredFromBatch;
    private int windowConsumed;                   // offset into the buffered first segment the cursor has consumed
    private bool currentFromBatch;
    private CsvBatchRow currentBatchRow;
    private bool bomProcessed;
    private bool hasCurrent;
    private bool hasBufferedRead;
    private bool bufferedIsTrustedMemory;
    private bool bufferedIsCompleted;
    private SequencePosition bufferedExamined;
    private ReadOnlyMemory<byte> bufferedFirstMemory;
    private ReadOnlySequence<byte> bufferedData;
    private ReadOnlySequence<byte> currentRowData;
    private int currentColumnCount;
    private int currentRowNumber;
    private int currentSourceLineNumber;
    private int rowNumber;
    private int sourceLineNumber;
    private int skippedRows;

    internal CsvPipeSequenceReader(PipeReader reader, CsvReadOptions options, int skipRows = 0)
    {
        this.reader = reader;
        this.options = options;
        quote = (byte)options.Quote;
        escape = options.EscapeCharacter is { } escapeChar ? (byte)escapeChar : null;
        enableQuotes = options.EnableQuotedFields;
        trackLineNumbers = options.TrackSourceLineNumbers;
        this.skipRows = skipRows;
        maxRowSize = options.MaxRowSize;
        maxInputSizeState = options.MaxInputSize.HasValue ? new MaxInputSizeState() : null;
        sourceLineNumber = 1;
        cursor = CsvRowBatchCursor.TryCreate(options);
        columnEndsBuffer = cursor is not null
            ? cursor.ScratchEnds
            : ArrayPool<int>.Shared.Rent(CsvRowBatchScanner.MinEndsCapacity(options.MaxColumnCount));
    }

    /// <summary>The current row; valid until the next <see cref="MoveNextAsync"/> call.</summary>
    public CsvPipeSequenceRow Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ThrowIfDisposed();
            if (!hasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            if (currentFromBatch)
            {
                // Batch rows point into the cursor's ends buffer; slice lazily only when Current is accessed.
                var row = currentBatchRow;
                return new CsvPipeSequenceRow(
                    new ReadOnlySequence<byte>(bufferedData.First.Slice(cursor!.WindowBase + row.RowStart, row.Length)),
                    cursor!.EndsOf(row),
                    row.ColumnCount,
                    currentRowNumber,
                    currentSourceLineNumber,
                    options.TrimFields,
                    quote,
                    escape,
                    baseOffset: row.RowStart,
                    parserOptions: options);
            }

            return new CsvPipeSequenceRow(
                currentRowData,
                columnEndsBuffer.AsSpan(0, currentColumnCount + 1),
                currentColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                quote,
                escape,
                baseOffset: 0,
                parserOptions: options);
        }
    }

    /// <summary>
    /// Advances to the next row, reading from the underlying <see cref="PipeReader"/> as needed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        if (disposed)
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(CsvPipeSequenceReader)));

        // Invalidate the borrowed row at the start of every advance attempt,
        // including a call with an already-canceled token.
        hasCurrent = false;
        currentFromBatch = false;

        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<bool>(cancellationToken);

        if (hasDeferredResult)
        {
            hasDeferredResult = false;
            if (deferredResult)
            {
                hasCurrent = true;
                currentFromBatch = deferredFromBatch;
                deferredFromBatch = false;
                return ValueTask.FromResult(true);
            }

            deferredFromBatch = false;
            return ValueTask.FromResult(false);
        }

        if (cursor is not null)
        {
            try
            {
                while (cursor.TryTake(out var batchRow))
                {
                    if (EmitBatchRow(batchRow))
                        return ValueTask.FromResult(true);
                }
            }
            catch (CsvException ex)
            {
                return ValueTask.FromException<bool>(ex);
            }
        }

        return MoveNextSlow(cancellationToken);
    }

    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                if (!hasBufferedRead)
                {
                    ValueTask<ReadResult> readTask = reader.ReadAsync(cancellationToken);
                    if (!readTask.IsCompleted)
                    {
                        return (pendingRead ??= new PendingRead(this)).Start(
                            readTask.ConfigureAwait(false).GetAwaiter(),
                            cancellationToken);
                    }

                    ProcessReadResult(readTask.Result, cancellationToken);
                    if (!hasBufferedRead)
                    {
                        continue;
                    }
                }

                if (TryProcessBuffered(out bool hasRow))
                {
                    return ValueTask.FromResult(hasRow);
                }
            }
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }
    }

    private struct MoveNextSlowScope(CsvPipeSequenceReader owner, CancellationToken cancellationToken) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSlowCore(cancellationToken);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
    {
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.SetException(oce);
        return builder.Task;
    }

    private void ProcessReadResult(ReadResult result, CancellationToken cancellationToken)
    {
        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel this read even when the caller's token is not canceled.
            // Leave buffered bytes both unconsumed and unexamined. Otherwise a caller
            // that catches cancellation cannot resume until the writer appends more data.
            reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (maxInputSizeState is not null)
        {
            long totalSeen = maxInputSizeState.TotalBytesConsumed + result.Buffer.Length;
            if (totalSeen > options.MaxInputSize!.Value)
            {
                reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                options.ValidateInputSize(totalSeen);
            }
        }

        long bufferedReadLength = result.Buffer.Length;
        ReadOnlySequence<byte> readBuffer = result.Buffer;

        bool bomHandled = bomProcessed;
        if (!Csv.TryProcessUtf8Bom(ref readBuffer, result.IsCompleted, ref bomHandled))
        {
            reader.AdvanceTo(readBuffer.Start, readBuffer.End);
            return;
        }

        bomProcessed = bomHandled;
        maxInputSizeState?.BufferedReadLength = bufferedReadLength;

        bufferedFirstMemory = readBuffer.IsSingleSegment ? readBuffer.First : default;
        bufferedIsTrustedMemory = IsTrustedSingleSegment(readBuffer);
        bufferedData = readBuffer;
        bufferedExamined = readBuffer.End;
        bufferedIsCompleted = result.IsCompleted;
        hasBufferedRead = true;
    }

    private static bool IsTrustedSingleSegment(ReadOnlySequence<byte> buffer)
    {
        if (!buffer.IsSingleSegment)
        {
            return false;
        }

        if (!MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(buffer.First, out var manager))
        {
            return true;
        }

        var assembly = manager.GetType().Assembly;
        return assembly == typeof(Pipe).Assembly
            || assembly == typeof(MemoryPool<byte>).Assembly
            || assembly == typeof(byte[]).Assembly;
    }

    private bool TryProcessBuffered(out bool hasRow)
    {
        while (true)
        {
            ReadOnlySequence<byte> buffer = bufferedData;

            if (buffer.IsSingleSegment)
            {
                if (cursor is not null)
                {
                    // Scan-ahead: hand out the pending batch first, then advance the cursor over the
                    // buffered segment. The buffer is never re-sliced while batch rows are pending.
                    if (cursor.TryTake(out var batchRow))
                    {
                        if (EmitBatchRow(batchRow))
                        {
                            hasRow = true;
                            return true;
                        }

                        continue;
                    }

                    ReadOnlySpan<byte> window = buffer.FirstSpan;
                    switch (cursor.Advance(window, ref windowConsumed, window.Length, bufferedIsCompleted, ref sourceLineNumber))
                    {
                        case CsvBatchStep.Continue:
                            bufferedFirstMemory = buffer.First;
                            continue;

                        case CsvBatchStep.RefillNeeded:
                            // A partial row (or nothing) remains: give the consumed prefix back to the pipe and
                            // read more; the partial row is re-scanned from its start with the next buffer.
                            Csv.EnsureRowSize(window.Length - windowConsumed, maxRowSize);
                            ReleaseBufferedRead(buffer.GetPosition(windowConsumed));
                            windowConsumed = 0;
                            hasRow = false;
                            return false;

                        case CsvBatchStep.EndOfInput:
                            ReleaseBufferedRead(buffer.End);
                            windowConsumed = 0;
                            hasRow = false;
                            return true;

                        case CsvBatchStep.ParsePerRow:
                        default:
                            // The per-row parser below takes the row at the current offset.
                            buffer = buffer.Slice(windowConsumed);
                            bufferedData = buffer;
                            windowConsumed = 0;
                            break;
                    }
                }

                ReadOnlySpan<byte> span = buffer.FirstSpan;
                if (span.IsEmpty)
                {
                    bool isCompleted = bufferedIsCompleted;
                    ReleaseBufferedRead(buffer.Start);
                    if (!isCompleted)
                    {
                        hasRow = false;
                        return false;
                    }

                    hasRow = false;
                    return true;
                }

                int rowSourceLineNumber = trackLineNumbers ? sourceLineNumber : 0;
                CsvRowParseResult parseResult;
                try
                {
                    var rowParser = new CsvRowParser(options);
                    parseResult = trackLineNumbers
                        ? rowParser.ParseRow<byte, TrackLineNumbers>(span, columnEndsBuffer)
                        : rowParser.ParseRow<byte, NoTrackLineNumbers>(span, columnEndsBuffer);
                }
                catch (CsvException ex) when (!bufferedIsCompleted && ex.QuoteStartPosition.HasValue)
                {
                    Csv.EnsureRowSize(buffer.Length, maxRowSize);
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                if (parseResult.CharsConsumed == 0)
                {
                    bool isCompleted = bufferedIsCompleted;
                    ReleaseBufferedRead(buffer.Start);
                    if (!isCompleted)
                    {
                        hasRow = false;
                        return false;
                    }

                    hasRow = false;
                    return true;
                }

                Csv.EnsureRowSize(parseResult.RowLength, maxRowSize);
                if (options.CommentCharacter is not null &&
                    parseResult.RowLength == 0 &&
                    parseResult.CharsConsumed > 0 &&
                    !bufferedIsCompleted &&
                    !Csv.IsLineTerminated(span, parseResult.CharsConsumed))
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                if (parseResult.RowLength == span.Length && !bufferedIsCompleted)
                {
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                // The row closed on a CR that is the buffer's last byte: its LF may arrive with the next
                // read, and closing now would turn that LF into a phantom blank line. Read more first.
                if (!bufferedIsCompleted && parseResult.CharsConsumed == span.Length && parseResult.CharsConsumed > parseResult.RowLength && span[^1] == (byte)'\r')
                {
                    Csv.EnsureRowSize(buffer.Length, maxRowSize);
                    ReleaseBufferedRead(buffer.Start);
                    hasRow = false;
                    return false;
                }

                currentRowData = bufferedData.Slice(0, parseResult.RowLength);
                bufferedData = buffer.Slice(parseResult.CharsConsumed);

                if (trackLineNumbers)
                {
                    // Count the consumed record as a whole: the last data byte can be an
                    // escaped CR followed by its LF terminator (one physical CRLF).
                    sourceLineNumber += Csv.CountNewlines(buffer.Slice(0, parseResult.CharsConsumed));
                }

                if (parseResult.RowLength == 0)
                {
                    continue;
                }

                rowNumber++;
                Csv.EnsureRowCount(rowNumber, options.MaxRowCount);

                if (skippedRows < skipRows)
                {
                    skippedRows++;
                    continue;
                }

                currentColumnCount = parseResult.ColumnCount;
                currentRowNumber = rowNumber;
                currentSourceLineNumber = trackLineNumbers ? rowSourceLineNumber : rowNumber;
                hasCurrent = true;
                hasRow = true;
                return true;
            }

            while (true)
            {
                // Preserve the pre-scan view so line tracking can count the entire
                // consumed record, including the terminator, across segment boundaries.
                ReadOnlySequence<byte> rowStartBuffer = buffer;
                ReadOnlySequence<byte> rowData;
                int columnCount;
                int newlineCount;

                if (options.CommentCharacter is null)
                {
                    if (!Csv.TryReadRow(
                        ref buffer,
                        options,
                        quote,
                        escape,
                        enableQuotes,
                        columnEndsBuffer,
                        bufferedIsCompleted,
                        out rowData,
                        out columnCount,
                        out newlineCount))
                    {
                        break;
                    }

                    if (trackLineNumbers && escape.HasValue)
                    {
                        // TryReadRow skips escaped CR/LF while scanning. Count all consumed
                        // bytes together so an escaped CR plus terminating LF is counted once.
                        newlineCount = Csv.CountNewlines(rowStartBuffer.Slice(
                            0, rowStartBuffer.Length - buffer.Length));
                    }
                }
                else
                {
                    if (!Csv.TryReadRow(ref buffer, quote, escape, enableQuotes,
                        (byte)options.CommentCharacter.Value, bufferedIsCompleted, out rowData))
                    {
                        break;
                    }

                    columnCount = Csv.ParsePipeSequenceRow(rowData, options, rowNumber + 1, quote, escape, columnEndsBuffer);
                    // Comments and ordinary rows both count actual physical newlines,
                    // including any CRLF crossing from field data into the terminator.
                    newlineCount = trackLineNumbers
                        ? Csv.CountNewlines(rowStartBuffer.Slice(0, rowStartBuffer.Length - buffer.Length))
                        : 0;
                }

                Csv.EnsureRowSize(rowData.Length, maxRowSize);

                int rowSourceLineNumber = trackLineNumbers ? sourceLineNumber : 0;
                if (trackLineNumbers)
                {
                    sourceLineNumber += newlineCount;
                }

                if (columnCount == 0)
                {
                    continue;
                }

                rowNumber++;
                Csv.EnsureRowCount(rowNumber, options.MaxRowCount);

                if (skippedRows < skipRows)
                {
                    skippedRows++;
                    continue;
                }

                currentRowData = rowData;
                currentColumnCount = columnCount;
                currentRowNumber = rowNumber;
                currentSourceLineNumber = trackLineNumbers ? rowSourceLineNumber : rowNumber;
                hasCurrent = true;
                bufferedData = buffer;
                hasRow = true;
                return true;
            }

            if (!bufferedIsCompleted)
            {
                Csv.EnsureRowSize(buffer.Length, maxRowSize);
                ReleaseBufferedRead(buffer.Start);
                hasRow = false;
                return false;
            }

            if (buffer.Length > 0)
            {
                Csv.EnsureRowSize(buffer.Length, maxRowSize);

                int rowSourceLineNumber = trackLineNumbers ? sourceLineNumber : 0;
                if (trackLineNumbers)
                {
                    sourceLineNumber += Csv.CountNewlines(buffer);
                }

                int columnCount = Csv.ParsePipeSequenceRow(buffer, options, rowNumber + 1, quote, escape, columnEndsBuffer);
                if (columnCount == 0)
                {
                    ReleaseBufferedRead(buffer.End);
                    hasRow = false;
                    return true;
                }

                rowNumber++;
                Csv.EnsureRowCount(rowNumber, options.MaxRowCount);

                if (skippedRows < skipRows)
                {
                    skippedRows++;
                    ReleaseBufferedRead(buffer.End);
                    hasRow = false;
                    return true;
                }

                currentRowData = buffer;
                currentColumnCount = columnCount;
                currentRowNumber = rowNumber;
                currentSourceLineNumber = trackLineNumbers ? rowSourceLineNumber : rowNumber;
                hasCurrent = true;
                bufferedData = buffer.Slice(buffer.Length);
                hasRow = true;
                return true;
            }

            ReleaseBufferedRead(buffer.Start);
            hasRow = false;
            return true;
        }
    }

    private sealed class PendingRead : IValueTaskSource<bool>
    {
        private const int HANDOFF_NONE = 0;
        private const int HANDOFF_REGISTERING = 1;
        private const int HANDOFF_CONTINUE = 2;
        private const int HANDOFF_DONE_RESULT = 3;
        private const int HANDOFF_DONE_EXCEPTION = 4;
        private const int HANDOFF_ABORTED = 5;
        private const int HANDOFF_CALLBACK_ACTIVE = 6;
        private const int HANDOFF_ABORT_REQUESTED = 7;
        private const int HANDOFF_ABORT_DRAINING = 8;

        private static readonly ContextCallback registerInContext = static state =>
        {
            var self = (PendingRead)state!;
            self.readAwaiter.OnCompleted(self.onReadCompleted);
        };

        private readonly CsvPipeSequenceReader owner;
        private readonly Action onReadCompleted;
        private ManualResetValueTaskSourceCore<bool> core;
        private ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter readAwaiter;
        private CancellationToken cancellationToken;
        private ExecutionContext? pendingExecutionContext;
        private bool pendingFlowSuppressed;
        private int handoffState;
        private bool pendingResult;
        private Exception? pendingException;
        private Exception? abortedException;

        public PendingRead(CsvPipeSequenceReader owner)
        {
            this.owner = owner;
            onReadCompleted = OnReadCompleted;
        }

        public ValueTask<bool> Start(
            ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter awaiter,
            CancellationToken cancellationToken)
        {
            core.Reset();
            core.RunContinuationsAsynchronously = false;
            this.cancellationToken = cancellationToken;
            readAwaiter = awaiter;
            pendingExecutionContext = null;
            pendingFlowSuppressed = false;
            abortedException = null;
            Volatile.Write(ref handoffState, HANDOFF_NONE);
            short token = core.Version;
            if (TryRegisterAwaiterLoop(out bool result, out Exception? exception))
            {
                if (exception is not null)
                {
                    CompleteException(exception);
                }
                else
                {
                    CompleteResult(result);
                }
            }

            return new ValueTask<bool>(this, token);
        }

        private bool TryRegisterAwaiterLoop(out bool result, out Exception? exception)
        {
            while (true)
            {
                ExecutionContext? context = pendingExecutionContext;
                bool suppressFlow = pendingFlowSuppressed;
                pendingExecutionContext = null;
                pendingFlowSuppressed = false;
                Volatile.Write(ref handoffState, HANDOFF_REGISTERING);
                try
                {
                    if (context is not null)
                    {
                        ExecutionContext.Run(context, registerInContext, this);
                    }
                    else if (suppressFlow && !ExecutionContext.IsFlowSuppressed())
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            readAwaiter.OnCompleted(onReadCompleted);
                        }
                    }
                    else
                    {
                        readAwaiter.OnCompleted(onReadCompleted);
                    }
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    int failedState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_REGISTERING);
                    if (failedState == HANDOFF_REGISTERING)
                    {
                        try
                        {
                            if (!readAwaiter.IsCompleted)
                            {
                                owner.reader.CancelPendingRead();
                            }

                            if (readAwaiter.IsCompleted)
                            {
                                ReadResult drained = readAwaiter.GetResult();
                                owner.reader.AdvanceTo(drained.Buffer.Start, drained.Buffer.Start);
                            }
                        }
                        catch (Exception drainEx) when (drainEx is not StackOverflowException)
                        {
                            // Ignore drain failure and surface the original OnCompleted registration fault.
                        }

                        readAwaiter = default;
                        owner.pendingRead = null;
                        cancellationToken = default;
                        Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                        result = false;
                        exception = ex;
                        return true;
                    }

                    if (failedState == HANDOFF_CALLBACK_ACTIVE)
                    {
                        abortedException = ex;
                        int activeState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_REQUESTED, HANDOFF_CALLBACK_ACTIVE);
                        if (activeState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            result = false;
                            exception = null;
                            return false;
                        }

                        abortedException = null;
                        failedState = activeState;
                    }

                    Volatile.Write(ref handoffState, HANDOFF_NONE);
                    if (failedState == HANDOFF_CONTINUE)
                    {
                        continue;
                    }

                    readAwaiter = default;
                    cancellationToken = default;
                    if (failedState == HANDOFF_DONE_RESULT)
                    {
                        result = pendingResult;
                        exception = null;
                        return true;
                    }

                    if (failedState == HANDOFF_DONE_EXCEPTION)
                    {
                        exception = pendingException;
                        pendingException = null;
                        result = false;
                        return true;
                    }

                    result = false;
                    exception = ex;
                    return true;
                }

                int state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_REGISTERING);
                if (state == HANDOFF_REGISTERING)
                {
                    result = false;
                    exception = null;
                    return false;
                }

                if (state == HANDOFF_CALLBACK_ACTIVE)
                {
                    state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_CALLBACK_ACTIVE);
                    if (state == HANDOFF_CALLBACK_ACTIVE)
                    {
                        result = false;
                        exception = null;
                        return false;
                    }
                }

                Volatile.Write(ref handoffState, HANDOFF_NONE);
                if (state == HANDOFF_CONTINUE)
                {
                    continue;
                }

                if (state == HANDOFF_DONE_RESULT)
                {
                    result = pendingResult;
                    exception = null;
                    return true;
                }

                if (state == HANDOFF_DONE_EXCEPTION)
                {
                    exception = pendingException;
                    pendingException = null;
                    result = false;
                    return true;
                }

                result = false;
                exception = null;
                return false;
            }
        }

        private void OnReadCompleted()
        {
            var scope = new CallbackScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
        }

        private Exception ConsumeAbortException(bool preserveRowResult = false)
        {
            owner.pendingRead = null;
            if (preserveRowResult)
            {
                owner.hasDeferredResult = true;
                owner.deferredResult = pendingResult;
                owner.deferredFromBatch = owner.currentFromBatch;
            }
            else
            {
                owner.hasDeferredResult = false;
                owner.deferredResult = false;
                owner.deferredFromBatch = false;
            }

            owner.hasCurrent = false;
            owner.currentFromBatch = false;
            readAwaiter = default;
            cancellationToken = default;
            Exception abortEx = abortedException!;
            abortedException = null;
            Volatile.Write(ref handoffState, HANDOFF_ABORTED);
            return abortEx;
        }

        private bool TryBeginAbortDrain(out Exception? abortFailure)
        {
            try
            {
                if (!readAwaiter.IsCompleted)
                {
                    owner.reader.CancelPendingRead();
                }

                if (readAwaiter.IsCompleted)
                {
                    ReadResult drained = readAwaiter.GetResult();
                    owner.reader.AdvanceTo(drained.Buffer.Start, drained.Buffer.Start);
                    abortFailure = ConsumeAbortException();
                    return true;
                }

                readAwaiter.OnCompleted(onReadCompleted);
                abortFailure = null;
                return false;
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_REQUESTED) == HANDOFF_ABORT_REQUESTED)
                {
                    abortFailure = ConsumeAbortException();
                    return true;
                }

                abortFailure = null;
                return false;
            }
        }

        private void OnReadCompletedCore()
        {
            int entryState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CALLBACK_ACTIVE, HANDOFF_REGISTERING);
            if (entryState is HANDOFF_ABORTED or HANDOFF_ABORT_DRAINING)
            {
                return;
            }

            if (entryState == HANDOFF_ABORT_REQUESTED)
            {
                if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_REQUESTED) != HANDOFF_ABORT_REQUESTED)
                {
                    return;
                }

                Exception abortEx;
                try
                {
                    ReadResult drained = readAwaiter.GetResult();
                    owner.reader.AdvanceTo(drained.Buffer.Start, drained.Buffer.Start);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    // Ignore drain failure and surface the original OnCompleted registration fault.
                }
                finally
                {
                    abortEx = ConsumeAbortException();
                }

                CompleteException(abortEx);
                return;
            }

            bool hasResult = false;
            bool completionResult = false;
            bool continueLoop = false;
            Exception? failure = null;
            Exception? abortFailure = null;
            try
            {
                ReadResult result = readAwaiter.GetResult();
                readAwaiter = default;
                if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                {
                    owner.reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                    abortFailure = ConsumeAbortException();
                }
                else
                {
                    owner.ProcessReadResult(result, cancellationToken);

                    while (true)
                    {
                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            abortFailure = ConsumeAbortException();
                            break;
                        }

                        if (owner.hasBufferedRead && owner.TryProcessBuffered(out bool hasRow))
                        {
                            cancellationToken = default;
                            pendingResult = hasRow;
                            int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                            if (previousState == HANDOFF_CALLBACK_ACTIVE)
                            {
                                return;
                            }

                            if (previousState == HANDOFF_ABORT_REQUESTED)
                            {
                                abortFailure = ConsumeAbortException(preserveRowResult: true);
                                break;
                            }

                            hasResult = true;
                            completionResult = hasRow;
                            break;
                        }

                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            abortFailure = ConsumeAbortException();
                            break;
                        }

                        ValueTask<ReadResult> nextRead = owner.reader.ReadAsync(cancellationToken);
                        if (!nextRead.IsCompleted)
                        {
                            readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                            pendingFlowSuppressed = ExecutionContext.IsFlowSuppressed();
                            pendingExecutionContext = pendingFlowSuppressed ? null : ExecutionContext.Capture();
                            int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CONTINUE, HANDOFF_CALLBACK_ACTIVE);
                            if (previousState == HANDOFF_CALLBACK_ACTIVE)
                            {
                                return;
                            }

                            pendingExecutionContext = null;
                            pendingFlowSuppressed = false;
                            if (previousState == HANDOFF_ABORT_REQUESTED)
                            {
                                if (TryBeginAbortDrain(out abortFailure))
                                {
                                    break;
                                }

                                return;
                            }

                            continueLoop = true;
                            break;
                        }

                        ReadResult nextResult = nextRead.Result;
                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            owner.reader.AdvanceTo(nextResult.Buffer.Start, nextResult.Buffer.Start);
                            abortFailure = ConsumeAbortException();
                            break;
                        }

                        owner.ProcessReadResult(nextResult, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                readAwaiter = default;
                cancellationToken = default;
                pendingException = ex;
                int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_EXCEPTION, HANDOFF_CALLBACK_ACTIVE);
                if (previousState == HANDOFF_CALLBACK_ACTIVE)
                {
                    return;
                }

                pendingException = null;
                if (previousState == HANDOFF_ABORT_REQUESTED)
                {
                    abortFailure = ConsumeAbortException();
                }
                else
                {
                    failure = ex;
                }
            }

            if (abortFailure is not null)
            {
                CompleteException(abortFailure);
            }
            else if (continueLoop && TryRegisterAwaiterLoop(out bool loopResult, out Exception? loopFailure))
            {
                if (loopFailure is not null)
                {
                    CompleteException(loopFailure);
                }
                else
                {
                    CompleteResult(loopResult);
                }
            }
            else if (failure is not null)
            {
                CompleteException(failure);
            }
            else if (hasResult)
            {
                CompleteResult(completionResult);
            }
        }

        private void CompleteResult(bool result)
        {
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetResult(result);
        }

        private void CompleteException(Exception exception)
        {
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetException(exception);
        }

        public bool GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => PipeSynchronizationContextContinuation.OnCompleted(ref core, continuation, state, token, flags);

        private struct CallbackScope(PendingRead owner) : IAsyncStateMachine
        {
            public readonly void MoveNext() => owner.OnReadCompletedCore();
            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }
    }

    /// <summary>
    /// Zero-copy fast path for <see cref="CsvPipeRowAsyncEnumerable"/>: when buffered batch rows are ready,
    /// constructs a <see cref="CsvPipeRow"/> that borrows the pipe's <see cref="ReadOnlyMemory{T}"/> and
    /// the cursor's <c>ends</c> array directly without copying bytes or packing headers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMoveNextBorrowedRow(out CsvPipeRow row)
    {
        if (!disposed && !hasDeferredResult && cursor is not null)
        {
            hasCurrent = false;
            currentFromBatch = false;

            while (cursor.TryTake(out var batchRow))
            {
                Csv.EnsureRowSize(batchRow.Length, maxRowSize);

                rowNumber++;
                Csv.EnsureRowCount(rowNumber, options.MaxRowCount);

                if (skippedRows < skipRows)
                {
                    skippedRows++;
                    continue;
                }

                row = new CsvPipeRow(
                    bufferedFirstMemory.Slice(cursor.WindowBase + batchRow.RowStart, batchRow.Length),
                    cursor.ScratchEnds,
                    batchRow.EndsStart,
                    batchRow.RowStart,
                    batchRow.ColumnCount,
                    rowNumber,
                    trackLineNumbers ? batchRow.SourceLine : rowNumber,
                    options.TrimFields,
                    enableQuotes,
                    quote,
                    escape);
                return true;
            }
        }

        row = default;
        return false;
    }

    internal CsvPipeRow CreateBorrowedCurrentRow(ref byte[]? rentedBuffer)
    {
        if (currentFromBatch || bufferedIsTrustedMemory)
        {
            return CreateBorrowedCurrentRowCore(ref rentedBuffer);
        }

        var scope = new CreateRowScope(this, rentedBuffer);
        var builder = AsyncValueTaskMethodBuilder.Create();
        try
        {
            builder.Start(ref scope);
            return scope.Result;
        }
        finally
        {
            rentedBuffer = scope.RentedBuffer;
        }
    }

    private CsvPipeRow CreateBorrowedCurrentRowCore(ref byte[]? rentedBuffer)
    {
        if (currentFromBatch)
        {
            var batchRow = currentBatchRow;
            return new CsvPipeRow(
                bufferedFirstMemory.Slice(cursor!.WindowBase + batchRow.RowStart, batchRow.Length),
                cursor.ScratchEnds,
                batchRow.EndsStart,
                batchRow.RowStart,
                batchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                enableQuotes,
                quote,
                escape);
        }

        if (currentRowData.IsSingleSegment)
        {
            return new CsvPipeRow(
                currentRowData.First,
                columnEndsBuffer,
                endsStart: 0,
                baseOffset: 0,
                currentColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                enableQuotes,
                quote,
                escape);
        }

        int rowLength = checked((int)currentRowData.Length);
        byte[] buffer = rentedBuffer is { Length: var currentLen } && currentLen >= rowLength
            ? rentedBuffer
            : GrowRentedBuffer(ref rentedBuffer, rowLength);
        currentRowData.CopyTo(buffer.AsSpan(0, rowLength));

        return new CsvPipeRow(
            buffer.AsMemory(0, rowLength),
            columnEndsBuffer,
            endsStart: 0,
            baseOffset: 0,
            currentColumnCount,
            currentRowNumber,
            currentSourceLineNumber,
            options.TrimFields,
            enableQuotes,
            quote,
            escape);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] GrowRentedBuffer(ref byte[]? rentedBuffer, int requiredLength)
    {
        byte[] replacement = ArrayPool<byte>.Shared.Rent(Math.Max(requiredLength, 256));
        if (rentedBuffer is { } previous)
        {
            rentedBuffer = null;
            ArrayPool<byte>.Shared.Return(previous, clearArray: false);
        }

        rentedBuffer = replacement;
        return replacement;
    }

    /// <summary>
    /// Makes a row taken from the cursor's batch current, applying the row-size, row-count and skip rules
    /// the per-row path applies. Returns false when the row was skipped.
    /// </summary>
    private bool EmitBatchRow(CsvBatchRow row)
    {
        Csv.EnsureRowSize(row.Length, maxRowSize);

        rowNumber++;
        Csv.EnsureRowCount(rowNumber, options.MaxRowCount);

        if (skippedRows < skipRows)
        {
            skippedRows++;
            return false;
        }

        currentBatchRow = row;
        currentFromBatch = true;
        currentColumnCount = row.ColumnCount;
        currentRowNumber = rowNumber;
        currentSourceLineNumber = trackLineNumbers ? row.SourceLine : rowNumber;
        hasCurrent = true;
        return true;
    }

    /// <summary>
    /// Completes the underlying <see cref="PipeReader"/> and releases pooled buffers.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return default;
        }

        disposed = true;
        hasDeferredResult = false;
        deferredResult = false;
        deferredFromBatch = false;
        var scope = new DisposeScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeCore()
    {
        try
        {
            ExceptionDispatchInfo? releaseFailure = null;
            if (hasBufferedRead)
            {
                try
                {
                    ReleaseBufferedRead(bufferedData.Start);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    releaseFailure = ExceptionDispatchInfo.Capture(ex);
                }
            }

            ValueTask completeTask = reader.CompleteAsync();
            if (completeTask.IsCompleted)
            {
                completeTask.GetAwaiter().GetResult();
                releaseFailure?.Throw();
                return default;
            }

            return DisposeSlowAsync(completeTask, releaseFailure);
        }
        catch (OperationCanceledException oce)
        {
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.SetException(oce);
            return builder.Task;
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException(ex);
        }
        finally
        {
            cursor?.Dispose();
            if (cursor is null && columnEndsBuffer is { } rentedEnds)
            {
                columnEndsBuffer = null!;
                ArrayPool<int>.Shared.Return(rentedEnds, clearArray: false);
            }
        }
    }

    private static async ValueTask DisposeSlowAsync(ValueTask completeTask, ExceptionDispatchInfo? releaseFailure)
    {
        await completeTask.ConfigureAwait(false);
        releaseFailure?.Throw();
    }

    private struct CreateRowScope(CsvPipeSequenceReader owner, byte[]? rentedBuffer) : IAsyncStateMachine
    {
        public byte[]? RentedBuffer = rentedBuffer;
        public CsvPipeRow Result;

        public void MoveNext() => Result = owner.CreateBorrowedCurrentRowCore(ref RentedBuffer);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private struct DisposeScope(CsvPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private void ReleaseBufferedRead(SequencePosition consumed)
    {
        if (!hasBufferedRead)
        {
            return;
        }

        if (maxInputSizeState is not null)
        {
            long remaining = bufferedData.Slice(consumed).Length;
            maxInputSizeState.TotalBytesConsumed += maxInputSizeState.BufferedReadLength - remaining;
            maxInputSizeState.BufferedReadLength = 0;
        }

        SequencePosition examined = bufferedExamined;
        hasBufferedRead = false;
        bufferedIsTrustedMemory = false;
        bufferedIsCompleted = false;
        bufferedFirstMemory = default;
        bufferedData = default;
        bufferedExamined = default;
        reader.AdvanceTo(consumed, examined);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(CsvPipeSequenceReader));
        }
    }
}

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
        CsvReadOptions? parserOptions = null)
    {
        this.data = data;
        this.columnEnds = columnEnds;
        this.columnCount = columnCount;
        this.trimFields = trimFields;
        this.quote = quote;
        this.escape = escape;
        this.baseOffset = baseOffset;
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
    public ReadOnlySequence<byte> RawRecord => data;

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

            long start = columnEnds[index] + 1L - baseOffset;
            long end = columnEnds[index + 1] - (long)baseOffset;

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
            row = CreateContiguousRow(data.FirstSpan);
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
        int rowLength = checked((int)data.Length);
        byte[] dataCopy = GC.AllocateUninitializedArray<byte>(rowLength);
        if (data.IsSingleSegment)
        {
            data.FirstSpan.CopyTo(dataCopy);
        }
        else
        {
            data.CopyTo(dataCopy);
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
