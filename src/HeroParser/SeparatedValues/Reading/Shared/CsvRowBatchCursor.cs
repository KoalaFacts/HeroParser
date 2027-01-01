using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.SeparatedValues.Reading.Shared;

/// <summary>
/// One scanned row inside a batch: offsets are relative to the window the batch was scanned from.
/// </summary>
internal readonly record struct CsvBatchRow(int RowStart, int RowEnd, int ColumnCount, int EndsStart, int SourceLine)
{
    public int Length => RowEnd - RowStart;
}

/// <summary>What a reader should do next after <see cref="CsvRowBatchCursor.Advance{T}"/>.</summary>
internal enum CsvBatchStep
{
    /// <summary>Progress was made (a batch was scanned, or blank lines consumed); take rows, then call again.</summary>
    Continue,
    /// <summary>The window holds only a partial row and more data may follow: refill, then call again.</summary>
    RefillNeeded,
    /// <summary>The row at the current offset must go through the per-row parser (a limit violation, or the final row without a line ending).</summary>
    ParsePerRow,
    /// <summary>No data remains.</summary>
    EndOfInput
}

/// <summary>
/// Shared scan-ahead cursor for every reading path: owns the pooled batch buffers, runs
/// <see cref="CsvRowBatchScanner"/> over a window, hands rows out one at a time, and drives the
/// batch / refill / fallback protocol so readers keep only their buffer management and row emission.
/// </summary>
/// <remarks>
/// <para>
/// Protocol: a reader first drains pending rows with <see cref="TryTake"/> (the per-row hot path), and
/// only when none are pending calls <see cref="Advance{T}"/> with its buffer, current offset, buffered
/// length and end-of-stream flag, then acts on the returned <see cref="CsvBatchStep"/>. A whole-span
/// reader passes the span, its position, the span length and <c>endOfStream: true</c>; a streaming
/// reader passes its window and refills on <see cref="CsvBatchStep.RefillNeeded"/>. Because rows are
/// drained before <see cref="Advance{T}"/> is entered, a reader never compacts or grows its buffer while
/// batch offsets still point into it.
/// </para>
/// <para>
/// Buffer layout: <c>ends</c> holds absolute column-end offsets, <c>rowStarts</c> the index of each
/// row's sentinel in <c>ends</c> terminated by one extra entry, and <c>sourceLines</c> (line tracking
/// only) the source line each row starts on. See <see cref="CsvRowBatchScanner"/>.
/// </para>
/// <para>
/// This is a class, holding the arrays itself, for the same reason <see cref="PooledColumnEnds"/> is:
/// ref-struct readers are copied by <c>foreach</c> and dispose once per copy. One shared instance with
/// an idempotent <see cref="Dispose"/> keeps the arrays from being returned to the pool twice, which
/// would hand the same array to two owners.
/// </para>
/// </remarks>
internal sealed class CsvRowBatchCursor : IDisposable
{
    private readonly CsvReadOptions options;
    private readonly bool trackLineNumbers;
    private readonly bool quotes;
    private int[]? ends;
    private int[]? rowStarts;
    private int[]? sourceLines;
    private int rowCount;
    private int index;
    private bool plainRows;         // no row of the batch holds a quote character
    private ulong rowFlags;         // the same and the trim setting, as rows store them
    private bool pendingPerRow;     // a flagged row follows the batch and must be parsed per-row once it drains

    private CsvRowBatchCursor(CsvReadOptions options, int endsCapacity)
    {
        this.options = options;
        trackLineNumbers = options.TrackSourceLineNumbers;
        quotes = options.EnableQuotedFields;
        ends = ArrayPool<int>.Shared.Rent(endsCapacity);
        rowStarts = ArrayPool<int>.Shared.Rent(CsvRowBatchScanner.RowStartsCapacity(endsCapacity));
        sourceLines = trackLineNumbers ? ArrayPool<int>.Shared.Rent(rowStarts.Length) : null;
    }

