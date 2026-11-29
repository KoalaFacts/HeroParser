using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;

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

    private sealed class Enumerator : IAsyncEnumerator<JsonlLine>
    {
        private readonly PipeReader reader;
        private readonly JsonlReadOptions options;
        private CancellationTokenSource? linkedCancellationSource;
        private readonly CancellationToken cancellationToken;

        private PendingRead? pendingRead;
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
                            ValueTask<ReadResult> readTask = reader.ReadAsync(cancellationToken);
                            if (!readTask.IsCompleted)
                            {
                                return (pendingRead ??= new PendingRead(this)).Start(readTask.ConfigureAwait(false).GetAwaiter());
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

        private sealed class PendingRead : IValueTaskSource<bool>
        {
            private const int HANDOFF_NONE = 0;
            private const int HANDOFF_REGISTERING = 1;
            private const int HANDOFF_CONTINUE = 2;
            private const int HANDOFF_DONE_RESULT = 3;
            private const int HANDOFF_DONE_EXCEPTION = 4;
            private const int HANDOFF_ABORTED = 5;
            private const int HANDOFF_CALLBACK_ACTIVE = 6;
            private const int HANDOFF_ABORT_REQUESTED = 7;
            private const int HANDOFF_ABORT_DRAINING = 8;

            private static readonly ContextCallback registerInContext = static state =>
            {
                var self = (PendingRead)state!;
                self.readAwaiter.OnCompleted(self.onReadCompleted);
            };

            private readonly Enumerator owner;
            private readonly Action onReadCompleted;
            private ManualResetValueTaskSourceCore<bool> core;
            private ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter readAwaiter;
            private ExecutionContext? pendingExecutionContext;
            private bool pendingFlowSuppressed;
            private int handoffState;
            private bool pendingResult;
            private Exception? pendingException;
            private Exception? abortedException;

            public PendingRead(Enumerator owner)
            {
                this.owner = owner;
                onReadCompleted = OnReadCompleted;
            }

            public ValueTask<bool> Start(ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter awaiter)
            {
                core.Reset();
                core.RunContinuationsAsynchronously = false;
                readAwaiter = awaiter;
                pendingExecutionContext = null;
                pendingFlowSuppressed = false;
                abortedException = null;
                Volatile.Write(ref handoffState, HANDOFF_NONE);
                short token = core.Version;
                if (TryRegisterAwaiterLoop(out bool result, out Exception? exception))
                {
                    if (exception is not null)
                    {
                        CompleteException(exception);
                    }
                    else
                    {
                        CompleteResult(result);
                    }
                }

                return new ValueTask<bool>(this, token);
            }

            private bool TryRegisterAwaiterLoop(out bool result, out Exception? exception)
            {
                while (true)
                {
                    ExecutionContext? context = pendingExecutionContext;
                    bool suppressFlow = pendingFlowSuppressed;
                    pendingExecutionContext = null;
                    pendingFlowSuppressed = false;
                    Volatile.Write(ref handoffState, HANDOFF_REGISTERING);
                    try
                    {
                        if (context is not null)
                        {
                            ExecutionContext.Run(context, registerInContext, this);
                        }
                        else if (suppressFlow && !ExecutionContext.IsFlowSuppressed())
                        {
                            using (ExecutionContext.SuppressFlow())
                            {
                                readAwaiter.OnCompleted(onReadCompleted);
                            }
                        }
                        else
                        {
                            readAwaiter.OnCompleted(onReadCompleted);
                        }
                    }
                    catch (Exception ex) when (ex is not StackOverflowException)
                    {
                        int failedState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_REGISTERING);
                        if (failedState == HANDOFF_REGISTERING)
                        {
                            try
                            {
                                if (!readAwaiter.IsCompleted)
                                {
                                    owner.reader.CancelPendingRead();
                                }

                                if (readAwaiter.IsCompleted)
                                {
                                    ReadResult drained = readAwaiter.GetResult();
                                    owner.reader.AdvanceTo(drained.Buffer.Start, drained.Buffer.Start);
                                }
                            }
                            catch (Exception drainEx) when (drainEx is not StackOverflowException)
                            {
                                // Ignore drain failure and surface the original OnCompleted registration fault.
                            }

                            readAwaiter = default;
                            owner.pendingRead = null;
                            Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                            result = false;
                            exception = ex;
                            return true;
                        }

                        if (failedState == HANDOFF_CALLBACK_ACTIVE)
                        {
                            abortedException = ex;
                            int activeState = Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_REQUESTED, HANDOFF_CALLBACK_ACTIVE);
                            if (activeState == HANDOFF_CALLBACK_ACTIVE)
                            {
                                result = false;
                                exception = null;
                                return false;
                            }

                            abortedException = null;
                            failedState = activeState;
                        }

                        Volatile.Write(ref handoffState, HANDOFF_NONE);
                        if (failedState == HANDOFF_CONTINUE)
                        {
                            continue;
                        }

                        readAwaiter = default;
                        if (failedState == HANDOFF_DONE_RESULT)
                        {
                            result = pendingResult;
                            exception = null;
                            return true;
                        }

                        if (failedState == HANDOFF_DONE_EXCEPTION)
                        {
                            exception = pendingException;
                            pendingException = null;
                            result = false;
                            return true;
                        }

                        result = false;
                        exception = ex;
                        return true;
                    }

                    int state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_REGISTERING);
                    if (state == HANDOFF_REGISTERING)
                    {
                        result = false;
                        exception = null;
                        return false;
                    }

                    if (state == HANDOFF_CALLBACK_ACTIVE)
                    {
                        state = Interlocked.CompareExchange(ref handoffState, HANDOFF_NONE, HANDOFF_CALLBACK_ACTIVE);
                        if (state == HANDOFF_CALLBACK_ACTIVE)
                        {
                            result = false;
                            exception = null;
                            return false;
                        }
                    }

                    Volatile.Write(ref handoffState, HANDOFF_NONE);
                    if (state == HANDOFF_CONTINUE)
                    {
                        continue;
                    }

                    if (state == HANDOFF_DONE_RESULT)
                    {
                        result = pendingResult;
                        exception = null;
                        return true;
                    }

                    if (state == HANDOFF_DONE_EXCEPTION)
                    {
                        exception = pendingException;
                        pendingException = null;
                        result = false;
                        return true;
                    }

                    result = false;
                    exception = null;
                    return false;
                }
            }

            private void OnReadCompleted()
            {
                var scope = new CallbackScope(this);
                var builder = AsyncValueTaskMethodBuilder.Create();
                builder.Start(ref scope);
            }

            private Exception ConsumeAbortException(bool preserveRowResult = false)
            {
                owner.pendingRead = null;
                if (preserveRowResult)
                {
                    owner.hasDeferredResult = true;
                    owner.deferredResult = pendingResult;
                    owner.deferredLine = pendingResult ? owner.Current : default;
                }
                else
                {
                    owner.hasDeferredResult = false;
                    owner.deferredResult = false;
                    owner.deferredLine = default;
                }

                owner.Current = default;
                readAwaiter = default;
                Exception abortEx = abortedException!;
                abortedException = null;
                Volatile.Write(ref handoffState, HANDOFF_ABORTED);
                return abortEx;
            }

            private bool TryBeginAbortDrain(out Exception? abortFailure)
            {
                try
                {
                    if (!readAwaiter.IsCompleted)
                    {
                        owner.reader.CancelPendingRead();
                    }

                    if (readAwaiter.IsCompleted)
                    {
                        ReadResult drained = readAwaiter.GetResult();
                        owner.reader.AdvanceTo(drained.Buffer.Start, drained.Buffer.Start);
                        abortFailure = ConsumeAbortException();
                        return true;
                    }

                    readAwaiter.OnCompleted(onReadCompleted);
                    abortFailure = null;
                    return false;
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_REQUESTED) == HANDOFF_ABORT_REQUESTED)
                    {
                        abortFailure = ConsumeAbortException();
                        return true;
                    }

                    abortFailure = null;
                    return false;
                }
            }

            private void OnReadCompletedCore()
            {
                int entryState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CALLBACK_ACTIVE, HANDOFF_REGISTERING);
                if (entryState is HANDOFF_ABORTED or HANDOFF_ABORT_DRAINING)
                {
                    return;
                }

                if (entryState == HANDOFF_ABORT_REQUESTED)
                {
                    if (Interlocked.CompareExchange(ref handoffState, HANDOFF_ABORT_DRAINING, HANDOFF_ABORT_REQUESTED) != HANDOFF_ABORT_REQUESTED)
                    {
                        return;
                    }

                    Exception abortEx;
                    try
                    {
                        ReadResult drained = readAwaiter.GetResult();
                        owner.reader.AdvanceTo(drained.Buffer.Start, drained.Buffer.Start);
                    }
                    catch (Exception ex) when (ex is not StackOverflowException)
                    {
                        // Ignore drain failure and surface the original OnCompleted registration fault.
                    }
                    finally
                    {
                        abortEx = ConsumeAbortException();
                    }

                    CompleteException(abortEx);
                    return;
                }

                bool hasResult = false;
                bool completionResult = false;
                bool continueLoop = false;
                Exception? failure = null;
                Exception? abortFailure = null;
                try
                {
                    ReadResult result = readAwaiter.GetResult();
                    readAwaiter = default;
                    if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                    {
                        owner.reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                        abortFailure = ConsumeAbortException();
                    }
                    else
                    {
                        owner.ProcessReadResult(result);

                        while (true)
                        {
                            if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                            {
                                abortFailure = ConsumeAbortException();
                                break;
                            }

                            BufferedStep step = owner.TryAdvanceBuffered(out JsonlLine next);
                            if (step == BufferedStep.Produced)
                            {
                                owner.Current = next;
                                pendingResult = true;
                                int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                                if (previousState == HANDOFF_CALLBACK_ACTIVE)
                                {
                                    return;
                                }

                                if (previousState == HANDOFF_ABORT_REQUESTED)
                                {
                                    abortFailure = ConsumeAbortException(preserveRowResult: true);
                                    break;
                                }

                                hasResult = true;
                                completionResult = true;
                                break;
                            }

                            if (step == BufferedStep.Completed)
                            {
                                pendingResult = false;
                                int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_RESULT, HANDOFF_CALLBACK_ACTIVE);
                                if (previousState == HANDOFF_CALLBACK_ACTIVE)
                                {
                                    return;
                                }

                                if (previousState == HANDOFF_ABORT_REQUESTED)
                                {
                                    abortFailure = ConsumeAbortException(preserveRowResult: true);
                                    break;
                                }

                                hasResult = true;
                                completionResult = false;
                                break;
                            }

                            if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                            {
                                abortFailure = ConsumeAbortException();
                                break;
                            }

                            ValueTask<ReadResult> nextRead = owner.reader.ReadAsync(owner.cancellationToken);
                            if (!nextRead.IsCompleted)
                            {
                                readAwaiter = nextRead.ConfigureAwait(false).GetAwaiter();
                                pendingFlowSuppressed = ExecutionContext.IsFlowSuppressed();
                                pendingExecutionContext = pendingFlowSuppressed ? null : ExecutionContext.Capture();
                                int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_CONTINUE, HANDOFF_CALLBACK_ACTIVE);
                                if (previousState == HANDOFF_CALLBACK_ACTIVE)
                                {
                                    return;
                                }

                                pendingExecutionContext = null;
                                pendingFlowSuppressed = false;
                                if (previousState == HANDOFF_ABORT_REQUESTED)
                                {
                                    if (TryBeginAbortDrain(out abortFailure))
                                    {
                                        break;
                                    }

                                    return;
                                }

                                continueLoop = true;
                                break;
                            }

                            ReadResult nextResult = nextRead.Result;
                            if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                            {
                                owner.reader.AdvanceTo(nextResult.Buffer.Start, nextResult.Buffer.Start);
                                abortFailure = ConsumeAbortException();
                                break;
                            }

                            owner.ProcessReadResult(nextResult);
                        }
                    }
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    readAwaiter = default;
                    pendingException = ex;
                    int previousState = Interlocked.CompareExchange(ref handoffState, HANDOFF_DONE_EXCEPTION, HANDOFF_CALLBACK_ACTIVE);
                    if (previousState == HANDOFF_CALLBACK_ACTIVE)
                    {
                        return;
                    }

                    pendingException = null;
                    if (previousState == HANDOFF_ABORT_REQUESTED)
                    {
                        abortFailure = ConsumeAbortException();
                    }
                    else
                    {
                        failure = ex;
                    }
                }

                if (abortFailure is not null)
                {
                    CompleteException(abortFailure);
                }
                else if (continueLoop && TryRegisterAwaiterLoop(out bool loopResult, out Exception? loopFailure))
                {
                    if (loopFailure is not null)
                    {
                        CompleteException(loopFailure);
                    }
                    else
                    {
                        CompleteResult(loopResult);
                    }
                }
                else if (failure is not null)
                {
                    CompleteException(failure);
                }
                else if (hasResult)
                {
                    CompleteResult(completionResult);
                }
            }

            private void CompleteResult(bool result)
            {
                core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                core.SetResult(result);
            }

            private void CompleteException(Exception exception)
            {
                core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                core.SetException(exception);
            }

            public bool GetResult(short token) => core.GetResult(token);
            public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
                => PipeSynchronizationContextContinuation.OnCompleted(ref core, continuation, state, token, flags);

            private struct CallbackScope(PendingRead owner) : IAsyncStateMachine
            {
                public readonly void MoveNext() => owner.OnReadCompletedCore();
                public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
            }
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

                bufferedData = candidate;
                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(lineSeq, ref firstLineEmitted, ref rentedLineBuffer);
                lineNumber++;
                nextLine = new JsonlLine(utf8, lineNumber);
                oversizedNextStart = default;
                return TakeBufferedResult.Produced;
            }

            if (bufferedIsCompleted && !bufferedData.IsEmpty && bufferedData.Length <= options.MaxLineSizeBytes)
            {
                ReadOnlyMemory<byte> utf8 = BorrowLineMemory(bufferedData, ref firstLineEmitted, ref rentedLineBuffer);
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
            completed = true;
            hasDeferredResult = false;
            deferredResult = false;
            deferredLine = default;
            Current = default;

            CancellationTokenSource? ctsToDispose = linkedCancellationSource;
            linkedCancellationSource = null;

            try
            {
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
        ref bool firstLineEmitted,
        ref byte[]? rentedBuffer)
    {
        if (seq.IsSingleSegment)
        {
            ReadOnlyMemory<byte> memory = seq.First;
            if (!firstLineEmitted)
            {
                firstLineEmitted = true;
                ReadOnlySpan<byte> span = memory.Span;
                if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                {
                    memory = memory[3..];
                }
            }

            return memory;
        }

        return CopyMultiSegmentLine(seq, ref firstLineEmitted, ref rentedBuffer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlyMemory<byte> CopyMultiSegmentLine(
        ReadOnlySequence<byte> seq,
        ref bool firstLineEmitted,
        ref byte[]? rentedBuffer)
    {
        int length = checked((int)seq.Length);
        int offset = 0;

        if (!firstLineEmitted)
        {
            firstLineEmitted = true;
            if (length >= 3)
            {
                Span<byte> peek = stackalloc byte[3];
                seq.Slice(0, 3).CopyTo(peek);
                if (peek[0] == 0xEF && peek[1] == 0xBB && peek[2] == 0xBF)
                    offset = 3;
            }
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
