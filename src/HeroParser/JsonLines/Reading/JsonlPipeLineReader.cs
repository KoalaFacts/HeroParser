using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Zero-copy async line splitter over a <see cref="PipeReader"/>. Yields <see cref="JsonlLine"/> values
/// borrowing the active pipe segment (or a single reusable pooled buffer for lines spanning multiple segments),
/// strips a leading UTF-8 BOM from the first line, trims trailing <c>\r</c>, and enforces
/// <see cref="JsonlReadOptions.MaxLineSizeBytes"/>.
/// </summary>
internal readonly partial struct JsonlPipeLineReader(PipeReader reader, JsonlReadOptions options)
{
    /// <summary>
    /// Bytes requested per read when the library creates the pipe over a file or stream. A read still returns as
    /// soon as any data is available, so this only reduces the number of reads.
    /// </summary>
    internal const int STREAM_READ_SIZE = 64 * 1024;

    private const byte LF = (byte)'\n';
    private const byte CR = (byte)'\r';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IAsyncEnumerable<JsonlLine> ReadLinesAsync(CancellationToken cancellationToken = default)
        => new LineAsyncEnumerable(reader, options, cancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LineEnumerator CreateEnumerator(
        CancellationToken methodCancellationToken,
        CancellationToken enumeratorCancellationToken = default)
        => new(reader, options, methodCancellationToken, enumeratorCancellationToken);

    private enum BufferedStep
    {
        Produced,
        NeedMoreData,
        Completed
    }

    private enum TakeBufferedResult
    {
        None = 0,
        Produced = 1,
        OversizedTerminated = 2,
        IncompleteOrEof = 3
    }

    private sealed class ColdAsyncState : IPipeUnadvancedReadState
    {
        public CancellationTokenSource? LinkedCancellationSource;
        public PipePendingRead<LineEnumerator>? PendingRead;
        public PipePendingRead<LineEnumerator>? AbandonedPendingRead;
        public SequencePosition UnadvancedConsumed;
        public SequencePosition UnadvancedExamined;
        public JsonlLine DeferredLine;
        public bool HasUnadvancedRead;
        public bool UnadvancedWasCompleted;
        public bool HasDeferredResult;
        public bool DeferredResult;

        public void DisposeLinkedCancellation()
        {
            LinkedCancellationSource?.Dispose();
            LinkedCancellationSource = null;
        }

        public void RestoreUnadvancedRead(SequencePosition consumed, SequencePosition examined, bool wasCompleted)
        {
            HasUnadvancedRead = true;
            UnadvancedConsumed = consumed;
            UnadvancedExamined = examined;
            UnadvancedWasCompleted = wasCompleted;
        }
    }

    private sealed class LineAsyncEnumerable(
        PipeReader reader,
        JsonlReadOptions options,
        CancellationToken methodCancellationToken) : IAsyncEnumerable<JsonlLine>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IAsyncEnumerator<JsonlLine> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new LineEnumerator(reader, options, methodCancellationToken, cancellationToken);
    }

    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        SequencePosition? newlinePos = buffer.PositionOf(LF);
        if (newlinePos is null)
        {
            line = default;
            return false;
        }

        line = buffer.Slice(0, newlinePos.Value);

        if (!line.IsEmpty)
        {
            ReadOnlySequence<byte> trimmable = line;
            if (TryGetLastByte(trimmable, out byte lastByte) && lastByte == CR)
                line = line.Slice(0, line.Length - 1);
        }

        buffer = buffer.Slice(buffer.GetPosition(1, newlinePos.Value));
        return true;
    }

    private static bool TryGetLastByte(ReadOnlySequence<byte> seq, out byte last)
    {
        if (seq.IsEmpty)
        {
            last = 0;
            return false;
        }

        if (seq.IsSingleSegment)
        {
            ReadOnlySpan<byte> span = seq.FirstSpan;
            last = span[^1];
            return true;
        }

        SequencePosition pos = seq.GetPosition(seq.Length - 1);
        ReadOnlySequence<byte> tail = seq.Slice(pos);
        last = tail.FirstSpan[0];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlyMemory<byte> BorrowLineMemory(
        ReadOnlySequence<byte> seq,
        bool trustedMemory,
        bool stripUtf8Bom,
        ref byte[]? rentedBuffer)
    {
        if (trustedMemory && seq.IsSingleSegment)
        {
            ReadOnlyMemory<byte> memory = seq.First;
            if (stripUtf8Bom)
            {
                ReadOnlySpan<byte> span = memory.Span;
                if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                {
                    memory = memory[3..];
                }
            }

            return memory;
        }

        return CopyBufferedLine(seq, stripUtf8Bom, ref rentedBuffer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlyMemory<byte> CopyBufferedLine(
        ReadOnlySequence<byte> seq,
        bool stripUtf8Bom,
        ref byte[]? rentedBuffer)
    {
        int length = checked((int)seq.Length);
        int offset = 0;

        if (stripUtf8Bom && length >= 3)
        {
            Span<byte> peek = stackalloc byte[3];
            seq.Slice(0, 3).CopyTo(peek);
            if (peek[0] == 0xEF && peek[1] == 0xBB && peek[2] == 0xBF)
                offset = 3;
        }

        int finalLength = length - offset;
        if (finalLength <= 0)
            return ReadOnlyMemory<byte>.Empty;

        byte[] buffer = rentedBuffer is { Length: var currentLen } && currentLen >= finalLength
            ? rentedBuffer
            : GrowRentedBuffer(ref rentedBuffer, finalLength);
        seq.Slice(offset, finalLength).CopyTo(buffer.AsSpan(0, finalLength));
        return buffer.AsMemory(0, finalLength);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] GrowRentedBuffer(ref byte[]? rentedBuffer, int requiredLength)
    {
        byte[] replacement = ArrayPool<byte>.Shared.Rent(Math.Max(requiredLength, 256));
        if (rentedBuffer is { } previous)
        {
            ArrayPool<byte>.Shared.Return(previous, clearArray: false);
        }

        rentedBuffer = replacement;
        return replacement;
    }
}
