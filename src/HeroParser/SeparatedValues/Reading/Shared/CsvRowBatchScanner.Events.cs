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
    /// Unquoted-only event chunk handler. Kept small so it can be inlined into the SIMD dispatch loop
    /// (dense short unquoted rows hit this path on every chunk); quoted event chunks stay on the larger
    /// non-inlined state machine below.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ProcessUnquotedEventChunk<T, TTrack>(
        ulong dm,
        ulong lem,
        ulong lfm,
        int chunkBase,
        int chunkSize,
        ref ScanContext<T> ctx,
        int endsCount)
        where T : unmanaged, IEquatable<T>
        where TTrack : struct
    {
        if (ctx.SkipLeadingLf)
        {
            ctx.SkipLeadingLf = false;
            lem &= ~1ul;
            lfm &= ~1ul;
        }

        ulong crm = lem & ~lfm;
        ref int endsBase = ref MemoryMarshal.GetReference(ctx.Ends);
        ulong events = dm | lem;
        while (events != 0)
        {
            int bit = BitOperations.TrailingZeroCount(events);
            events &= events - 1;
            int pos = chunkBase + bit;

            if (((lem >> bit) & 1) == 0)
            {
                Unsafe.Add(ref endsBase, endsCount++) = pos;
                continue;
            }

            bool isCr = ((crm >> bit) & 1) != 0;
            // Keep endsCount out of an address-taken slot so delimiter appends stay register-only.
            int closeEndsCount = endsCount;
            bool cont = CloseRow<T, TTrack>(pos, isCr, terminatesLine: true, ref ctx, ref closeEndsCount);
            endsCount = closeEndsCount;
            if (!cont)
                return endsCount;

            // CRLF: CloseRow consumed the LF; drop its event bit, or flag it if it is the next chunk's first element.
            if (ctx.RowStart == pos + 2)
            {
                if (bit + 1 < chunkSize)
                    events &= ~(1ul << (bit + 1));
                else
                    ctx.SkipLeadingLf = true;
            }
        }

        return endsCount;
    }

    /// <summary>
    /// Processes one chunk that contains line endings and/or quote activity and returns the new
    /// <c>endsCount</c>. On return, <c>ctx.ErrorRowStart</c> is set if the scan must stop for the
    /// reader to re-parse a row.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProcessEventChunk<T, TTrack, TQuotePolicy>(
        ulong dm,
        ulong lem,
        ulong qm,
        ulong lfm,
        int chunkBase,
        int chunkSize,
        ref ScanContext<T> ctx,
        int endsCount)
        where T : unmanaged, IEquatable<T>
        where TTrack : struct
        where TQuotePolicy : struct
    {
        if (ctx.SkipLeadingLf)
        {
            // The LF half of a CRLF that straddled the chunk boundary; the row start already skips it.
            ctx.SkipLeadingLf = false;
            lem &= ~1ul;
            lfm &= ~1ul;
        }

        ulong crm = lem & ~lfm;
        ulong quotedNewlines = 0;
        // The caller reserved CHUNK_RESERVE entries before this chunk, so the delimiter writes below
        // cannot leave the buffer; the row close validates its own writes.
        ref int endsBase = ref MemoryMarshal.GetReference(ctx.Ends);

        if (typeof(TQuotePolicy) == typeof(QuotesEnabled) && (qm != 0 || ctx.InQuotes))
        {
            ulong inQuotes = qm != 0
                ? ComputeInQuotesMask(qm, ctx.InQuotes)
                : ulong.MaxValue;

            if (!ctx.Options.AllowNewlinesInsideQuotes && (lem & inQuotes) != 0)
            {
                Fail(ref ctx);
                return endsCount;
            }

            if (typeof(TTrack) == typeof(TrackLineNumbers))
            {
                // One bit per physical line ending inside quotes: every CR, plus every LF not preceded by
                // a CR (in this chunk, or carried in from the previous one). Credited to the row that
                // contains it as rows close below, so earlier rows in the chunk keep their start line.
                ulong lfInside = lfm & inQuotes;
                ulong crInside = crm & inQuotes;
                quotedNewlines = crInside | (lfInside & ~(crInside << 1));
                if (ctx.PendingCrInQuotes)
                    quotedNewlines &= ~1ul;
                ctx.PendingCrInQuotes = (crInside & (1ul << (chunkSize - 1))) != 0;
            }

            dm &= ~inQuotes;
            lem &= ~inQuotes;
            crm &= ~inQuotes;

            if ((BitOperations.PopCount(qm) & 1) != 0)
                ctx.InQuotes = !ctx.InQuotes;
        }

        ulong events = dm | lem;
        while (events != 0)
        {
            int bit = BitOperations.TrailingZeroCount(events);
            events &= events - 1;
            int pos = chunkBase + bit;

            if (((lem >> bit) & 1) == 0)
            {
                Unsafe.Add(ref endsBase, endsCount++) = pos;
                continue;
            }

            if (typeof(TTrack) == typeof(TrackLineNumbers) && quotedNewlines != 0)
            {
                ulong below = quotedNewlines & ((1ul << bit) - 1);
                ctx.SourceLine += BitOperations.PopCount(below);
                quotedNewlines ^= below;
            }

            bool isCr = ((crm >> bit) & 1) != 0;
            // Keep endsCount out of an address-taken slot so delimiter appends stay register-only.
            int closeEndsCount = endsCount;
            bool cont = CloseRow<T, TTrack>(pos, isCr, terminatesLine: true, ref ctx, ref closeEndsCount);
            endsCount = closeEndsCount;
            if (!cont)
                return endsCount;

            // CRLF: CloseRow consumed the LF; drop its event bit, or flag it if it is the next chunk's first element.
            if (ctx.RowStart == pos + 2)
            {
                if (bit + 1 < chunkSize)
                    events &= ~(1ul << (bit + 1));
                else
                    ctx.SkipLeadingLf = true;
            }
        }

        // In-quote line endings after the last row close belong to the row still open.
        if (typeof(TTrack) == typeof(TrackLineNumbers))
            ctx.SourceLine += BitOperations.PopCount(quotedNewlines);

        return endsCount;
    }

    /// <summary>Flags the current row for the per-row parser and stops the scan.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fail<T>(ref ScanContext<T> ctx) where T : unmanaged, IEquatable<T>
    {
        ctx.ErrorRowStart = ctx.RowStart;
        ctx.Stopped = true;
    }

    /// <summary>
    /// Closes the current row at <paramref name="rowEnd"/>. Blank rows are dropped. Sets up the next
    /// row's sentinel. Returns false when the scan must stop: the row violates a limit and must be
    /// re-parsed by the per-row parser for its exception, or single-row mode has consumed its line.
    /// </summary>
    private static bool CloseRow<T, TTrack>(int rowEnd, bool isCr, bool terminatesLine, ref ScanContext<T> ctx, ref int endsCount)
        where T : unmanaged, IEquatable<T>
        where TTrack : struct
    {
        Span<int> ends = ctx.Ends;

        if (rowEnd != ctx.RowStart)
        {
            int delimiterCount = endsCount - ctx.CurRowEndsStart - 1;
            if (delimiterCount + 1 > ctx.Options.MaxColumnCount)
            {
                Fail(ref ctx);
                return false;
            }

            ends[endsCount++] = rowEnd;

            if (ctx.Options.MaxFieldSize is { } maxFieldSize && !FieldLengthsWithinLimit(ends, ctx.CurRowEndsStart, endsCount, maxFieldSize))
            {
                Fail(ref ctx);
                return false;
            }

            ctx.RowStarts[ctx.RowCount] = ctx.CurRowEndsStart;
            if (typeof(TTrack) == typeof(TrackLineNumbers))
                ctx.SourceLines[ctx.RowCount] = ctx.CurRowStartLine;
            ctx.RowCount++;
            ctx.CurRowEndsStart = endsCount;
        }

        int nextRowStart = rowEnd;
        if (terminatesLine)
        {
            nextRowStart++;
            if (isCr && nextRowStart < ctx.Data.Length && ctx.Data[nextRowStart].Equals(ctx.Lf))
                nextRowStart++;

            if (typeof(TTrack) == typeof(TrackLineNumbers))
                ctx.SourceLine++;
        }

        ends[ctx.CurRowEndsStart] = nextRowStart - 1;
        endsCount = ctx.CurRowEndsStart + 1;
        ctx.RowStart = nextRowStart;
        ctx.CurRowStartLine = ctx.SourceLine;

        if (ctx.SingleRow && terminatesLine)
        {
            // Per-row mode: one line per call. The next row start already includes a CRLF's LF.
            ctx.Stopped = true;
            return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FieldLengthsWithinLimit(Span<int> ends, int sentinelIndex, int endsCount, int maxFieldLength)
    {
        for (int i = sentinelIndex; i + 1 < endsCount; i++)
        {
            if (ends[i + 1] - ends[i] - 1 > maxFieldLength)
                return false;
        }
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // Quote-state helpers.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Computes the "inside quotes" mask for one chunk: uses PCLMULQDQ carry-less multiplication
    /// when available, or a branchless 6-step software prefix-XOR on ARM64 / non-CLMUL targets.
    /// Technique from Langdale and Lemire, "Parsing Gigabytes of JSON per Second" (simdjson).
    /// </summary>
    /// <param name="quoteMask">1 bits at quote positions in the chunk.</param>
    /// <param name="prevInQuotes">Whether the chunk started inside a quoted field.</param>
    /// <returns>1 bits at positions inside quotes.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeInQuotesMask(ulong quoteMask, bool prevInQuotes)
    {
        ulong prefixXor;
        if (Pclmulqdq.IsSupported && HardwareCapabilities.Current.PclmulqdqIsSupported)
        {
            var quoteMaskVec = Vector128.CreateScalarUnsafe((long)quoteMask);
            var allOnes = Vector128.CreateScalarUnsafe(-1L);
            prefixXor = (ulong)Pclmulqdq.CarrylessMultiply(quoteMaskVec, allOnes, 0).GetElement(0);
        }
        else
        {
            ulong m = quoteMask;
            m ^= m << 1;
            m ^= m << 2;
            m ^= m << 4;
            m ^= m << 8;
            m ^= m << 16;
            m ^= m << 32;
            prefixXor = m;
        }

        ulong inQuotesMask = prefixXor << 1;

        if (prevInQuotes)
            inQuotesMask = ~inQuotesMask;

        return inQuotesMask;
    }
}