    /// <summary>
    /// Creates a cursor when the options allow scan-ahead (see <see cref="CsvRowBatchScanner.IsSupported"/>),
    /// otherwise <see langword="null"/> so the caller stays on the per-row parser.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static CsvRowBatchCursor? TryCreate(CsvReadOptions options, int endsCapacity = CsvRowBatchScanner.DEFAULT_ENDS_CAPACITY)
    {
        if (!new CsvRowBatchScanner(options).IsSupported())
            return null;

        int capacity = Math.Max(endsCapacity, CsvRowBatchScanner.MinEndsCapacity(options.MaxColumnCount));
        return new CsvRowBatchCursor(options, capacity);
    }

    /// <summary>
    /// Takes the next recorded row; false when the batch is exhausted. This is the per-row hot path, so it
    /// is kept small enough to inline; the one null check reports use after <see cref="Dispose"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryTake(out CsvBatchRow row)
    {
        if (index >= rowCount)
        {
            row = default;
            return false;
        }

        int[]? e = ends;
        if (e is null)
            ThrowDisposed();

        int r = index++;
        int[] starts = rowStarts!;
        int endsStart = starts[r];
        int endsEnd = starts[r + 1];
        int columnCount = endsEnd - endsStart - 1;
        int rowStart = e[endsStart] + 1;
        int rowEnd = e[endsEnd - 1];
        int line = trackLineNumbers ? sourceLines![r] : 0;
        row = new CsvBatchRow(rowStart, rowEnd, columnCount, endsStart, line);
        return true;
    }

    /// <summary>
    /// Drives one step of the protocol over <paramref name="buffer"/>'s window <c>[offset, length)</c>.
    /// Call only when <see cref="TryTake"/> has returned false. Moves <paramref name="offset"/> past
    /// consumed data and, with line tracking, keeps <paramref name="sourceLine"/> at the line of the new
    /// offset.
    /// </summary>
    public CsvBatchStep Advance<T>(ReadOnlySpan<T> buffer, ref int offset, int length, bool endOfStream, ref int sourceLine)
        where T : unmanaged, IEquatable<T>
    {
        RewoundTrailingCr = false;

        if (pendingPerRow)
        {
            // The batch just drained up to a flagged row; the per-row parser reproduces its exception
            // (or, should it parse cleanly after all, yields it) and batching resumes after it.
            pendingPerRow = false;
            return CsvBatchStep.ParsePerRow;
        }

        var window = buffer[offset..length];
        if (window.IsEmpty)
            return endOfStream ? CsvBatchStep.EndOfInput : CsvBatchStep.RefillNeeded;

        int rows = Fill(window, sourceLine, isFinalBlock: endOfStream, out int consumed, out int nextSourceLine, out bool rowFlagged, out bool rewound);
        RewoundTrailingCr = rewound;
        WindowBase = offset;

        // Consume once, whatever was scanned: rows, blank lines, or the prefix before a flagged row.
        // The scanner already stops the consumed prefix at a flagged row's start.
        offset += consumed;
        if (trackLineNumbers)
            sourceLine = nextSourceLine;

        if (rows > 0)
        {
            pendingPerRow = rowFlagged;
            return CsvBatchStep.Continue;
        }

        if (rowFlagged)
            return CsvBatchStep.ParsePerRow;

        if (consumed > 0)
            return CsvBatchStep.Continue; // only blank lines were consumed

        // A trailing row the scanner could not close: partial if more data may follow, otherwise the
        // per-row parser emits it (no line ending) or throws (unterminated quote), exactly as before.
        return endOfStream ? CsvBatchStep.ParsePerRow : CsvBatchStep.RefillNeeded;
    }

