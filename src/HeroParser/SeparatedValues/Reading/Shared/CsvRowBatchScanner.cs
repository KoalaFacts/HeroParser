using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Reading.Shared;

/// <summary>
/// Scan-ahead row scanner for UTF-8 (<see cref="byte"/>) and UTF-16 (<see cref="char"/>) spans. One
/// SIMD pass records the column ends of as many complete rows as fit in a pooled buffer, so the row
/// reader only pays per-row cost for index arithmetic instead of restarting the parser on every row.
/// </summary>
/// <remarks>
/// <para>
/// Layout of the <c>ends</c> buffer: each row occupies a contiguous run
/// <c>[sentinel, delimiter positions..., rowEnd]</c> of absolute offsets, where the sentinel is
/// <c>rowStart - 1</c>. <c>rowStarts[r]</c> is the index of row <c>r</c>'s sentinel and
/// <c>rowStarts[rowCount]</c> terminates the list, so row <c>r</c> has
/// <c>rowStarts[r + 1] - rowStarts[r] - 1</c> columns. This is the ends-only encoding already used by
/// <see cref="Rows.CsvRow{T}"/>, in absolute rather than row-relative coordinates.
/// </para>
/// <para>
/// One generic front end (<c>ScanCore</c>) serves both element types and both vector widths. The
/// width is a type parameter implementing <see cref="ISimdLanes{TVec}"/> with static abstract members,
/// which the JIT resolves at compile time exactly like <c>TQuotePolicy</c>. UTF-16 chunks are packed to
/// bytes with saturation on load, so after the load everything is byte-vector work. The front end
/// reduces every chunk to bit masks (delimiter, line ending, LF, quote) and hands chunks with line
/// endings, or quote activity the inline quoted path cannot take, to one mask-level state machine.
/// Chunks holding nothing but delimiters take a bare append loop on true locals.
/// </para>
/// <para>
/// Error handling is delegated: when the scanner detects a violation (too many columns, oversize
/// field, disallowed newline inside quotes, unterminated quote at end of data) it stops, reports
/// the offending row's start through <c>errorRowStart</c>, and the reader re-parses that row with
/// <see cref="CsvRowParser.ParseRow{T, TTrack, TQuotePolicy}"/>, which throws exactly the exception
/// the per-row path always has.
/// </para>
/// <para>
/// Batch mode requires an ASCII delimiter and quote, no comment or escape character, and an AVX2 or
/// AVX-512BW capable CPU (<see cref="IsSupported"/>). Single-row mode, used by
/// <see cref="CsvRowParser.ParseRow{T, TTrack, TQuotePolicy}"/>, additionally accepts a comment character
/// (<see cref="IsSupportedForRow"/>) because the per-row parser handles comment lines itself. This is the
/// only SIMD CSV front end in the library.
/// </para>
/// </remarks>
internal readonly partial struct CsvRowBatchScanner(CsvReadOptions options)
{
    /// <summary>Default <c>ends</c> capacity: 16 KB of ints, comfortably L1-resident, about 160 rows of 25 columns.</summary>
    internal const int DEFAULT_ENDS_CAPACITY = 4096;

    /// <summary>Largest chunk any width produces (64 bytes or 64 chars).</summary>
    private const int MAX_CHUNK = 64;

    /// <summary>
    /// Writes a chunk can add at worst: one entry per event plus one extra per row close, so
    /// <c>2 * chunk</c>, plus the final row close at end of data. Reserved before every chunk.
    /// </summary>
    private const int CHUNK_RESERVE = (2 * MAX_CHUNK) + 2 + APPEND_BLOCK;

    /// <summary>Entries one append may write past the real count; see <c>AppendDelimiters</c>.</summary>
    private const int APPEND_BLOCK = 8;

    /// <summary>
    /// Smallest <c>ends</c> capacity that guarantees any row within <paramref name="maxColumns"/> fits
    /// in an empty batch: the row's own entries plus the per-chunk reserve.
    /// </summary>
    internal static int MinEndsCapacity(int maxColumns) => maxColumns + 2 + CHUNK_RESERVE;

    /// <summary>Rows have at least two entries each, plus the per-chunk reserve of row closes.</summary>
    internal static int RowStartsCapacity(int endsCapacity) => (endsCapacity / 2) + MAX_CHUNK + 2;

    /// <summary>
    /// Single-row support (the per-row parser): ASCII delimiter and quote (the UTF-16 path packs chars
    /// to bytes with saturation, so a non-ASCII special could alias a saturated char), no escape
    /// character, SIMD on and available. A comment character is fine here because the per-row parser
    /// handles comment lines before it scans.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsSupportedForRow()
    {
        var capabilities = HardwareCapabilities.Current;
        return options.UseSimdIfAvailable
            && options.Delimiter > 0 && options.Delimiter < 0x80
            && options.Quote > 0 && options.Quote < 0x80
            && !options.EscapeCharacter.HasValue
            && (capabilities.Avx512BWIsSupported
                || capabilities.Avx2IsSupported
                || capabilities.AdvSimdIsSupported
                || capabilities.Vector128IsSupported);
    }

    /// <summary>
    /// Batch support (the cursor): <see cref="IsSupportedForRow"/> and no comment character, since a
    /// batch cannot skip comment lines between rows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsSupported() =>
        IsSupportedForRow() && !options.CommentCharacter.HasValue;

    // ---------------------------------------------------------------------------------------------
    // Scan context: everything one scan needs, passed by ref so the mask-level routines take a
    // handful of parameters. The hot loop in ScanCore keeps its own locals (position, endsCount) and
    // only touches the context for state that changes per row.
    // ---------------------------------------------------------------------------------------------

    private ref struct ScanContext<T> where T : unmanaged, IEquatable<T>
    {
        internal ReadOnlySpan<T> Data;
        internal Span<int> Ends;
        internal Span<int> RowStarts;
        internal Span<int> SourceLines;
        internal CsvReadOptions Options;
        internal T Delimiter;
        internal T Quote;
        internal T Lf;
        internal T Cr;

        internal int RowStart;            // absolute start of the row being scanned
        internal int CurRowEndsStart;     // index of the current row's sentinel in Ends
        internal int RowCount;            // complete rows recorded so far
        internal int SourceLine;          // 1-based physical line at the scan position (TrackLineNumbers only)
        internal int CurRowStartLine;     // SourceLine when the current row started
        internal int ErrorRowStart;       // -1, or the start of a row the per-row parser must re-parse
        internal bool InQuotes;
        internal bool SawQuote;           // a quote character was scanned, in a complete row or not
        internal bool PendingCrInQuotes;
        internal bool SkipLeadingLf;      // previous chunk closed a row on a CR whose LF is the next chunk's first element
        internal bool SingleRow;          // stop after the first line terminator (per-row parser mode)
        internal bool Stopped;            // the scan must not continue: an error row, or the single-row stop
    }

    /// <summary>
    /// Scans from <paramref name="start"/> and fills <paramref name="ends"/> / <paramref name="rowStarts"/>
    /// with complete rows. With <paramref name="isFinalBlock"/> true the data ends the input: a trailing
    /// row without a line ending is emitted and an open quote is an error. With it false the data is a
    /// streaming buffer that more data may follow: the trailing row (open quote or not) is left
    /// unconsumed for the next call and <paramref name="nextPosition"/> stops at its start.
    /// With <paramref name="singleRow"/> true the scan stops after the first line terminator, blank line
    /// included; <paramref name="rowStarts"/> then needs two entries and <paramref name="sourceLines"/> one.
    /// </summary>
    /// <returns>The number of complete rows recorded.</returns>
    internal int Scan<T, TTrack, TQuotePolicy>(
        ReadOnlySpan<T> data,
        int start,
        int startSourceLine,
        bool isFinalBlock,
        bool singleRow,
        Span<int> ends,
        Span<int> rowStarts,
        Span<int> sourceLines,
        out int nextPosition,
        out int nextSourceLine,
        out int errorRowStart,
        out bool rewoundTrailingCr,
        out bool sawQuote)
        where T : unmanaged, IEquatable<T>
        where TTrack : struct
        where TQuotePolicy : struct
    {
        rewoundTrailingCr = false;
        var ctx = new ScanContext<T>
        {
            Data = data,
            Ends = ends,
            RowStarts = rowStarts,
            SourceLines = sourceLines,
            Options = options,
            Delimiter = CsvRowParser.CastFromChar<T>(options.Delimiter),
            Quote = CsvRowParser.CastFromChar<T>(options.Quote),
            Lf = CsvRowParser.CastFromChar<T>('\n'),
            Cr = CsvRowParser.CastFromChar<T>('\r'),
            RowStart = start,
            CurRowEndsStart = 0,
            RowCount = 0,
            SourceLine = startSourceLine,
            CurRowStartLine = startSourceLine,
            ErrorRowStart = -1,
            SingleRow = singleRow
        };
        ends[0] = start - 1;
        int endsCount = 1;

        // AVX2 width choice: ScanFast and the quoted path dispatch one chunk at a time, so 64-element
        // pairs halve its per-chunk cost (measured -12% quoted, same runner, AVX-512 disabled). ScanCore's
        // unquoted 4-chunk block already holds four chunks and their line-ending compares; with pairs that is more
        // than the sixteen 256-bit registers and it spilled (+41-49% unquoted), so it keeps single vectors.
        // ARM64 AdvSimd and other 128-bit SIMD targets do the same with four Vector128 or a single one.
        var capabilities = HardwareCapabilities.Current;
        int position = capabilities.Avx512BWIsSupported
            ? ScanCore<T, Vector512<byte>, Avx512Lanes, TTrack, TQuotePolicy>(start, ref ctx, ref endsCount)
            : capabilities.Avx2IsSupported
                ? typeof(TQuotePolicy) == typeof(QuotesEnabled) || CanScanFast<T, TTrack>(ref ctx)
                    ? ScanCore<T, Vector256Pair, Avx2PairLanes, TTrack, TQuotePolicy>(start, ref ctx, ref endsCount)
                    : ScanCore<T, Vector256<byte>, Avx2Lanes, TTrack, TQuotePolicy>(start, ref ctx, ref endsCount)
                : typeof(TQuotePolicy) == typeof(QuotesEnabled) || CanScanFast<T, TTrack>(ref ctx)
                    ? ScanCore<T, Vector128Quad, Vector128QuadLanes, TTrack, TQuotePolicy>(start, ref ctx, ref endsCount)
                    : ScanCore<T, Vector128<byte>, Vector128Lanes, TTrack, TQuotePolicy>(start, ref ctx, ref endsCount);

        if (ctx.ErrorRowStart < 0 && !ctx.Stopped && position < data.Length && ctx.RowCount == 0)
        {
            // The scan stopped on buffer capacity before recording a single row. MinEndsCapacity
            // guarantees any row within MaxColumnCount fits an empty batch, so this row is too wide:
            // hand it to the per-row parser for its TooManyColumns instead of asking for more data.
            ctx.ErrorRowStart = ctx.RowStart;
        }

        bool reachedEnd = ctx.ErrorRowStart < 0 && position >= data.Length;
        if (reachedEnd && !isFinalBlock)
        {
            // A streaming buffer: whatever follows the last line ending is a partial row until more data
            // (or end of stream) says otherwise, so leave it for the next call.
            reachedEnd = false;

            // A CR as the window's last element may be the first half of a CRLF whose LF arrives with the
            // next read. Closing on the CR now would make that LF look like a blank line (and, with line
            // tracking, count a line that does not exist), so rewind to the CR and let the next call see
            // the pair together.
            if (ctx.RowStart == data.Length && data.Length > start && data[^1].Equals(ctx.Cr))
            {
                RewindTrailingCr<T, TTrack>(data.Length - 1, ref ctx);
                rewoundTrailingCr = true;
            }
        }
        else if (reachedEnd)
        {
            if (typeof(TQuotePolicy) == typeof(QuotesEnabled) && ctx.InQuotes)
                ctx.ErrorRowStart = ctx.RowStart;
            else if (ctx.RowStart < data.Length)
                CloseRow<T, TTrack>(data.Length, isCr: false, terminatesLine: false, ref ctx, ref endsCount);
        }

        // Drop a partial row (batch full or error row) so the next call re-scans it from its start.
        rowStarts[ctx.RowCount] = ctx.CurRowEndsStart;

        sawQuote = ctx.SawQuote;
        errorRowStart = ctx.ErrorRowStart;
        if (errorRowStart >= 0)
        {
            nextPosition = errorRowStart;
            nextSourceLine = ctx.CurRowStartLine;
        }
        else if (reachedEnd)
        {
            nextPosition = data.Length;
            nextSourceLine = ctx.SourceLine;
        }
        else
        {
            nextPosition = ctx.RowStart;
            nextSourceLine = ctx.CurRowStartLine;
        }

        return ctx.RowCount;
    }

}
