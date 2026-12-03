using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed partial class FixedWidthPipeSequenceReader
{
    private static bool CanDecoderFallbackProduceComment(Encoding encoding, char commentChar)
        => encoding.DecoderFallback switch
        {
            DecoderExceptionFallback => false,
            DecoderReplacementFallback { DefaultString: { Length: > 0 } replacement } => replacement[0] == commentChar,
            _ => true
        };

    private static byte[] ResolveCommentPrefix(Encoding encoding, char commentChar, out bool decodeFallback)
    {
        decodeFallback = CanDecoderFallbackProduceComment(encoding, commentChar);
        if (char.IsSurrogate(commentChar))
        {
            return [];
        }

        int maxByteCount;
        try
        {
            maxByteCount = encoding.GetMaxByteCount(1);
        }
        catch (NotSupportedException)
        {
            decodeFallback = true;
            return [];
        }

        byte[]? rentedBytes = maxByteCount > 64 ? ArrayPool<byte>.Shared.Rent(maxByteCount) : null;
        try
        {
            Span<byte> encoded = rentedBytes is not null ? rentedBytes.AsSpan() : stackalloc byte[64];
            Span<char> source = [commentChar];
            int byteCount;
            try
            {
                byteCount = encoding.GetBytes(source, encoded);
            }
            catch (EncoderFallbackException)
            {
                return [];
            }
            catch (NotSupportedException)
            {
                decodeFallback = true;
                return [];
            }

            if (byteCount == 0)
            {
                return [];
            }

            ReadOnlySpan<byte> candidate = encoded[..byteCount];
            int maxCharCount = encoding.GetMaxCharCount(byteCount);
            char[]? rentedChars = maxCharCount > 64 ? ArrayPool<char>.Shared.Rent(maxCharCount) : null;
            try
            {
                Span<char> decoded = rentedChars is not null ? rentedChars.AsSpan() : stackalloc char[64];
                int charCount;
                try
                {
                    charCount = encoding.GetChars(candidate, decoded);
                }
                catch (DecoderFallbackException)
                {
                    return [];
                }

                // Unencodable comment markers may fall back to '?' or replacement chars; require an exact round-trip.
                if (charCount == 1 && decoded[0] == commentChar)
                {
                    return candidate.ToArray();
                }

                if (commentChar == '\uFFFD')
                {
                    decodeFallback = true;
                }

                return [];
            }
            finally
            {
                if (rentedChars is not null)
                {
                    ArrayPool<char>.Shared.Return(rentedChars);
                }
            }
        }
        finally
        {
            if (rentedBytes is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedBytes);
            }
        }
    }

    private static byte[]? ResolveConfiguredBom(Encoding encoding, bool isUtf8, out bool hasUtf8Preamble)
    {
        ReadOnlySpan<byte> preamble;
        try
        {
            preamble = encoding.Preamble;
        }
        catch (NotSupportedException)
        {
            hasUtf8Preamble = false;
            preamble = default;
        }

        ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
        if (preamble.SequenceEqual(utf8Bom))
        {
            hasUtf8Preamble = true;
            return null;
        }

        hasUtf8Preamble = false;
        if (preamble.Length > 0)
        {
            return preamble.ToArray();
        }

        if (isUtf8)
        {
            return null;
        }

        return encoding.CodePage switch
        {
            1200 => [0xFF, 0xFE],
            1201 => [0xFE, 0xFF],
            12000 => [0xFF, 0xFE, 0x00, 0x00],
            12001 => [0x00, 0x00, 0xFE, 0xFF],
            _ => null
        };
    }

    private static bool TryProcessNonUtf8Bom(
        ref ReadOnlySequence<byte> buffer,
        bool isCompleted,
        AuxState state,
        out bool preambleMatched)
    {
        if (state.BomChecked)
        {
            preambleMatched = false;
            return true;
        }

        byte[] bom = state.Bom!;
        int bomMatched = state.BomMatched;
        SequencePosition bomStartPos = state.BomStartPosition;
        SequencePosition bomResumePos = state.BomResumePosition;
        long segmentsVisited = state.BomSegmentsVisited;

        SequenceReader<byte> probe;
        int startIndex;
        if (bom.Length > 16 && TryGetValidatedResumeSequence(
            buffer,
            bomMatched,
            bomStartPos,
            bomResumePos,
            out ReadOnlySequence<byte> resumedSlice,
            out long tailSegmentsWalked))
        {
            probe = new SequenceReader<byte>(resumedSlice);
            startIndex = bomMatched;
            segmentsVisited += tailSegmentsWalked;
        }
        else
        {
            probe = new SequenceReader<byte>(buffer);
            long advance = Math.Min(bomMatched, buffer.Length);
            if (advance > 0)
            {
                probe.Advance(advance);
            }

            startIndex = (int)advance;
            if (!buffer.IsSingleSegment)
            {
                foreach (var _ in buffer.Slice(buffer.Start, probe.Position))
                {
                    segmentsVisited++;
                }
            }
            else if (!buffer.IsEmpty)
            {
                segmentsVisited++;
            }
        }

        for (int i = startIndex; i < bom.Length; i++)
        {
            if (!probe.TryRead(out byte b))
            {
                if (!isCompleted)
                {
                    state.BomMatched = i;
                    state.BomStartPosition = buffer.Start;
                    state.BomResumePosition = probe.Position;
                    state.BomSegmentsVisited = segmentsVisited;
                    preambleMatched = false;
                    return false;
                }

                state.BomStartPosition = default;
                state.BomResumePosition = default;
                state.BomChecked = true;
                state.BomSegmentsVisited = segmentsVisited;
                preambleMatched = false;
                return true;
            }

            if (b != bom[i])
            {
                state.BomStartPosition = default;
                state.BomResumePosition = default;
                state.BomChecked = true;
                state.BomSegmentsVisited = segmentsVisited;
                preambleMatched = false;
                return true;
            }
        }

        buffer = buffer.Slice(probe.Position);
        state.BomStartPosition = default;
        state.BomResumePosition = default;
        state.BomChecked = true;
        state.BomSegmentsVisited = segmentsVisited;
        preambleMatched = true;
        return true;
    }

    private static bool TryGetValidatedResumeSequence(
        ReadOnlySequence<byte> buffer,
        int bomMatched,
        SequencePosition bomStartPos,
        SequencePosition bomResumePos,
        out ReadOnlySequence<byte> resumedSlice,
        out long tailSegmentsWalked)
    {
        resumedSlice = default;
        tailSegmentsWalked = 0;
        if (bomMatched <= 0
            || buffer.IsSingleSegment
            || !buffer.Start.Equals(bomStartPos)
            || bomResumePos.GetObject() is not ReadOnlySequenceSegment<byte> resumeSeg
            || buffer.End.GetObject() is not ReadOnlySequenceSegment<byte> endSeg)
        {
            return false;
        }

        int resumeIdx = bomResumePos.GetInteger();
        int endIdx = buffer.End.GetInteger();
        if ((uint)resumeIdx > (uint)resumeSeg.Memory.Length || (uint)endIdx > (uint)endSeg.Memory.Length)
        {
            return false;
        }

        long expectedTailBytes = buffer.Length - bomMatched;
        long tailBytes = 0;
        long segmentsWalked = 0;
        ReadOnlySequenceSegment<byte>? current = resumeSeg;
        while (current is not null)
        {
            segmentsWalked++;
            int segStart = ReferenceEquals(current, resumeSeg) ? resumeIdx : 0;
            int segEnd = ReferenceEquals(current, endSeg) ? endIdx : current.Memory.Length;
            if (segEnd < segStart)
            {
                return false;
            }

            tailBytes += segEnd - segStart;
            if (tailBytes > expectedTailBytes)
            {
                return false;
            }

            if (ReferenceEquals(current, endSeg))
            {
                if (tailBytes != expectedTailBytes)
                {
                    return false;
                }

                resumedSlice = buffer.Slice(bomResumePos);
                tailSegmentsWalked = segmentsWalked;
                return true;
            }

            current = current.Next;
        }

        return false;
    }

    internal FixedWidthPipeSequenceRow Current
    {
        get
        {
            ThrowIfDisposed();
            if (!HasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            return new FixedWidthPipeSequenceRow(
                currentRowData,
                currentRecordNumber,
                currentSourceLineNumber,
                options);
        }
    }

    private static bool CanSkipDiscardedRowValidation(Encoding encoding)
        => ReferenceEquals(encoding.DecoderFallback, DecoderFallback.ReplacementFallback)
            || Utf8SpanParser.SupportsDirectUtf8Bytes(encoding);

    private void ValidateDiscardedRowIfNeeded(ReadOnlySequence<byte> rowData)
    {
        if (auxState is not { ValidateDiscardedRows: true, Encoding: { } configuredEncoding } || rowData.IsEmpty)
        {
            return;
        }

        Encoding effective = !Utf8BomDetected || ConfiguredHasUtf8Preamble
            ? configuredEncoding
            : Encoding.UTF8;
        if (CanSkipDiscardedRowValidation(effective))
        {
            return;
        }

        if (Utf8SpanParser.IsUtf8Encoding(effective) &&
            rowData.IsSingleSegment &&
            System.Text.Unicode.Utf8.IsValid(rowData.FirstSpan))
        {
            return;
        }

        if (rowData.IsSingleSegment)
        {
            _ = effective.GetCharCount(rowData.FirstSpan);
            return;
        }

        int byteCount = checked((int)rowData.Length);
        byte[]? rented = byteCount > 256 ? ArrayPool<byte>.Shared.Rent(byteCount) : null;
        try
        {
            Span<byte> scratch = rented is not null ? rented.AsSpan(0, byteCount) : stackalloc byte[byteCount];
            rowData.CopyTo(scratch);
            _ = effective.GetCharCount(scratch);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private bool StartsWithComment(ReadOnlySequence<byte> rowData, char commentChar)
    {
        bool switchedToUtf8Bom = Utf8BomDetected && !ConfiguredHasUtf8Preamble;
        if (switchedToUtf8Bom)
        {
            return commentChar == '\uFFFD'
                ? StartsWithUtf8ReplacementChar(rowData)
                : new FixedWidthLineScanner().StartsWithComment(rowData, commentChar);
        }

        if (auxState is not { CommentPrefix: { } prefix } state)
        {
            return (stateFlags & FLAG_UTF8_REPLACEMENT_FALLBACK) != 0 && commentChar == '\uFFFD'
                ? StartsWithUtf8ReplacementChar(rowData)
                : new FixedWidthLineScanner().StartsWithComment(rowData, commentChar);
        }

        if (prefix.Length > 0 && rowData.Length >= prefix.Length)
        {
            int prefixLength = prefix.Length;
            byte[]? rentedPrefix = prefixLength > 64 ? ArrayPool<byte>.Shared.Rent(prefixLength) : null;
            try
            {
                Span<byte> head = rentedPrefix is not null
                    ? rentedPrefix.AsSpan(0, prefixLength)
                    : stackalloc byte[prefixLength];
                rowData.Slice(0, prefixLength).CopyTo(head);
                if (head.SequenceEqual(prefix))
                {
                    return true;
                }
            }
            finally
            {
                if (rentedPrefix is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedPrefix);
                }
            }
        }

        if (!state.DecodeCommentFallback || state.Encoding is null || rowData.IsEmpty)
        {
            return false;
        }

        Decoder decoder = state.CommentDecoder ??= state.Encoding.GetDecoder();
        int maxChars = state.CommentMaxCharsPerChunk;
        if (maxChars <= 0)
        {
            maxChars = state.Encoding.GetMaxCharCount(16);
            state.CommentMaxCharsPerChunk = maxChars;
        }

        decoder.Reset();
        return DecodeStartsWithComment(rowData, decoder, maxChars, commentChar);
    }

    private static bool StartsWithUtf8ReplacementChar(ReadOnlySequence<byte> rowData)
    {
        if (rowData.IsEmpty)
        {
            return false;
        }

        ReadOnlySpan<byte> first = rowData.FirstSpan;
        if (!first.IsEmpty && first[0] < 0x80)
        {
            return false;
        }

        int headLength = (int)Math.Min(rowData.Length, 4);
        Span<byte> head = stackalloc byte[4];
        rowData.Slice(0, headLength).CopyTo(head);
        OperationStatus status = Rune.DecodeFromUtf8(head[..headLength], out Rune rune, out _);
        return status != OperationStatus.Done || rune.Value == '\uFFFD';
    }

    private static bool DecodeStartsWithComment(ReadOnlySequence<byte> rowData, Decoder decoder, int maxChars, char commentChar)
    {
        char[]? rentedChars = maxChars > 64 ? ArrayPool<char>.Shared.Rent(maxChars) : null;
        try
        {
            Span<char> decoded = rentedChars is not null ? rentedChars.AsSpan() : stackalloc char[64];
            Span<byte> chunk = stackalloc byte[16];
            long remaining = rowData.Length;
            SequencePosition position = rowData.Start;

            while (remaining > 0)
            {
                int sliceLength = (int)Math.Min(remaining, 16);
                rowData.Slice(position, sliceLength).CopyTo(chunk);
                position = rowData.GetPosition(sliceLength, position);
                remaining -= sliceLength;

                int charCount = decoder.GetChars(chunk[..sliceLength], decoded, flush: remaining == 0);
                if (charCount > 0)
                {
                    return decoded[0] == commentChar;
                }
            }

            return false;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        finally
        {
            if (rentedChars is not null)
            {
                ArrayPool<char>.Shared.Return(rentedChars);
            }
        }
    }
}