    private int Fill<T>(ReadOnlySpan<T> window, int sourceLine, bool isFinalBlock, out int consumed, out int nextSourceLine, out bool rowFlagged, out bool rewoundTrailingCr)
        where T : unmanaged, IEquatable<T>
    {
        Span<int> endsSpan = ends ?? throw new ObjectDisposedException(nameof(CsvRowBatchCursor));
        Span<int> rowStartsSpan = rowStarts;
        Span<int> sourceLinesSpan = sourceLines is { } lines ? lines : default;

        var scanner = new CsvRowBatchScanner(options);
        rowCount = !trackLineNumbers
            ? (quotes
                ? scanner.Scan<T, NoTrackLineNumbers, QuotesEnabled>(window, 0, sourceLine, isFinalBlock, singleRow: false, endsSpan, rowStartsSpan, sourceLinesSpan, out consumed, out nextSourceLine, out int errorRowStart, out rewoundTrailingCr, out bool sawQuote)
                : scanner.Scan<T, NoTrackLineNumbers, QuotesDisabled>(window, 0, sourceLine, isFinalBlock, singleRow: false, endsSpan, rowStartsSpan, sourceLinesSpan, out consumed, out nextSourceLine, out errorRowStart, out rewoundTrailingCr, out sawQuote))
            : (quotes
                ? scanner.Scan<T, TrackLineNumbers, QuotesEnabled>(window, 0, sourceLine, isFinalBlock, singleRow: false, endsSpan, rowStartsSpan, sourceLinesSpan, out consumed, out nextSourceLine, out errorRowStart, out rewoundTrailingCr, out sawQuote)
                : scanner.Scan<T, TrackLineNumbers, QuotesDisabled>(window, 0, sourceLine, isFinalBlock, singleRow: false, endsSpan, rowStartsSpan, sourceLinesSpan, out consumed, out nextSourceLine, out errorRowStart, out rewoundTrailingCr, out sawQuote));

        // Scan-ahead excludes escape characters, so without quotes every field is its own value.
        plainRows = !sawQuote;
        rowFlags = (plainRows ? CsvRow<T>.IS_PLAIN : 0) | (options.TrimFields ? CsvRow<T>.TRIM_FIELDS : 0);
        index = 0;
        rowFlagged = errorRowStart >= 0;
        return rowCount;
    }

    /// <summary>Buffer offset the current batch was scanned from; row starts are relative to it.</summary>
    public int WindowBase { get; private set; }

    /// <summary>Whether the last advance rewound a trailing CR pending a possible LF on refill.</summary>
    internal bool RewoundTrailingCr { get; private set; }

    /// <summary>
    /// Exposes the pooled <c>ends</c> array as scratch space for single-row fallback when the batch is drained.
    /// </summary>
    internal int[] ScratchEnds => ends ?? throw new ObjectDisposedException(nameof(CsvRowBatchCursor));

    /// <summary>
    /// The ends-only column ends of a row taken from the current batch, in window-relative offsets:
    /// the sentinel <c>RowStart - 1</c>, one entry per delimiter, then the row end. Readers that build
    /// their own row type subtract <see cref="CsvBatchRow.RowStart"/> to make them row-relative.
    /// </summary>
    public ReadOnlySpan<int> EndsOf(CsvBatchRow row) => ends.AsSpan(row.EndsStart, row.ColumnCount + 1);

    /// <summary>
    /// Builds the <see cref="CsvRow{T}"/> for a row taken from the current batch. <paramref name="buffer"/>
    /// must be the buffer that was passed to <see cref="Advance{T}"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CsvRow<T> CreateRow<T>(ReadOnlySpan<T> buffer, CsvBatchRow row, int rowNumber, int sourceLineFallback)
        where T : unmanaged, IEquatable<T>
    {
        return new CsvRow<T>(
            buffer.Slice(WindowBase + row.RowStart, row.Length),
            ends.AsSpan(row.EndsStart, row.ColumnCount + 1),
            row.ColumnCount,
            rowNumber,
            trackLineNumbers ? row.SourceLine : sourceLineFallback,
            options.TrimFields,
            baseOffset: row.RowStart,
            parserOptions: options,
            isPlain: plainRows);
    }

    /// <summary>
    /// Hands every pending row of the batch to a reader that steps through them itself with
    /// <see cref="CreateRowAt{T}"/>. Returns their number.
    /// </summary>
    internal int TakeAll()
    {
        int rows = rowCount - index;
        index = rowCount;
        return rows;
    }

