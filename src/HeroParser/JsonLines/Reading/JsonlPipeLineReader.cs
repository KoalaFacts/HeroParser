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
internal readonly struct JsonlPipeLineReader(PipeReader reader, JsonlReadOptions options)
{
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

    internal sealed class LineEnumerator : IAsyncEnumerator<JsonlLine>, IPipePendingReadHost
    {
        private const int STATE_IDLE = 0;
        private const int STATE_ACTIVE = 1;
        private const int STATE_PENDING = 2;
        private const int STATE_DISPOSED = 3;
        private const int STATE_AWAITING_GET_RESULT = 4;

        private const byte FLAG_VALIDATED = 1 << 0;
        private const byte FLAG_FIRST_LINE_EMITTED = 1 << 1;
        private const byte FLAG_COMPLETED = 1 << 2;
        private const byte FLAG_RETAINED_TRUSTED_TAIL = 1 << 3;
        private const byte FLAG_SUPPRESS_CLEANUP_FAILURE = 1 << 4;

        private readonly PipeReader reader;
        private readonly JsonlReadOptions options;
        private ColdAsyncState? asyncState;
        private byte[]? rentedLineBuffer;
        private readonly CancellationToken cancellationToken;

        private ReadOnlySequence<byte> bufferedData;
        private long lineNumber;
        private int lifecycleState;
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

        private bool RetainedTrustedTail
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (lifecycleFlags & FLAG_RETAINED_TRUSTED_TAIL) != 0;
            set => SetLifecycleFlag(FLAG_RETAINED_TRUSTED_TAIL, value);
        }

        private bool SuppressCleanupFailure
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (lifecycleFlags & FLAG_SUPPRESS_CLEANUP_FAILURE) != 0;
            set => SetLifecycleFlag(FLAG_SUPPRESS_CLEANUP_FAILURE, value);
        }

        internal void SuppressCleanupFailureOnDispose()
            => SetLifecycleFlag(FLAG_SUPPRESS_CLEANUP_FAILURE, true);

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
                var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    methodCancellationToken,
                    enumeratorCancellationToken);
                asyncState = new ColdAsyncState { LinkedCancellationSource = linkedCts };
                cancellationToken = linkedCts.Token;
            }
        }

        public JsonlLine Current { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask<bool> MoveNextAsync()
        {
            int prevLifecycle = Interlocked.CompareExchange(ref lifecycleState, STATE_ACTIVE, STATE_IDLE);
            if (prevLifecycle == STATE_DISPOSED)
            {
                return ValueTask.FromResult(false);
            }

            if (prevLifecycle != STATE_IDLE)
            {
                return ValueTask.FromException<bool>(
                    new NotSupportedException("Concurrent MoveNextAsync calls are not supported."));
            }

            Current = default;

            if (Completed)
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
                return ValueTask.FromResult(false);
            }

            if (!cancellationToken.IsCancellationRequested && SuppressCleanupFailure)
            {
                SuppressCleanupFailure = false;
            }

            bool incompleteSingleSegment = false;
            if (Validated
                && !cancellationToken.IsCancellationRequested
                && asyncState is not { HasDeferredResult: true }
                && hasBufferedRead
                && bufferedIsTrustedMemory
                && TryTakeTrustedSingleSegmentLine(out JsonlLine next, out incompleteSingleSegment))
            {
                Current = next;
                Volatile.Write(ref lifecycleState, STATE_IDLE);
                return ValueTask.FromResult(true);
            }

            return MoveNextSlow(incompleteSingleSegment);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryTakeTrustedSingleSegmentLine(out JsonlLine nextLine, out bool incompleteSingleSegment)
        {
            if (!bufferedData.IsSingleSegment)
            {
                nextLine = default;
                incompleteSingleSegment = false;
                return false;
            }

            ReadOnlyMemory<byte> first = bufferedData.First;
            ReadOnlySpan<byte> span = first.Span;
            int lfIndex = span.IndexOf(LF);
            if (lfIndex < 0)
            {
                nextLine = default;
                incompleteSingleSegment = true;
                return false;
            }

            int lineLength = lfIndex > 0 && span[lfIndex - 1] == CR ? lfIndex - 1 : lfIndex;
            if (lineLength > options.MaxLineSizeBytes)
            {
                nextLine = default;
                incompleteSingleSegment = false;
                return false;
            }

            int sliceStart = 0;
            if (!FirstLineEmitted)
            {
                FirstLineEmitted = true;
                if (lineLength >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                {
                    sliceStart = 3;
                }
            }

            ReadOnlyMemory<byte> utf8 = first[sliceStart..lineLength];
            bufferedData = bufferedData.Slice(lfIndex + 1);
            lineNumber++;
            nextLine = new JsonlLine(utf8, lineNumber);
            incompleteSingleSegment = false;
            return true;
        }

        private ValueTask<bool> MoveNextSlow(bool skipSingleSegmentScan = false)
        {
            var scope = new MoveNextSlowScope(this, skipSingleSegmentScan);
            var builder = AsyncValueTaskMethodBuilder<bool>.Create();
            builder.Start(ref scope);
            return scope.Result;
        }

        private ValueTask<bool> MoveNextSlowCore(bool skipSingleSegmentScan)
        {
            bool handedOffToPending = false;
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

                if (asyncState is { HasDeferredResult: true } deferredCold)
                {
                    deferredCold.HasDeferredResult = false;
                    if (deferredCold.DeferredResult)
                    {
                        Current = deferredCold.DeferredLine;
                        deferredCold.DeferredLine = default;
                        return ValueTask.FromResult(true);
                    }

                    deferredCold.DeferredLine = default;
                    Completed = true;
                    return ValueTask.FromResult(false);
                }

                while (true)
                {
                    if (!hasBufferedRead)
                    {
                        if (asyncState is { AbandonedPendingRead: { } abandoned } abCold)
                        {
                            if (abandoned.TryDrainOrGetActiveDrainTask(out Task? activeDrainTask))
                            {
                                abCold.AbandonedPendingRead = null;
                            }
                            else if (activeDrainTask is not null)
                            {
                                Volatile.Write(ref lifecycleState, STATE_PENDING);
                                handedOffToPending = true;
                                return WaitForAbandonedDrainAndMoveNextAsync(activeDrainTask);
                            }
                            else
                            {
                                throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                            }
                        }

                        if (!PipeAbandonedReadRegistry.TryDrainOrGetActiveDrainTask(reader, out Task? sharedDrainTask))
                        {
                            if (sharedDrainTask is not null)
                            {
                                Volatile.Write(ref lifecycleState, STATE_PENDING);
                                handedOffToPending = true;
                                return WaitForAbandonedDrainAndMoveNextAsync(sharedDrainTask);
                            }

                            throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                        }

                        ValueTask<ReadResult> readTask = ReplayUnadvancedOrReadAsync(out bool completedWithoutRead);
                        if (completedWithoutRead)
                        {
                            Completed = true;
                            return ValueTask.FromResult(false);
                        }
                        if (!readTask.IsCompleted)
                        {
                            ColdAsyncState cold = asyncState ??= new ColdAsyncState();
                            PipePendingRead<LineEnumerator> pending = cold.PendingRead is { CanReuse: true } reusable
                                ? reusable
                                : (cold.PendingRead = new PipePendingRead<LineEnumerator>(this));
                            Volatile.Write(ref lifecycleState, STATE_PENDING);
                            handedOffToPending = true;
                            try
                            {
                                return pending.Start(
                                    readTask.ConfigureAwait(false).GetAwaiter(),
                                    cancellationToken);
                            }
                            catch
                            {
                                Volatile.Write(ref lifecycleState, STATE_IDLE);
                                throw;
                            }
                        }

                        ProcessReadResult(readTask.Result);
                    }

                    BufferedStep step = TryAdvanceBuffered(out JsonlLine next, skipSingleSegmentScan);
                    skipSingleSegmentScan = false;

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
                if (ex is JsonlException or IOException)
                {
                    SuppressCleanupFailureOnDispose();
                }

                return ValueTask.FromException<bool>(ex);
            }
            finally
            {
                if (!handedOffToPending)
                {
                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                }
            }
        }

        private async ValueTask<bool> WaitForAbandonedDrainAndMoveNextAsync(Task activeDrainTask)
        {
            try
            {
                await activeDrainTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (asyncState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
                {
                    cold.AbandonedPendingRead = null;
                }
            }
            catch
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
                throw;
            }

            Volatile.Write(ref lifecycleState, STATE_ACTIVE);
            return await MoveNextSlow().ConfigureAwait(false);
        }

        private struct MoveNextSlowScope(LineEnumerator owner, bool skipSingleSegmentScan) : IAsyncStateMachine
        {
            public ValueTask<bool> Result;

            public void MoveNext() => Result = owner.MoveNextSlowCore(skipSingleSegmentScan);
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
            ReadOnlySequence<byte> prevTrusted = RetainedTrustedTail ? bufferedData : default;
            RetainedTrustedTail = false;
            bufferedData = default;

            if (result.IsCanceled)
            {
                ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
                throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                ReleaseOrRetainUnadvancedRead(result.Buffer.Start);
                cancellationToken.ThrowIfCancellationRequested();
            }

            bufferedIsTrustedMemory = new PipeBufferWindow(result.Buffer).IsTrustedMemory(prevTrusted);
            bufferedData = result.Buffer;
            bufferedIsCompleted = result.IsCompleted;
            hasBufferedRead = true;
        }

        PipeReader IPipePendingReadHost.PipeReader => reader;
        bool IPipePendingReadHost.HasCompletedPipeReader => false;
        void IPipePendingReadHost.OnPendingReadAwaitingGetResult() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
        void IPipePendingReadHost.OnPendingReadCompleted() => _ = Interlocked.CompareExchange(ref lifecycleState, STATE_IDLE, STATE_AWAITING_GET_RESULT);
        void IPipePendingReadHost.OnPendingReadFaulted(Exception exception)
        {
            if (exception is JsonlException or IOException)
            {
                SuppressCleanupFailureOnDispose();
            }
        }

        void IPipePendingReadHost.DetachPendingRead(bool keepForDeferredDrain)
        {
            if (keepForDeferredDrain)
            {
                ColdAsyncState cold = asyncState ??= new ColdAsyncState();
                cold.AbandonedPendingRead = cold.PendingRead ?? cold.AbandonedPendingRead;
                cold.PendingRead = null;
            }
            else if (asyncState is not null)
            {
                asyncState.AbandonedPendingRead = null;
                asyncState.PendingRead = null;
            }
        }

        private void DrainAbandonedPendingReadIfCompleted()
        {
            if (asyncState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
            {
                cold.AbandonedPendingRead = null;
            }

            PipeAbandonedReadRegistry.DrainCompleted(reader, asyncState?.AbandonedPendingRead);
        }

        void IPipePendingReadHost.OnPendingReadAborted(bool preserveRowResult, bool pendingResult)
        {
            if (preserveRowResult)
            {
                ColdAsyncState cold = asyncState ??= new ColdAsyncState();
                cold.HasDeferredResult = true;
                cold.DeferredResult = pendingResult;
                cold.DeferredLine = pendingResult ? Current : default;
            }
            else if (asyncState is not null)
            {
                asyncState.HasDeferredResult = false;
                asyncState.DeferredResult = false;
                asyncState.DeferredLine = default;
            }

            Current = default;
        }

        void IPipePendingReadHost.ProcessPendingReadResult(ReadResult result, CancellationToken token)
            => ProcessReadResult(result);

        bool IPipePendingReadHost.TryAdvancePendingBuffered(CancellationToken token, out bool hasRow)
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

                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(lineSeq, bufferedIsTrustedMemory, stripUtf8Bom: !FirstLineEmitted, ref rentedLineBuffer);
                FirstLineEmitted = true;
                bufferedData = candidate;
                lineNumber++;
                nextLine = new JsonlLine(utf8, lineNumber);
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            if (bufferedIsCompleted && !bufferedData.IsEmpty && bufferedData.Length <= options.MaxLineSizeBytes)
            {
                nextLine = TakeTrailingCompletedLine();
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            nextLine = default;
            oversizedNextStart = default;
            return TakeBufferedResult.IncompleteOrEof;
        }

        private JsonlLine TakeTrailingCompletedLine()
        {
            ReadOnlyMemory<byte> utf8 = BorrowLineMemory(bufferedData, bufferedIsTrustedMemory, stripUtf8Bom: !FirstLineEmitted, ref rentedLineBuffer);
            FirstLineEmitted = true;
            // Keep hasBufferedRead true until the next MoveNextAsync or DisposeAsync so the borrowed pipe segment stays valid.
            bufferedData = bufferedData.Slice(bufferedData.Length);
            lineNumber++;
            return new JsonlLine(utf8, lineNumber);
        }

        private BufferedStep TryAdvanceBuffered(out JsonlLine nextLine, bool skipSingleSegmentScan = false)
        {
            if (skipSingleSegmentScan)
            {
                if (bufferedIsCompleted && !bufferedData.IsEmpty && bufferedData.Length <= options.MaxLineSizeBytes)
                {
                    nextLine = TakeTrailingCompletedLine();
                    return BufferedStep.Produced;
                }

                return CompleteBufferedStep(TakeBufferedResult.IncompleteOrEof, default, out nextLine);
            }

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
                ReleaseBufferedReadSuppressingErrors(oversizedNextStart, bufferedData.End);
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
                    ReleaseBufferedReadSuppressingErrors(bufferedData.End, bufferedData.End);
                    throw new JsonlException(
                        JsonlErrorCode.LineTooLong,
                        string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                        lineNumber + 1);
                }

                ReleaseBufferedRead(bufferedData.End, bufferedData.End, markCompleted: true);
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
                ReleaseBufferedReadSuppressingErrors(bufferedData.Start, bufferedData.End);
                throw new JsonlException(
                    JsonlErrorCode.LineTooLong,
                    string.Create(CultureInfo.InvariantCulture, $"A single line exceeds the configured MaxLineSizeBytes of {options.MaxLineSizeBytes:N0} bytes."),
                    lineNumber + 1);
            }

            ReleaseBufferedRead(bufferedData.Start, bufferedData.End);
            nextLine = default;
            return BufferedStep.NeedMoreData;
        }

        private ValueTask<ReadResult> ReplayUnadvancedOrReadAsync(out bool completedWithoutRead)
        {
            if (asyncState is not { HasUnadvancedRead: true } unadvanced)
            {
                completedWithoutRead = false;
                return reader.ReadAsync(cancellationToken);
            }

            return PipeAbandonedReadRegistry.ReplayUnadvancedOrReadAsync(
                reader,
                ref unadvanced.HasUnadvancedRead,
                ref unadvanced.UnadvancedConsumed,
                ref unadvanced.UnadvancedExamined,
                ref unadvanced.UnadvancedWasCompleted,
                cancellationToken,
                out completedWithoutRead,
                unadvanced);
        }

        private void ReleaseOrRetainUnadvancedRead(SequencePosition position)
        {
            try
            {
                reader.AdvanceTo(position, position);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                ColdAsyncState cold = asyncState ??= new ColdAsyncState();
                cold.HasUnadvancedRead = true;
                cold.UnadvancedConsumed = position;
                cold.UnadvancedExamined = position;
                cold.UnadvancedWasCompleted = false;
            }
        }

        private void ReleaseBufferedReadSuppressingErrors(SequencePosition consumed, SequencePosition examined)
        {
            try
            {
                ReleaseBufferedRead(consumed, examined);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Preserve the primary LineTooLong failure; ReleaseBufferedRead has already retained unadvanced positions.
            }
        }

        private void ReleaseBufferedRead(SequencePosition consumed, SequencePosition examined, bool markCompleted = false)
        {
            if (!hasBufferedRead)
            {
                return;
            }

            ReadOnlySequence<byte> nextRetained = !consumed.Equals(examined)
                && bufferedIsTrustedMemory
                && consumed.GetObject() is ReadOnlySequenceSegment<byte> consumedSeg
                && examined.GetObject() is ReadOnlySequenceSegment<byte> examinedSeg
                ? new ReadOnlySequence<byte>(consumedSeg, consumed.GetInteger(), examinedSeg, examined.GetInteger())
                : default;
            bool retainTrusted = nextRetained.Start.GetObject() is not null;

            hasBufferedRead = false;
            bufferedIsTrustedMemory = false;
            bufferedIsCompleted = false;
            RetainedTrustedTail = retainTrusted;
            bufferedData = nextRetained;
            try
            {
                reader.AdvanceTo(consumed, examined);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                RetainedTrustedTail = false;
                bufferedData = default;
                if (!markCompleted
                    && (PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(consumed)
                        || PipeAbandonedReadRegistry.IsSegmentAlreadyFreed(examined)))
                {
                    throw;
                }

                ColdAsyncState cold = asyncState ??= new ColdAsyncState();
                cold.HasUnadvancedRead = true;
                cold.UnadvancedConsumed = consumed;
                cold.UnadvancedExamined = examined;
                cold.UnadvancedWasCompleted = markCompleted;
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            var scope = new DisposeScope(this);
            var builder = AsyncValueTaskMethodBuilder.Create();
            builder.Start(ref scope);
            return scope.Result;
        }

        private static int TryTransitionToDisposed(ref int lifecycleState)
        {
            while (true)
            {
                int state = Volatile.Read(ref lifecycleState);
                if (state is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
                {
                    return state;
                }

                if (Interlocked.CompareExchange(ref lifecycleState, STATE_DISPOSED, state) == state)
                {
                    return state;
                }
            }
        }

        private ValueTask DisposeCore()
        {
            int prevLifecycle = TryTransitionToDisposed(ref lifecycleState);
            if (prevLifecycle == STATE_DISPOSED)
            {
                DrainAbandonedPendingReadIfCompleted();
                ExceptionDispatchInfo? repeatReleaseFailure = null;
                Task? pendingUnadvancedRelease = null;
                if (asyncState is { HasUnadvancedRead: true } repeatUnadvanced)
                {
                    SequencePosition consumed = repeatUnadvanced.UnadvancedConsumed;
                    bool wasCompleted = repeatUnadvanced.UnadvancedWasCompleted;
                    repeatUnadvanced.HasUnadvancedRead = false;
                    repeatUnadvanced.UnadvancedConsumed = default;
                    repeatUnadvanced.UnadvancedExamined = default;
                    repeatUnadvanced.UnadvancedWasCompleted = false;
                    if (!PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted, out Exception? repeatReleaseError, repeatUnadvanced, out pendingUnadvancedRelease))
                    {
                        repeatUnadvanced.RestoreUnadvancedRead(consumed, consumed, wasCompleted);
                        if (!SuppressCleanupFailure && repeatReleaseError is not null)
                        {
                            repeatReleaseFailure = ExceptionDispatchInfo.Capture(repeatReleaseError);
                        }
                    }
                }

                _ = PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, asyncState?.AbandonedPendingRead, out Task? inFlightDrainTask);
                if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, inFlightDrainTask) is { } combinedDrainTask)
                {
                    return WaitForActiveDrainOnDisposeAsync(this, combinedDrainTask, repeatReleaseFailure);
                }

                if (repeatReleaseFailure is not null)
                {
                    if (repeatReleaseFailure.SourceException is OperationCanceledException oce)
                    {
                        var cancelBuilder = AsyncValueTaskMethodBuilder.Create();
                        cancelBuilder.SetException(oce);
                        return cancelBuilder.Task;
                    }

                    return ValueTask.FromException(repeatReleaseFailure.SourceException);
                }

                return default;
            }

            if (prevLifecycle is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
            {
                return ValueTask.FromException(
                    new NotSupportedException("Cannot dispose an async enumerator while MoveNextAsync is still in progress."));
            }

            Completed = true;
            RetainedTrustedTail = false;
            if (asyncState is { } cold)
            {
                cold.HasDeferredResult = false;
                cold.DeferredResult = false;
                cold.DeferredLine = default;
            }
            Current = default;

            bool handedOff = false;
            ExceptionDispatchInfo? releaseFailure = null;
            try
            {
                DrainAbandonedPendingReadIfCompleted();
                Task? pendingUnadvancedRelease = null;
                if (hasBufferedRead)
                {
                    try
                    {
                        ReleaseBufferedRead(bufferedData.Start, bufferedData.Start);
                    }
                    catch (Exception ex) when (ex is not StackOverflowException)
                    {
                        if (!SuppressCleanupFailure)
                        {
                            releaseFailure = ExceptionDispatchInfo.Capture(ex);
                        }
                    }
                }
                else if (asyncState is { HasUnadvancedRead: true } unadvanced)
                {
                    SequencePosition consumed = unadvanced.UnadvancedConsumed;
                    bool wasCompleted = unadvanced.UnadvancedWasCompleted;
                    unadvanced.HasUnadvancedRead = false;
                    unadvanced.UnadvancedConsumed = default;
                    unadvanced.UnadvancedExamined = default;
                    unadvanced.UnadvancedWasCompleted = false;
                    if (!PipeAbandonedReadRegistry.TryReleaseUnadvancedRead(reader, ref consumed, wasCompleted, out Exception? releaseError, unadvanced, out pendingUnadvancedRelease))
                    {
                        unadvanced.RestoreUnadvancedRead(consumed, consumed, wasCompleted);
                        if (!SuppressCleanupFailure && releaseError is not null)
                        {
                            releaseFailure = ExceptionDispatchInfo.Capture(releaseError);
                        }
                    }
                }

                bufferedData = default;
                _ = PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(reader, asyncState?.AbandonedPendingRead, out Task? activeDrainTask);
                if (PipeAbandonedReadRegistry.CombineDrainTasks(pendingUnadvancedRelease, activeDrainTask) is { } combinedDrainTask)
                {
                    handedOff = true;
                    return WaitForActiveDrainOnDisposeAsync(this, combinedDrainTask, releaseFailure);
                }

                if (!SuppressCleanupFailure)
                {
                    releaseFailure?.Throw();
                }

                return default;
            }
            catch (OperationCanceledException oce)
            {
                if (SuppressCleanupFailure)
                {
                    return default;
                }

                var builder = AsyncValueTaskMethodBuilder.Create();
                builder.SetException(oce);
                return builder.Task;
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                if (SuppressCleanupFailure)
                {
                    return default;
                }

                return ValueTask.FromException(ex);
            }
            finally
            {
                RetainedTrustedTail = false;
                bufferedData = default;
                if (rentedLineBuffer is { } bufferToReturn)
                {
                    rentedLineBuffer = null;
                    ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
                }

                if (!handedOff)
                {
                    asyncState?.DisposeLinkedCancellation();
                }
            }
        }

        private static async ValueTask WaitForActiveDrainOnDisposeAsync(
            LineEnumerator owner,
            Task activeDrainTask,
            ExceptionDispatchInfo? releaseFailure)
        {
            try
            {
                Task? pendingDrain = activeDrainTask;
                while (pendingDrain is not null)
                {
                    await pendingDrain.ConfigureAwait(false);
                    if (PipeAbandonedReadRegistry.TryWaitForInFlightAdvance(owner.reader, owner.asyncState?.AbandonedPendingRead, out pendingDrain))
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException && owner.SuppressCleanupFailure)
            {
                _ = ex;
            }
            finally
            {
                owner.DrainAbandonedPendingReadIfCompleted();
                owner.asyncState?.DisposeLinkedCancellation();
            }

            if (!owner.SuppressCleanupFailure)
            {
                releaseFailure?.Throw();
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
