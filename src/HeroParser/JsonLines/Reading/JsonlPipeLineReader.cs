using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Zero-copy async line splitter over a <see cref="PipeReader"/>. Yields <see cref="JsonlLine"/> values
/// borrowing the active pipe segment (or a single reusable pooled buffer for lines spanning multiple segments),
/// strips a leading UTF-8 BOM from the first line, trims trailing <c>\r</c>, and enforces
/// <see cref="JsonlReadOptions.MaxLineSizeBytes"/>.
/// </summary>
internal readonly struct JsonlPipeLineReader(PipeReader reader, JsonlReadOptions options)
{
    private const byte LF = (byte)'\n';
    private const byte CR = (byte)'\r';

    public IAsyncEnumerable<JsonlLine> ReadLinesAsync(CancellationToken cancellationToken = default)
        => new LineAsyncEnumerable(reader, options, cancellationToken);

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

    private sealed class LineAsyncEnumerable(
        PipeReader reader,
        JsonlReadOptions options,
        CancellationToken cancellationToken) : IAsyncEnumerable<JsonlLine>
    {
        public IAsyncEnumerator<JsonlLine> GetAsyncEnumerator(CancellationToken enumeratorCancellationToken = default)
            => new Enumerator(reader, options, cancellationToken, enumeratorCancellationToken);
    }

    private sealed class Enumerator : IAsyncEnumerator<JsonlLine>, IPipePendingReadHost
    {
        private readonly PipeReader reader;
        private readonly JsonlReadOptions options;
        private CancellationTokenSource? linkedCancellationSource;
        private readonly CancellationToken cancellationToken;

        private PipePendingRead<Enumerator>? pendingRead;
        private PipePendingRead<Enumerator>? abandonedPendingRead;
        private byte[]? rentedLineBuffer;
        private ReadOnlySequence<byte> bufferedData;
        private SequencePosition bufferedExamined;
        private long lineNumber;
        private bool hasBufferedRead;
        private bool bufferedIsTrustedMemory;
        private bool bufferedIsCompleted;
        private bool firstLineEmitted;
        private bool validated;
        private bool completed;
        private bool hasDeferredResult;
        private bool deferredResult;
        private JsonlLine deferredLine;

        public Enumerator(
            PipeReader reader,
            JsonlReadOptions options,
            CancellationToken methodCancellationToken,
            CancellationToken enumeratorCancellationToken)
        {
            this.reader = reader;
            this.options = options;

            if (!methodCancellationToken.CanBeCanceled)
            {
                cancellationToken = enumeratorCancellationToken;
            }
            else if (!enumeratorCancellationToken.CanBeCanceled || enumeratorCancellationToken == methodCancellationToken)
            {
                cancellationToken = methodCancellationToken;
            }
            else
            {
                linkedCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(
                    methodCancellationToken,
                    enumeratorCancellationToken);
                cancellationToken = linkedCancellationSource.Token;
            }
        }

        public JsonlLine Current { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask<bool> MoveNextAsync()
        {
            Current = default;

            if (completed)
            {
                return ValueTask.FromResult(false);
            }

            if (!validated)
            {
                return MoveNextSlow();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<bool>(cancellationToken);
            }

            if (hasDeferredResult)
            {
                hasDeferredResult = false;
                if (deferredResult)
                {
                    Current = deferredLine;
                    deferredLine = default;
                    return ValueTask.FromResult(true);
                }

                deferredLine = default;
                completed = true;
                return ValueTask.FromResult(false);
            }

            TakeBufferedResult preScan = TakeBufferedResult.None;
            SequencePosition preScanOversizedNextStart = default;
            if (hasBufferedRead && bufferedIsTrustedMemory)
            {
                preScan = TryTakeBufferedLine(out JsonlLine next, out preScanOversizedNextStart);
                if (preScan == TakeBufferedResult.Produced)
                {
                    Current = next;
                    return ValueTask.FromResult(true);
                }
            }

            return MoveNextSlow(preScan, preScanOversizedNextStart);
        }

        private ValueTask<bool> MoveNextSlow(
            TakeBufferedResult preScan = TakeBufferedResult.None,
            SequencePosition preScanOversizedNextStart = default)
        {
            var scope = new MoveNextSlowScope(this, preScan, preScanOversizedNextStart);
            var builder = AsyncValueTaskMethodBuilder<bool>.Create();
            builder.Start(ref scope);
            return scope.Result;
        }

        private ValueTask<bool> MoveNextSlowCore(
            TakeBufferedResult preScan,
            SequencePosition preScanOversizedNextStart)
        {
            try
            {
                if (!validated)
                {
                    completed = true;
                    ArgumentNullException.ThrowIfNull(reader);
                    ArgumentNullException.ThrowIfNull(options);
                    options.Validate();
                    completed = false;
                    validated = true;
                }

                cancellationToken.ThrowIfCancellationRequested();

                while (true)
                {
                    BufferedStep step;
                    JsonlLine next;
                    if (preScan != TakeBufferedResult.None)
                    {
                        TakeBufferedResult initialTake = preScan;
                        SequencePosition initialOversizedNextStart = preScanOversizedNextStart;
                        preScan = TakeBufferedResult.None;
                        preScanOversizedNextStart = default;
                        step = CompleteBufferedStep(initialTake, initialOversizedNextStart, out next);
                    }
                    else
                    {
                        if (!hasBufferedRead)
                        {
                            DrainAbandonedPendingReadIfCompleted();
                            ValueTask<ReadResult> readTask = reader.ReadAsync(cancellationToken);
                            if (!readTask.IsCompleted)
                            {
                                return (pendingRead ??= new PipePendingRead<Enumerator>(this)).Start(
                                    readTask.ConfigureAwait(false).GetAwaiter(),
                                    cancellationToken);
                            }

                            ProcessReadResult(readTask.Result);
                        }

                        step = TryAdvanceBuffered(out next);
                    }

                    if (step == BufferedStep.Produced)
                    {
                        Current = next;
                        return ValueTask.FromResult(true);
                    }

                    if (step == BufferedStep.Completed)
                    {
                        return ValueTask.FromResult(false);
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

        private struct MoveNextSlowScope(
            Enumerator owner,
            TakeBufferedResult preScan,
            SequencePosition preScanOversizedNextStart) : IAsyncStateMachine
        {
            public ValueTask<bool> Result;

            public void MoveNext() => Result = owner.MoveNextSlowCore(preScan, preScanOversizedNextStart);
            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }

        private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
        {
            var builder = AsyncValueTaskMethodBuilder<bool>.Create();
            builder.SetException(oce);
            return builder.Task;
        }

        private void ProcessReadResult(ReadResult result)
        {
            if (result.IsCanceled)
            {
                reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                cancellationToken.ThrowIfCancellationRequested();
            }

            bufferedData = result.Buffer;
            bufferedExamined = result.Buffer.End;
            bufferedIsCompleted = result.IsCompleted;
            bufferedIsTrustedMemory = IsTrustedSingleSegment(result.Buffer);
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

        PipeReader IPipePendingReadHost.PipeReader => reader;
        bool IPipePendingReadHost.HasCompletedPipeReader => false;

        void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
        {
            abandonedPendingRead = keepForDeferredDrain ? pendingRead : null;
            pendingRead = null;
        }

        private void DrainAbandonedPendingReadIfCompleted()
        {
            if (abandonedPendingRead is { } abandoned && abandoned.TryDrainCompleted())
            {
                abandonedPendingRead = null;
            }
        }

        void IPipePendingReadHost.OnPendingReadAborted(bool preserveRowResult, bool pendingResult)
        {
            if (preserveRowResult)
            {
                hasDeferredResult = true;
                deferredResult = pendingResult;
                deferredLine = pendingResult ? Current : default;
            }
            else
            {
                hasDeferredResult = false;
                deferredResult = false;
                deferredLine = default;
            }

            Current = default;
        }

        void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken cancellationToken)
            => ProcessReadResult(result);

        bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken cancellationToken, out bool hasRow)
        {
            if (!hasBufferedRead)
            {
                hasRow = false;
                return false;
            }

            BufferedStep step = TryAdvanceBuffered(out JsonlLine next);
            if (step == BufferedStep.Produced)
            {
                Current = next;
                hasRow = true;
                return true;
            }

            if (step == BufferedStep.Completed)
            {
                hasRow = false;
                return true;
            }

            hasRow = false;
            return false;
        }

        private TakeBufferedResult TryTakeBufferedLine(out JsonlLine nextLine, out SequencePosition oversizedNextStart)
        {
            var candidate = bufferedData;
            if (TryReadLine(ref candidate, out ReadOnlySequence<byte> lineSeq))
            {
                if (lineSeq.Length > options.MaxLineSizeBytes)
                {
                    nextLine = default;
                    oversizedNextStart = candidate.Start;
                    return TakeBufferedResult.OversizedTerminated;
                }

                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(lineSeq, stripUtf8Bom: !firstLineEmitted, ref rentedLineBuffer);
                firstLineEmitted = true;
                bufferedData = candidate;
                lineNumber++;
                nextLine = new JsonlLine(utf8, lineNumber);
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            if (bufferedIsCompleted && !bufferedData.IsEmpty && bufferedData.Length <= options.MaxLineSizeBytes)
            {
                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(bufferedData, stripUtf8Bom: !firstLineEmitted, ref rentedLineBuffer);
                firstLineEmitted = true;
                // Keep hasBufferedRead true until the next MoveNextAsync or DisposeAsync so the borrowed pipe segment stays valid.
                bufferedData = bufferedData.Slice(bufferedData.Length);
                lineNumber++;
                nextLine = new JsonlLine(utf8, lineNumber);
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            nextLine = default;
            oversizedNextStart = default;
            return TakeBufferedResult.IncompleteOrEof;
        }

        private BufferedStep TryAdvanceBuffered(out JsonlLine nextLine)
        {
            TakeBufferedResult takeResult = TryTakeBufferedLine(out nextLine, out SequencePosition oversizedNextStart);
            if (takeResult == TakeBufferedResult.Produced)
            {
                return BufferedStep.Produced;
            }

            return CompleteBufferedStep(takeResult, oversizedNextStart, out nextLine);
        }

        private BufferedStep CompleteBufferedStep(
            TakeBufferedResult takeResult,
            SequencePosition oversizedNextStart,
            out JsonlLine nextLine)
        {
            if (takeResult == TakeBufferedResult.OversizedTerminated)
            {
                completed = true;
                ReleaseBufferedRead(oversizedNextStart, bufferedExamined);
                throw new JsonlException(
                    JsonlErrorCode.LineTooLong,
                    string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                    lineNumber + 1);
            }

            if (bufferedIsCompleted)
            {
                if (!bufferedData.IsEmpty)
                {
                    completed = true;
                    ReleaseBufferedRead(bufferedData.End, bufferedData.End);
                    throw new JsonlException(
                        JsonlErrorCode.LineTooLong,
                        string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                        lineNumber + 1);
                }

                ReleaseBufferedRead(bufferedData.End, bufferedData.End);
                completed = true;
                nextLine = default;
                return BufferedStep.Completed;
            }

            // A CR at the limit may be the first half of a split CRLF delimiter.
            // Keep that one byte until LF arrives; completed lines still enforce the limit.
            bool pendingCrLf = bufferedData.Length == (long)options.MaxLineSizeBytes + 1 &&
                TryGetLastByte(bufferedData, out byte lastByte) && lastByte == CR;
            if (bufferedData.Length > options.MaxLineSizeBytes && !pendingCrLf)
            {
                completed = true;
                ReleaseBufferedRead(bufferedData.Start, bufferedExamined);
                throw new JsonlException(
                    JsonlErrorCode.LineTooLong,
                    string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                    lineNumber + 1);
            }

            ReleaseBufferedRead(bufferedData.Start, bufferedExamined);
            nextLine = default;
            return BufferedStep.NeedMoreData;
        }

        private void ReleaseBufferedRead(SequencePosition consumed, SequencePosition examined)
        {
            if (!hasBufferedRead)
            {
                return;
            }

            hasBufferedRead = false;
            bufferedIsTrustedMemory = false;
            bufferedIsCompleted = false;
            bufferedData = default;
            bufferedExamined = default;
            reader.AdvanceTo(consumed, examined);
        }

        public ValueTask DisposeAsync()
        {
            var scope = new DisposeScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
            return scope.Result;
        }

        private ValueTask DisposeCore()
        {
            if (pendingRead is { IsInFlight: true })
            {
                return ValueTask.FromException(
                    new NotSupportedException("Cannot dispose an async enumerator while MoveNextAsync is still in progress."));
            }

            completed = true;
            hasDeferredResult = false;
            deferredResult = false;
            deferredLine = default;
            Current = default;

            CancellationTokenSource? ctsToDispose = linkedCancellationSource;
            linkedCancellationSource = null;

            try
            {
                DrainAbandonedPendingReadIfCompleted();
                if (hasBufferedRead)
                {
                    ReleaseBufferedRead(bufferedData.Start, bufferedData.Start);
                }

                return default;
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
                if (rentedLineBuffer is { } bufferToReturn)
                {
                    rentedLineBuffer = null;
                    ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
                }

                ctsToDispose?.Dispose();
            }
        }

        private struct DisposeScope(Enumerator owner) : IAsyncStateMachine
        {
            public ValueTask Result;

            public void MoveNext() => Result = owner.DisposeCore();
            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }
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
        bool stripUtf8Bom,
        ref byte[]? rentedBuffer)
    {
        if (seq.IsSingleSegment)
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

        return CopyMultiSegmentLine(seq, stripUtf8Bom, ref rentedBuffer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlyMemory<byte> CopyMultiSegmentLine(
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
