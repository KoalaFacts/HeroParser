using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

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
        => new LineEnumerator(reader, options, cancellationToken);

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

    private sealed class ColdAbortState
    {
        public PipePendingRead<LineEnumerator>? AbandonedPendingRead;
        public bool HasDeferredResult;
        public bool DeferredResult;
        public JsonlLine DeferredLine;
    }

    private sealed class LineEnumerator : IAsyncEnumerable<JsonlLine>, IAsyncEnumerator<JsonlLine>, IPipePendingReadHost
    {
        private const byte FLAG_VALIDATED = 1 << 0;
        private const byte FLAG_FIRST_LINE_EMITTED = 1 << 1;
        private const byte FLAG_COMPLETED = 1 << 2;

        private readonly PipeReader reader;
        private readonly JsonlReadOptions options;
        private readonly CancellationToken methodCancellationToken;
        private CancellationTokenSource? linkedCancellationSource;
        private CancellationToken cancellationToken;

        private PipePendingRead<LineEnumerator>? pendingRead;
        private ColdAbortState? abortState;
        private byte[]? rentedLineBuffer;
        private ReadOnlySequence<byte> bufferedData;
        private SequencePosition bufferedExamined;
        private long lineNumber;
        private int enumeratorState;
        private bool hasBufferedRead;
        private bool bufferedIsTrustedMemory;
        private bool bufferedIsCompleted;
        private byte lifecycleFlags;

        private bool Validated
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (lifecycleFlags & FLAG_VALIDATED) != 0;
            set => SetLifecycleFlag(FLAG_VALIDATED, value);
        }

        private bool FirstLineEmitted
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (lifecycleFlags & FLAG_FIRST_LINE_EMITTED) != 0;
            set => SetLifecycleFlag(FLAG_FIRST_LINE_EMITTED, value);
        }

        private bool Completed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (lifecycleFlags & FLAG_COMPLETED) != 0;
            set => SetLifecycleFlag(FLAG_COMPLETED, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetLifecycleFlag(byte flag, bool value)
        {
            if (value)
            {
                lifecycleFlags |= flag;
            }
            else
            {
                lifecycleFlags &= (byte)~flag;
            }
        }

        public LineEnumerator(
            PipeReader reader,
            JsonlReadOptions options,
            CancellationToken cancellationToken)
        {
            this.reader = reader;
            this.options = options;
            methodCancellationToken = cancellationToken;
        }

        public IAsyncEnumerator<JsonlLine> GetAsyncEnumerator(CancellationToken enumeratorCancellationToken = default)
        {
            LineEnumerator enumerator =
                Interlocked.CompareExchange(ref enumeratorState, 1, 0) == 0
                    ? this
                    : new LineEnumerator(reader, options, methodCancellationToken) { enumeratorState = 1 };

            enumerator.InitializeCancellation(enumeratorCancellationToken);
            return enumerator;
        }

        private void InitializeCancellation(CancellationToken enumeratorCancellationToken)
        {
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

            if (Completed)
            {
                return ValueTask.FromResult(false);
            }

            if (!Validated)
            {
                return MoveNextSlow();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<bool>(cancellationToken);
            }

            if (abortState is { HasDeferredResult: true } cold)
            {
                cold.HasDeferredResult = false;
                if (cold.DeferredResult)
                {
                    Current = cold.DeferredLine;
                    cold.DeferredLine = default;
                    return ValueTask.FromResult(true);
                }

                cold.DeferredLine = default;
                Completed = true;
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
                if (!Validated)
                {
                    Completed = true;
                    ArgumentNullException.ThrowIfNull(reader);
                    ArgumentNullException.ThrowIfNull(options);
                    options.Validate();
                    Completed = false;
                    Validated = true;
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
                                return (pendingRead ??= new PipePendingRead<LineEnumerator>(this)).Start(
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
            LineEnumerator owner,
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
            bufferedIsTrustedMemory = PipeMemoryTrust.IsTrusted(result.Buffer);
            hasBufferedRead = true;
        }

        PipeReader IPipePendingReadHost.PipeReader => reader;
        bool IPipePendingReadHost.HasCompletedPipeReader => false;

        void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
        {
            if (keepForDeferredDrain)
            {
                (abortState ??= new ColdAbortState()).AbandonedPendingRead = pendingRead;
            }
            else
            {
                abortState?.AbandonedPendingRead = null;
            }

            pendingRead = null;
        }

        private void DrainAbandonedPendingReadIfCompleted()
        {
            if (abortState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
            {
                cold.AbandonedPendingRead = null;
            }
        }

        void IPipePendingReadHost.OnPendingReadAborted(bool preserveRowResult, bool pendingResult)
        {
            if (preserveRowResult)
            {
                ColdAbortState cold = abortState ??= new ColdAbortState();
                cold.HasDeferredResult = true;
                cold.DeferredResult = pendingResult;
                cold.DeferredLine = pendingResult ? Current : default;
            }
            else if (abortState is not null)
            {
                abortState.HasDeferredResult = false;
                abortState.DeferredResult = false;
                abortState.DeferredLine = default;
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

                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(lineSeq, stripUtf8Bom: !FirstLineEmitted, ref rentedLineBuffer);
                FirstLineEmitted = true;
                bufferedData = candidate;
                lineNumber++;
                nextLine = new JsonlLine(utf8, lineNumber);
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            if (bufferedIsCompleted && !bufferedData.IsEmpty && bufferedData.Length <= options.MaxLineSizeBytes)
            {
                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(bufferedData, stripUtf8Bom: !FirstLineEmitted, ref rentedLineBuffer);
                FirstLineEmitted = true;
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
                Completed = true;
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
                    Completed = true;
                    ReleaseBufferedRead(bufferedData.End, bufferedData.End);
                    throw new JsonlException(
                        JsonlErrorCode.LineTooLong,
                        string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                        lineNumber + 1);
                }

                ReleaseBufferedRead(bufferedData.End, bufferedData.End);
                Completed = true;
                nextLine = default;
                return BufferedStep.Completed;
            }

            // A CR at the limit may be the first half of a split CRLF delimiter.
            // Keep that one byte until LF arrives; completed lines still enforce the limit.
            bool pendingCrLf = bufferedData.Length == (long)options.MaxLineSizeBytes + 1 &&
                TryGetLastByte(bufferedData, out byte lastByte) && lastByte == CR;
            if (bufferedData.Length > options.MaxLineSizeBytes && !pendingCrLf)
            {
                Completed = true;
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

            Completed = true;
            if (abortState is not null)
            {
                abortState.HasDeferredResult = false;
                abortState.DeferredResult = false;
                abortState.DeferredLine = default;
            }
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

        private struct DisposeScope(LineEnumerator owner) : IAsyncStateMachine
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