    /// <summary>
    /// Builds row <paramref name="r"/> of a batch taken with <see cref="TakeAll"/>. <paramref name="buffer"/>
    /// must be the buffer that was passed to <see cref="Advance{T}"/>. <paramref name="forBinding"/> prepares
    /// the row as <see cref="CsvRow{T}.ForBinding"/> does.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvRow<T> CreateRowAt<T>(ReadOnlySpan<T> buffer, int r, int rowNumber, bool forBinding = false)
        where T : unmanaged, IEquatable<T>
    {
        int[]? e = ends;
        if (e is null)
            ThrowDisposed();

        Debug.Assert((uint)r < (uint)rowCount);
        // The scanner wrote these entries for this batch, so nothing here is checked again for every row.
        ref int starts = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rowStarts!), (nint)(uint)r);
        int endsStart = starts;
        int columnCount = Unsafe.Add(ref starts, 1) - endsStart - 1;
        ref int rowEnds = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(e), (nint)(uint)endsStart);
        int rowStart = rowEnds + 1;
        int length = Unsafe.Add(ref rowEnds, (nint)(uint)columnCount) - rowStart;
        Debug.Assert(length >= 0 && WindowBase + rowStart + length <= buffer.Length);
        ref T line = ref Unsafe.Add(ref MemoryMarshal.GetReference(buffer), (nint)(uint)(WindowBase + rowStart));

        ulong flags = rowFlags;
        if (forBinding && (flags & CsvRow<T>.IS_PLAIN) == 0 && CsvRow<T>.IsPlainLine(MemoryMarshal.CreateReadOnlySpan(ref line, length), options))
            flags |= CsvRow<T>.IS_PLAIN;

        return new CsvRow<T>(ref line, length, ref rowEnds, columnCount, rowNumber,
            trackLineNumbers ? sourceLines![r] : rowNumber, rowStart, options, flags);
    }

    /// <summary>
    /// The rows of a batch taken with <see cref="TakeAll"/> as plain fields. <paramref name="buffer"/> is the start of the
    /// UTF-8 buffer passed to <see cref="Advance{T}"/>. Rows before <paramref name="first"/> can't be read that way: they
    /// are too near the start of the buffer, or the batch needs trimming.
    /// </summary>
    internal CsvPlainRows GetPlainRows(ref byte buffer, int count, out int first)
    {
        first = int.MaxValue;
        // Text that can be part of a number or a date must not be a quote as well.
        if (options.TrimFields || !(plainRows || options.Quote is '"' or '\''))
            return default;

        int[] rows = rowStarts!;
        int[] rowEnds = ends!;
        for (int r = 0; r < count; r++)
        {
            if (WindowBase + rowEnds[rows[r]] + 1 < PlainDigits.LOOK_BEHIND)
                continue;
            first = r;
            break;
        }

        return new CsvPlainRows(
            ref Unsafe.Add(ref buffer, WindowBase), ref MemoryMarshal.GetArrayDataReference(rows),
            ref MemoryMarshal.GetArrayDataReference(rowEnds), plainRows ? -1 : options.Quote);
    }

    /// <summary>
    /// The fields of one row taken from the current batch, under the conditions of <see cref="GetPlainRows"/>.
    /// <paramref name="buffer"/> must be the buffer that was passed to <see cref="Advance{T}"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetPlainFields(byte[] buffer, int rowStart, int endsStart, out CsvPlainFields fields, out int quote)
    {
        quote = plainRows ? -1 : options.Quote;
        if (WindowBase + rowStart < PlainDigits.LOOK_BEHIND || options.TrimFields || quote is not (-1 or '"' or '\''))
        {
            fields = default;
            return false;
        }

        fields = new CsvPlainFields(
            ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), WindowBase),
            ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(ends!), (nint)(uint)endsStart));
        return true;
    }

    /// <summary>Whether the arrays went back to the pool.</summary>
    internal bool IsDisposed => ends is null;

    /// <summary>Returns the pooled arrays; safe to call more than once.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Dispose()
    {
        var e = ends;
        if (e is null)
            return;

        ends = null;
        ArrayPool<int>.Shared.Return(e);

        if (rowStarts is { } starts)
        {
            rowStarts = null;
            ArrayPool<int>.Shared.Return(starts);
        }

        if (sourceLines is { } lines)
        {
            sourceLines = null;
            ArrayPool<int>.Shared.Return(lines);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(CsvRowBatchCursor));
}
