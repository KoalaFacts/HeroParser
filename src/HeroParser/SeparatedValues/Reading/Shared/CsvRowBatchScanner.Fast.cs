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
    /// Whether <see cref="ScanFast"/> may run: many rows per call, no line numbers, no field size limit.
    /// </summary>
    private static bool CanScanFast<T, TTrack>(ref ScanContext<T> ctx)
        where T : unmanaged, IEquatable<T>
        where TTrack : struct
        => typeof(TTrack) == typeof(NoTrackLineNumbers) && !ctx.SingleRow && ctx.Options.MaxFieldSize is null;

    /// <summary>
    /// Scans full chunks and closes rows without leaving the loop. Returns the position of the first chunk
    /// it leaves to <see cref="ScanCore"/>: a line ending that is not a complete LF or CRLF, a row over a
    /// limit, a full buffer, or the tail of the data.
    /// </summary>
    /// <remarks>
    /// This method makes no calls. The JIT keeps vectors in registers only between calls, so a call for
    /// each line ending made every chunk reload its four constants from the stack.
    /// </remarks>
    private static int ScanFast<T, TVec, TLanes, TQuotePolicy>(int position, ref ScanContext<T> ctx, ref int endsCountRef)
        where T : unmanaged, IEquatable<T>
        where TVec : struct
        where TLanes : struct, ISimdLanes<TVec>
        where TQuotePolicy : struct
    {
        int n = TLanes.Count;
        ref T dataRef = ref MemoryMarshal.GetReference(ctx.Data);
        ref int endsBase = ref MemoryMarshal.GetReference(ctx.Ends);
        ref int rowStartsBase = ref MemoryMarshal.GetReference(ctx.RowStarts);
        int lastChunk = ctx.Data.Length - n;
        // A recorded row takes at least two entries, so one limit on the entries also protects RowStarts.
        int endsLimit = Math.Min(ctx.Ends.Length - CHUNK_RESERVE, 2 * (ctx.RowStarts.Length - 1 - MAX_CHUNK));
        int maxColumnCount = ctx.Options.MaxColumnCount;
        bool newlinesInQuotes = ctx.Options.AllowNewlinesInsideQuotes;
        bool useClmul = Pclmulqdq.IsSupported && HardwareCapabilities.Current.PclmulqdqIsSupported;

        var delimV = TLanes.Create((byte)ctx.Options.Delimiter);
        var quoteV = TLanes.Create((byte)ctx.Options.Quote);
        var lfV = TLanes.Create((byte)'\n');
        var crV = TLanes.Create((byte)'\r');

        int endsCount = endsCountRef;
        int rowStart = ctx.RowStart;
        int rowEndsStart = ctx.CurRowEndsStart;
        int rowCount = ctx.RowCount;
        ulong quoteState = ctx.InQuotes ? ulong.MaxValue : 0ul; // all ones while the scan is inside quotes

        ulong anyQuote = 0;
        ulong skippedLf = ctx.SkipLeadingLf ? 1ul : 0; // the LF of a CRLF whose CR ended the previous chunk
        ulong allLanes = ulong.MaxValue >> (MAX_CHUNK - n);

        while (position <= lastChunk && endsCount <= endsLimit)
        {
            var chunk = Load<T, TVec, TLanes>(ref dataRef, position);
            ulong lem = TLanes.MaskEither(chunk, lfV, crV) & ~skippedLf;
            ulong dm = TLanes.Mask(TLanes.Equals(chunk, delimV));
            ulong nextQuoteState = 0;
            ulong nextSkippedLf = 0;

            if (typeof(TQuotePolicy) == typeof(QuotesEnabled))
            {
                ulong qm = TLanes.Mask(TLanes.Equals(chunk, quoteV));
                anyQuote |= qm;
                if ((qm | quoteState) != 0)
                {
                    ulong toggles = PrefixXor(qm, useClmul);
                    ulong inQuotes = (toggles << 1) ^ quoteState;
                    nextQuoteState = (ulong)((long)(toggles ^ quoteState) >> 63);
                    if (!newlinesInQuotes && (lem & inQuotes) != 0)
                        break;

                    dm &= ~inQuotes;
                    lem &= ~inQuotes;
                }
            }

            if (lem != 0)
            {
                ulong lfm = TLanes.Mask(TLanes.Equals(chunk, lfV)) & lem;
                ulong afterCr = (lem ^ lfm) << 1;
                // Every CR must have its LF, which can be the first element after this chunk.
                if ((afterCr & ~lfm & allLanes) != 0)
                    break;

                nextSkippedLf = (lem ^ lfm) >> (n - 1);
                if (nextSkippedLf != 0 && (position + n >= ctx.Data.Length || !IsLineFeed(Unsafe.Add(ref dataRef, position + n))))
                    break;

                bool overLimit = false;
                int chunkRowStart = rowStart, chunkEndsStart = rowEndsStart, chunkRowCount = rowCount, chunkEndsCount = endsCount;
                while (lfm != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(lfm);
                    lfm &= lfm - 1;
                    ulong before = dm & ((1ul << bit) - 1);
                    dm ^= before;
                    endsCount = AppendDelimiters(before, MAX_CHUNK, position, ref endsBase, endsCount);

                    int lineFeed = position + bit;
                    int rowEnd = lineFeed - (int)((afterCr >> bit) & 1);
                    if (rowEnd != rowStart)
                    {
                        overLimit |= endsCount - rowEndsStart > maxColumnCount;
                        Unsafe.Add(ref endsBase, endsCount) = rowEnd;
                        Unsafe.Add(ref rowStartsBase, rowCount++) = rowEndsStart;
                        rowEndsStart = endsCount + 1;
                    }

                    Unsafe.Add(ref endsBase, rowEndsStart) = lineFeed;
                    endsCount = rowEndsStart + 1;
                    rowStart = lineFeed + 1;
                }

                if (nextSkippedLf != 0)
                {
                    endsCount = AppendDelimiters(dm, MAX_CHUNK, position, ref endsBase, endsCount);
                    dm = 0;
                    int lineFeed = position + n;
                    if (lineFeed - 1 != rowStart)
                    {
                        overLimit |= endsCount - rowEndsStart > maxColumnCount;
                        Unsafe.Add(ref endsBase, endsCount) = lineFeed - 1;
                        Unsafe.Add(ref rowStartsBase, rowCount++) = rowEndsStart;
                        rowEndsStart = endsCount + 1;
                    }

                    Unsafe.Add(ref endsBase, rowEndsStart) = lineFeed;
                    endsCount = rowEndsStart + 1;
                    rowStart = lineFeed + 1;
                }

                if (overLimit)
                {
                    (rowStart, rowEndsStart, rowCount, endsCount) = (chunkRowStart, chunkEndsStart, chunkRowCount, chunkEndsCount);
                    break;
                }
            }

            endsCount = AppendDelimiters(dm, MAX_CHUNK, position, ref endsBase, endsCount);
            quoteState = nextQuoteState;
            skippedLf = nextSkippedLf;
            position += n;
        }

        ctx.RowStart = rowStart;
        ctx.CurRowEndsStart = rowEndsStart;
        ctx.RowCount = rowCount;
        ctx.InQuotes = quoteState != 0;
        ctx.SkipLeadingLf = skippedLf != 0;
        ctx.SawQuote |= anyQuote != 0;
        endsCountRef = endsCount;
        return position;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLineFeed<T>(T element)
        where T : unmanaged, IEquatable<T>
        => typeof(T) == typeof(byte) ? Unsafe.BitCast<T, byte>(element) == (byte)'\n' : Unsafe.BitCast<T, char>(element) == '\n';

    /// <summary>Bit i of the result is the parity of bits 0 to i of <paramref name="mask"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PrefixXor(ulong mask, bool useClmul)
    {
        if (Pclmulqdq.IsSupported && useClmul)
        {
            return Pclmulqdq.CarrylessMultiply(
                Vector128.CreateScalarUnsafe(mask), Vector128.CreateScalarUnsafe(ulong.MaxValue), 0).ToScalar();
        }

        mask ^= mask << 1;
        mask ^= mask << 2;
        mask ^= mask << 4;
        mask ^= mask << 8;
        mask ^= mask << 16;
        return mask ^ (mask << 32);
    }
}
