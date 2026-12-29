using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Reading.Shared;

internal readonly partial struct CsvRowBatchScanner
{
    /// <summary>
    /// Undoes the row close performed on the CR at <paramref name="crPosition"/> (the window's last
    /// element) so the scan resumes there. The CR either terminated a recorded row, which is popped, or
    /// a blank line, whose consumption is reverted.
    /// </summary>
    private static void RewindTrailingCr<T, TTrack>(int crPosition, ref ScanContext<T> ctx)
        where T : unmanaged, IEquatable<T>
        where TTrack : struct
    {
        bool recordedRowEndsHere = ctx.RowCount > 0 && ctx.Ends[ctx.CurRowEndsStart - 1] == crPosition;
        if (recordedRowEndsHere)
        {
            ctx.RowCount--;
            ctx.CurRowEndsStart = ctx.RowStarts[ctx.RowCount];
            ctx.RowStart = ctx.Ends[ctx.CurRowEndsStart] + 1;
            if (typeof(TTrack) == typeof(TrackLineNumbers))
            {
                ctx.CurRowStartLine = ctx.SourceLines[ctx.RowCount];
                ctx.SourceLine = ctx.CurRowStartLine;
            }
        }
        else
        {
            ctx.RowStart = crPosition;
            ctx.Ends[ctx.CurRowEndsStart] = crPosition - 1;
            if (typeof(TTrack) == typeof(TrackLineNumbers))
            {
                ctx.SourceLine--;
                ctx.CurRowStartLine = ctx.SourceLine;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // The one vector front end. It owns the hot locals (position, endsCount, the ends span) and only
    // hands off to the state machine for chunks that contain line endings or quote activity.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Loads one chunk at <paramref name="position"/>, packing chars to bytes for UTF-16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TVec Load<T, TVec, TLanes>(ref T dataRef, int position)
        where T : unmanaged
        where TVec : struct
        where TLanes : struct, ISimdLanes<TVec>
    {
        ref T at = ref Unsafe.Add(ref dataRef, position);
        return typeof(T) == typeof(byte)
            ? TLanes.LoadBytes(ref Unsafe.As<T, byte>(ref at))
            : TLanes.LoadChars(ref Unsafe.As<T, short>(ref at));
    }

    private static int ScanCore<T, TVec, TLanes, TTrack, TQuotePolicy>(int start, ref ScanContext<T> ctx, ref int endsCountRef)
        where T : unmanaged, IEquatable<T>
        where TVec : struct
        where TLanes : struct, ISimdLanes<TVec>
        where TTrack : struct
        where TQuotePolicy : struct
    {
        int n = TLanes.Count;
        ref T dataRef = ref MemoryMarshal.GetReference(ctx.Data);
        int length = ctx.Data.Length;
        Span<int> ends = ctx.Ends;
        int endsLength = ends.Length;
        ref int endsBase = ref MemoryMarshal.GetReference(ends);
        // Single-row mode records at most one row, so the per-chunk row-capacity guards never bind.
        int rowStartsLimit = ctx.SingleRow ? int.MaxValue - (4 * MAX_CHUNK) : ctx.RowStarts.Length - 1;
        var delimV = TLanes.Create((byte)ctx.Options.Delimiter);
        var quoteV = TLanes.Create((byte)ctx.Options.Quote);
        var lfV = TLanes.Create((byte)'\n');
        var crV = TLanes.Create((byte)'\r');

        int position = start;
        int endsCount = endsCountRef;

        bool scanFast = CanScanFast<T, TTrack>(ref ctx);

        while (position + n <= length)
        {
            if (scanFast)
            {
                int fastEndsCount = endsCount;
                position = ScanFast<T, TVec, TLanes, TQuotePolicy>(position, ref ctx, ref fastEndsCount);
                endsCount = fastEndsCount;
                if (position + n > length)
                    break;
            }

            if (endsCount + CHUNK_RESERVE > endsLength || ctx.RowCount + n > rowStartsLimit)
                break;

            // Unquoted 4-chunk block: newline-free stretches take the bare path four chunks at a time.
            if (typeof(TQuotePolicy) == typeof(QuotesDisabled) && !scanFast
                && position + (4 * n) <= length
                && endsCount + (4 * CHUNK_RESERVE) <= endsLength
                && ctx.RowCount + (4 * n) <= rowStartsLimit)
            {
                var c0 = Load<T, TVec, TLanes>(ref dataRef, position);
                var c1 = Load<T, TVec, TLanes>(ref dataRef, position + n);
                var c2 = Load<T, TVec, TLanes>(ref dataRef, position + (2 * n));
                var c3 = Load<T, TVec, TLanes>(ref dataRef, position + (3 * n));

                var le0 = TLanes.Or(TLanes.Equals(c0, lfV), TLanes.Equals(c0, crV));
                var le1 = TLanes.Or(TLanes.Equals(c1, lfV), TLanes.Equals(c1, crV));
                var le2 = TLanes.Or(TLanes.Equals(c2, lfV), TLanes.Equals(c2, crV));
                var le3 = TLanes.Or(TLanes.Equals(c3, lfV), TLanes.Equals(c3, crV));

                if (TLanes.Mask(TLanes.Or(TLanes.Or(le0, le1), TLanes.Or(le2, le3))) == 0)
                {
                    endsCount = AppendDelimiters(TLanes.Mask(TLanes.Equals(c0, delimV)), n, position, ref endsBase, endsCount);
                    endsCount = AppendDelimiters(TLanes.Mask(TLanes.Equals(c1, delimV)), n, position + n, ref endsBase, endsCount);
                    endsCount = AppendDelimiters(TLanes.Mask(TLanes.Equals(c2, delimV)), n, position + (2 * n), ref endsBase, endsCount);
                    endsCount = AppendDelimiters(TLanes.Mask(TLanes.Equals(c3, delimV)), n, position + (3 * n), ref endsBase, endsCount);
                    position += 4 * n;
                    continue;
                }

                // A line ending is somewhere in the block: dispatch each chunk in order.
                endsCount = Dispatch<T, TVec, TLanes, TTrack, TQuotePolicy>(c0, le0, delimV, quoteV, lfV, position, ref endsBase, ref ctx, endsCount);
                if (ctx.Stopped) break;
                position += n;
                endsCount = Dispatch<T, TVec, TLanes, TTrack, TQuotePolicy>(c1, le1, delimV, quoteV, lfV, position, ref endsBase, ref ctx, endsCount);
                if (ctx.Stopped) break;
                position += n;
                endsCount = Dispatch<T, TVec, TLanes, TTrack, TQuotePolicy>(c2, le2, delimV, quoteV, lfV, position, ref endsBase, ref ctx, endsCount);
                if (ctx.Stopped) break;
                position += n;
                endsCount = Dispatch<T, TVec, TLanes, TTrack, TQuotePolicy>(c3, le3, delimV, quoteV, lfV, position, ref endsBase, ref ctx, endsCount);
                if (ctx.Stopped) break;
                position += n;
                continue;
            }

            var chunk = Load<T, TVec, TLanes>(ref dataRef, position);
            var le = TLanes.Or(TLanes.Equals(chunk, lfV), TLanes.Equals(chunk, crV));
            endsCount = Dispatch<T, TVec, TLanes, TTrack, TQuotePolicy>(chunk, le, delimV, quoteV, lfV, position, ref endsBase, ref ctx, endsCount);
            if (ctx.Stopped) break;
            position += n;
        }

        if (!ctx.Stopped && position + n > length)
        {
            int tailEndsCount = endsCount;
            position = ScanTail<T, TVec, TLanes, TTrack, TQuotePolicy>(position, ref ctx, ref tailEndsCount);
            endsCount = tailEndsCount;
        }

        endsCountRef = endsCount;
        return position;
    }

    /// <summary>
    /// Processes one chunk: bare delimiter appends when nothing but delimiters is present, the inline
    /// quoted path when quotes appear without unquoted line endings, otherwise the state machine. Returns the
    /// new <c>endsCount</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Dispatch<T, TVec, TLanes, TTrack, TQuotePolicy>(
        TVec chunk,
        TVec lineEndings,
        TVec delimV,
        TVec quoteV,
        TVec lfV,
        int chunkBase,
        ref int endsBase,
        ref ScanContext<T> ctx,
        int endsCount)
        where T : unmanaged, IEquatable<T>
        where TVec : struct
        where TLanes : struct, ISimdLanes<TVec>
        where TTrack : struct
        where TQuotePolicy : struct
    {
        if (typeof(TQuotePolicy) == typeof(QuotesDisabled))
        {
            ulong leDisabled = TLanes.Mask(lineEndings);
            ulong dmDisabled = TLanes.Mask(TLanes.Equals(chunk, delimV));
            if (leDisabled == 0)
                return AppendDelimiters(dmDisabled, TLanes.Count, chunkBase, ref endsBase, endsCount);

            ulong lfm = TLanes.Mask(TLanes.Equals(chunk, lfV));
            return ProcessEventChunk<T, TTrack, TQuotePolicy>(dmDisabled, leDisabled, 0, lfm, chunkBase, TLanes.Count, ref ctx, endsCount);
        }

        ulong lem = TLanes.Mask(lineEndings);
        ulong dm = TLanes.Mask(TLanes.Equals(chunk, delimV));
        ulong qm = TLanes.Mask(TLanes.Equals(chunk, quoteV));
        if ((lem | qm) == 0 && !ctx.InQuotes)
            return AppendDelimiters(dm, TLanes.Count, chunkBase, ref endsBase, endsCount);

        ctx.SawQuote |= qm != 0;
        ulong inQuotes = qm != 0
            ? ComputeInQuotesMask(qm, ctx.InQuotes)
            : (ctx.InQuotes ? ulong.MaxValue : 0ul);

        if (lem == 0 || (typeof(TTrack) == typeof(NoTrackLineNumbers) && (lem & ~inQuotes) == 0 && ctx.Options.AllowNewlinesInsideQuotes))
        {
            if (typeof(TTrack) == typeof(TrackLineNumbers))
                ctx.PendingCrInQuotes = false;
            if ((BitOperations.PopCount(qm) & 1) != 0)
                ctx.InQuotes = !ctx.InQuotes;
            return AppendDelimiters(dm & ~inQuotes, TLanes.Count, chunkBase, ref endsBase, endsCount);
        }

        ulong lfmQuoted = TLanes.Mask(TLanes.Equals(chunk, lfV));
        return ProcessEventChunk<T, TTrack, TQuotePolicy>(dm, lem, qm, lfmQuoted, chunkBase, TLanes.Count, ref ctx, endsCount);
    }

    /// <summary>
    /// Scans the final elements that do not fill a chunk: copies them into a zero-padded stack buffer,
    /// runs the same vector compares as a full chunk, and masks the padding out of the results. Zero
    /// never equals a special (the UTF-16 pack turns padding into 0x00 as well), so the padding cannot
    /// add events. Returns the position reached.
    /// </summary>
    private static int ScanTail<T, TVec, TLanes, TTrack, TQuotePolicy>(int position, ref ScanContext<T> ctx, ref int endsCount)
        where T : unmanaged, IEquatable<T>
        where TVec : struct
        where TLanes : struct, ISimdLanes<TVec>
        where TTrack : struct
        where TQuotePolicy : struct
    {
        ReadOnlySpan<T> data = ctx.Data;
        int tail = data.Length - position;
        if (tail <= 0)
            return position;

        if (endsCount + CHUNK_RESERVE > ctx.Ends.Length || (!ctx.SingleRow && ctx.RowCount + MAX_CHUNK > ctx.RowStarts.Length - 1))
            return position;

        // stackalloc is zero-initialised here (no SkipLocalsInit), so only the tail needs copying.
        Span<T> padded = stackalloc T[MAX_CHUNK];
        data.Slice(position, tail).CopyTo(padded);
        var chunk = Load<T, TVec, TLanes>(ref MemoryMarshal.GetReference(padded), 0);
        ulong valid = (1ul << tail) - 1; // tail < TLanes.Count <= 64

        ulong dm = TLanes.Mask(TLanes.Equals(chunk, TLanes.Create((byte)ctx.Options.Delimiter))) & valid;
        ulong lfm = TLanes.Mask(TLanes.Equals(chunk, TLanes.Create((byte)'\n'))) & valid;
        ulong lem = lfm | (TLanes.Mask(TLanes.Equals(chunk, TLanes.Create((byte)'\r'))) & valid);
        ulong qm = 0;
        if (typeof(TQuotePolicy) == typeof(QuotesEnabled))
            qm = TLanes.Mask(TLanes.Equals(chunk, TLanes.Create((byte)ctx.Options.Quote))) & valid;
        ctx.SawQuote |= qm != 0;

        endsCount = lem == 0 && (typeof(TQuotePolicy) == typeof(QuotesDisabled) || (qm == 0 && !ctx.InQuotes))
            ? AppendDelimiters(dm, TLanes.Count, position, ref MemoryMarshal.GetReference(ctx.Ends), endsCount)
            : ProcessEventChunk<T, TTrack, TQuotePolicy>(dm, lem, qm, lfm, position, tail, ref ctx, endsCount);

        return ctx.Stopped ? position : data.Length;
    }

    // ---------------------------------------------------------------------------------------------
    // Mask-level state machine.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Bare append of one column end per set bit; used when a chunk holds nothing but delimiters.
    /// Returns the new count. The count travels by value and the buffer as a base reference on purpose:
    /// a count passed by <c>ref</c> is an address-taken local that the JIT keeps in memory, which turned
    /// this loop into a store-and-reload of the count per delimiter (a memory-carried dependency that
    /// cost Zen 3 about half of the scanner's time). The caller reserved <see cref="CHUNK_RESERVE"/>
    /// entries before the chunk, so the unchecked writes cannot leave the buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AppendDelimiters(ulong delimiterMask, int chunkSize, int chunkBase, ref int endsBase, int endsCount)
    {
        if (delimiterMask == 0)
            return endsCount;

        // Entries past the real count are overwritten by the next append or ignored, so a fixed number of
        // writes replaces a loop whose exit the CPU cannot predict.
        ref int target = ref Unsafe.Add(ref endsBase, endsCount);
        int count = BitOperations.PopCount(delimiterMask);
        delimiterMask = Append4(delimiterMask, chunkBase, ref target);
        if (chunkSize > 32 || count > 4)
            delimiterMask = Append4(delimiterMask, chunkBase, ref Unsafe.Add(ref target, 4));

        for (int written = APPEND_BLOCK; written < count; written += 4)
            delimiterMask = Append4(delimiterMask, chunkBase, ref Unsafe.Add(ref target, written));

        return endsCount + count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Append4(ulong mask, int chunkBase, ref int target)
    {
        target = chunkBase + BitOperations.TrailingZeroCount(mask);
        mask &= mask - 1;
        Unsafe.Add(ref target, 1) = chunkBase + BitOperations.TrailingZeroCount(mask);
        mask &= mask - 1;
        Unsafe.Add(ref target, 2) = chunkBase + BitOperations.TrailingZeroCount(mask);
        mask &= mask - 1;
        Unsafe.Add(ref target, 3) = chunkBase + BitOperations.TrailingZeroCount(mask);
        return mask & (mask - 1);
    }

}
