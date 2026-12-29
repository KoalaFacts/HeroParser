using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Rows;

/// <summary>
/// Enumerates CSV rows from a span without allocating intermediate objects.
/// </summary>
/// <typeparam name="T">The element type: <see cref="char"/> for UTF-16 or <see cref="byte"/> for UTF-8.</typeparam>
/// <remarks>
/// <para>Rows are parsed lazily as <see cref="MoveNext"/> advances.</para>
/// <para>
/// On SIMD-capable hardware the reader scans ahead: one pass records the column ends of a batch of
/// rows into a pooled buffer and <see cref="MoveNext"/> then only advances an index (see
/// <see cref="CsvRowBatchScanner"/>). Configurations the scanner does not cover (comment or escape
/// character, SIMD disabled) parse one row per call.
/// </para>
/// <para>
/// This reader uses pooled buffers per instance to reduce allocations. They are returned to the
/// pool when <see cref="Dispose"/> is called (including by <c>foreach</c>).
/// </para>
/// <para>Uses Ends-only column indexing to minimize memory writes during parsing.</para>
/// </remarks>
public ref struct CsvRowReader<T> where T : unmanaged, IEquatable<T>
{
    private readonly ReadOnlySpan<T> data;
    private readonly CsvReadOptions options;
    private readonly byte[]? ownedBuffer;
    private readonly PooledColumnEnds? columnEndsBuffer;
    private readonly int[] columnEnds;
    private readonly bool trackLineNumbers;
    private readonly bool enableQuotedFields;
    private int position;
    private int rowCount; // rows before the current batch, or all rows so far on the per-row path
    private int batchRow = -1; // current row's index in the batch; -1 when Current's own field holds the row
    private int batchRowCount;
    private int firstPlainRow = int.MaxValue; // the first row of the batch that plainRows can give; the later ones can be given too
    private CsvPlainRows plainRows;
    private bool rowsOverLimit; // the batch holds more rows than MaxRowCount allows
    private int sourceLineNumber; // Track source line number (1-based), only when TrackSourceLineNumbers enabled

    // Shared scan-ahead cursor (null when the per-row path is in use).
    private readonly CsvRowBatchCursor? cursor;

    internal CsvRowReader(ReadOnlySpan<T> data, CsvReadOptions options)
        : this(data, options, CsvRowBatchScanner.DEFAULT_ENDS_CAPACITY, allowBatchScan: true, ownedBuffer: null)
    {
    }

    internal CsvRowReader(ReadOnlySpan<T> data, CsvReadOptions options, byte[]? ownedBuffer)
        : this(data, options, CsvRowBatchScanner.DEFAULT_ENDS_CAPACITY, allowBatchScan: true, ownedBuffer: ownedBuffer)
    {
    }

    internal CsvRowReader(ReadOnlySpan<T> data, CsvReadOptions options, bool allowBatchScan)
        : this(data, options, CsvRowBatchScanner.DEFAULT_ENDS_CAPACITY, allowBatchScan, ownedBuffer: null)
    {
    }

    /// <summary>
    /// Creates a reader with an explicit scan-ahead buffer size. Tests use small capacities to force
    /// batch boundaries; the capacity is raised to the minimum a single row needs.
    /// </summary>
    internal CsvRowReader(ReadOnlySpan<T> data, CsvReadOptions options, int batchEndsCapacity)
        : this(data, options, batchEndsCapacity, allowBatchScan: true, ownedBuffer: null)
    {
    }

    // Setup stays out of the caller: inlined, it used up the JIT's inlining budget for the caller's row loop.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private CsvRowReader(ReadOnlySpan<T> data, CsvReadOptions options, int batchEndsCapacity, bool allowBatchScan, byte[]? ownedBuffer)
    {
        this.data = data;
        this.options = options;
        this.ownedBuffer = ownedBuffer;
        trackLineNumbers = options.TrackSourceLineNumbers;
        enableQuotedFields = options.EnableQuotedFields;
        position = 0;
        rowCount = 0;
        sourceLineNumber = 1; // Start at line 1
        Current = default;
        cursor = allowBatchScan ? CsvRowBatchCursor.TryCreate(options, batchEndsCapacity) : null;
        if (cursor is null)
        {
            // Ends-only storage sized for the scanner's single-row mode (max columns plus its chunk reserve).
            columnEndsBuffer = new PooledColumnEnds(CsvRowBatchScanner.MinEndsCapacity(options.MaxColumnCount));
            columnEnds = columnEndsBuffer.Buffer;
        }
        else
        {
            // Reuse the cursor's drained ends buffer on single-row fallback instead of renting a second array.
            columnEndsBuffer = null;
            columnEnds = cursor.ScratchEnds;
        }
    }

    /// <summary>Gets the current row.</summary>
    /// <remarks>The value is only valid after <see cref="MoveNext"/> returns <see langword="true"/>.</remarks>
    public CsvRow<T> Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => batchRow >= 0
            ? cursor!.CreateRowAt(data, batchRow, rowCount + batchRow + 1)
            : field;
        private set;
    }

    /// <summary>
    /// <see cref="Current"/> prepared with <see cref="CsvRow{T}.ForBinding"/>, built once: copying a row right after
    /// writing its small fields makes the processor wait for those writes.
    /// </summary>
    internal readonly CsvRow<T> CurrentForBinding
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => batchRow >= 0
            ? cursor!.CreateRowAt(data, batchRow, rowCount + batchRow + 1, forBinding: true)
            : Current.ForBinding();
    }

    /// <summary>Gets the fields of the current row when they need no trimming, and the quote character when they can hold it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly bool TryGetPlainFields(out CsvPlainFields fields, out int columnCount, out int quote)
    {
        if (batchRow >= firstPlainRow && !cursor!.IsDisposed)
        {
            fields = plainRows.GetFields(batchRow, out columnCount);
            quote = plainRows.Quote;
            return true;
        }

        fields = default;
        columnCount = 0;
        quote = -1;
        return false;
    }

    internal readonly int RemainingInputLength => data.Length - position;

    /// <summary>Returns this instance so it can be consumed by <c>foreach</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly CsvRowReader<T> GetEnumerator() => this;

    /// <summary>
    /// Advances to the next row in the input span.
    /// </summary>
    /// <returns><see langword="true"/> when another row was parsed; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="CsvException">Thrown when the input violates <see cref="CsvReadOptions"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        // Per-row hot path: step to an already scanned row; Current builds it on demand.
        int next = batchRow + 1;
        if (next < batchRowCount)
        {
            batchRow = next;
            return true;
        }

        return MoveNextSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool MoveNextSlow()
    {
        if (cursor is null)
            return MoveNextPerRow();

        if (rowsOverLimit)
            ThrowTooManyRows();

        rowCount += batchRowCount;
        batchRow = -1;
        batchRowCount = 0;
        firstPlainRow = int.MaxValue;
        while (true)
        {
            switch (cursor.Advance(data, ref position, data.Length, endOfStream: true, ref sourceLineNumber))
            {
                case CsvBatchStep.ParsePerRow:
                    // A flagged row (the per-row parser reproduces its exception) or the final row
                    // without a line ending; either way one per-row step, then batching resumes.
                    return MoveNextPerRow();

                case CsvBatchStep.Continue:
                    int rows = cursor.TakeAll();
                    if (rows == 0)
                        continue;

                    // Rows within the limit are handed out first; the step after them throws.
                    int allowed = options.MaxRowCount - rowCount;
                    if (allowed <= 0)
                        ThrowTooManyRows();

                    rowsOverLimit = rows > allowed;
                    batchRowCount = Math.Min(rows, allowed);
                    batchRow = 0;
                    if (typeof(T) == typeof(byte))
                        plainRows = cursor.GetPlainRows(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(data)), rows, out firstPlainRow);
                    return true;

                case CsvBatchStep.EndOfInput:
                case CsvBatchStep.RefillNeeded: // cannot occur for a final block
                default:
                    return false;
            }
        }
    }

    [DoesNotReturn]
    private readonly void ThrowTooManyRows() => throw new CsvException(
        CsvErrorCode.TooManyRows,
        $"CSV exceeds maximum row limit of {options.MaxRowCount}");

    private bool MoveNextPerRow()
    {
        while (true)
        {
            if (position >= data.Length)
                return false;

            var remaining = data[position..];
            int rowStartLine = trackLineNumbers ? sourceLineNumber : 0; // Only capture when tracking enabled
            var columnEndsSpan = columnEndsBuffer is not null ? columnEndsBuffer.Span : cursor!.ScratchEnds.AsSpan();

            var rowParser = new CsvRowParser(options);
            CsvRowParseResult result = !trackLineNumbers
                ? (enableQuotedFields
                    ? rowParser.ParseRow<T, NoTrackLineNumbers, QuotesEnabled>(remaining, columnEndsSpan)
                    : rowParser.ParseRow<T, NoTrackLineNumbers, QuotesDisabled>(remaining, columnEndsSpan))
                : (enableQuotedFields
                    ? rowParser.ParseRow<T, TrackLineNumbers, QuotesEnabled>(remaining, columnEndsSpan)
                    : rowParser.ParseRow<T, TrackLineNumbers, QuotesDisabled>(remaining, columnEndsSpan));

            if (result.CharsConsumed == 0)
                return false;

            // Update source line number based on newlines encountered (only when tracking enabled)
            if (trackLineNumbers)
                sourceLineNumber += result.NewlineCount;

            var rowData = remaining[..result.RowLength];
            if (rowData.IsEmpty)
            {
                position += result.CharsConsumed;
                continue;
            }

            rowCount++;
            Current = new CsvRow<T>(
                rowData,
                columnEnds,
                result.ColumnCount,
                rowCount,
                trackLineNumbers ? rowStartLine : rowCount, // Use rowCount as fallback when tracking disabled
                options.TrimFields,
                parserOptions: options);

            position += result.CharsConsumed;
            if (rowCount > options.MaxRowCount)
                ThrowTooManyRows();

            return true;
        }
    }

    /// <summary>
    /// Returns pooled buffers for column tracking.
    /// </summary>
    public readonly void Dispose()
    {
        _ = ownedBuffer;
        columnEndsBuffer?.Dispose();
        cursor?.Dispose();
    }
}
