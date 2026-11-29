using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;

namespace HeroParser;

internal sealed class FixedWidthPipeSequenceReader : IAsyncDisposable
{
    private readonly PipeReader reader;
    private readonly FixedWidthReadOptions options;
    private readonly bool trackSourceLineNumbers;
    private PendingRead? pendingRead;

    private bool disposed;
    private bool completed;
    private bool hasDeferredResult;
    private bool deferredResult;
    private bool bomProcessed;

    internal bool Utf8BomDetected { get; private set; }
    private bool hasCurrent;
    private bool hasBufferedRead;
    private bool bufferedIsTrustedMemory;
    private bool bufferedIsCompleted;
    private SequencePosition bufferedExamined;
    private ReadOnlySequence<byte> bufferedData;
    private ReadOnlySequence<byte> currentRowData;
    private long remainingSkipRows;
    private bool pendingHeaderRow;
    private bool captureHeaderRow;
    private int recordCount;
    private int sourceLineNumber;
    private bool previousRecordEndedWithCr;
    private long totalBytesRead;
    private long previousUnreadBytes;
    private int currentRecordNumber;
    private int currentSourceLineNumber;

    internal FixedWidthPipeSequenceReader(PipeReader reader, FixedWidthReadOptions options)
    {
        this.reader = reader;
        this.options = options;
        trackSourceLineNumbers = options.TrackSourceLineNumbers;
        remainingSkipRows = options.SkipRows;
        pendingHeaderRow = options.HasHeaderRow;
        sourceLineNumber = trackSourceLineNumbers ? 1 : 0;
        previousRecordEndedWithCr = false;
    }

    internal FixedWidthPipeSequenceRow Current
    {
        get
        {
            ThrowIfDisposed();
            if (!hasCurrent)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        if (disposed)
        {
            return ValueTask.FromException<bool>(new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader)));
        }

        // Current is invalid after any MoveNextAsync attempt, even one canceled
        // before a new PipeReader read. Buffered bytes remain available to retry.
        hasCurrent = false;
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        if (hasDeferredResult)
        {
            hasDeferredResult = false;
            if (deferredResult)
            {
                hasCurrent = true;
                return ValueTask.FromResult(true);
            }

            completed = true;
            return ValueTask.FromResult(false);
        }

        if (completed)
        {
            return ValueTask.FromResult(false);
        }

        bool releaseBufferedFirst = false;
        if (hasBufferedRead && bufferedIsTrustedMemory)
        {
            try
            {
                if (TryAdvanceBuffered(cancellationToken, allowRelease: false, out bool hasMore))
                {
                    return ValueTask.FromResult(hasMore);
                }

                releaseBufferedFirst = true;
            }
            catch (OperationCanceledException oce)
            {
                return ValueTask.FromCanceled<bool>(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : cancellationToken);
            }
            catch (FixedWidthException ex)
            {
                return ValueTask.FromException<bool>(ex);
            }
        }

        return MoveNextSlow(cancellationToken, releaseBufferedFirst);
    }

    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken, bool releaseBufferedFirst = false)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken, releaseBufferedFirst);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken, bool releaseBufferedFirst)
    {
        try
        {
            if (releaseBufferedFirst && hasBufferedRead)
            {
                bool wasCompleted = bufferedIsCompleted;
                ReleaseBufferedRead(bufferedData.Start, bufferedData.Length);
                if (wasCompleted)
                {
                    completed = true;
                    return ValueTask.FromResult(false);
                }
            }

            while (true)
            {
                if (!hasBufferedRead)
                {
                    ValueTask<ReadResult> readTask = reader.ReadAsync(cancellationToken);
                    if (!readTask.IsCompleted)
                    {
                        return (pendingRead ??= new PendingRead(this)).Start(
                            readTask.ConfigureAwait(false).GetAwaiter(),
                            cancellationToken);
                    }

                    ProcessReadResult(readTask.Result, cancellationToken);
                    if (!hasBufferedRead)
                    {
                        continue;
                    }
                }

                if (TryAdvanceBuffered(cancellationToken, allowRelease: true, out bool hasMore))
                {
                    return ValueTask.FromResult(hasMore);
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
        FixedWidthPipeSequenceReader owner,
        CancellationToken cancellationToken,
        bool releaseBufferedFirst) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSlowCore(cancellationToken, releaseBufferedFirst);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
    {
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.SetException(oce);
        return builder.Task;
    }

    private void ProcessReadResult(ReadResult result, CancellationToken cancellationToken)
    {
        if (result.IsCanceled)
        {
            // CancelPendingRead can cancel a read without canceling the caller's token.
            // Keep any buffered data unconsumed and unexamined so a retry can resume.
            reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            throw new OperationCanceledException("The underlying PipeReader read was canceled.", cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            reader.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var originalBuffer = result.Buffer;
        var newBytes = originalBuffer.Length - previousUnreadBytes;
        if (newBytes > 0)
        {
            totalBytesRead += newBytes;
            options.ValidateInputSize(totalBytesRead);
        }

        var buffer = originalBuffer;
        if (!FixedWidth.TryProcessUtf8Bom(ref buffer, result.IsCompleted, ref bomProcessed, out bool bomDetected))
        {
            reader.AdvanceTo(buffer.Start, buffer.End);
            previousUnreadBytes = buffer.Length;
            return;
        }

        if (bomDetected)
        {
            Utf8BomDetected = true;
        }

        bufferedData = buffer;
        bufferedExamined = buffer.End;
        bufferedIsCompleted = result.IsCompleted;
        bufferedIsTrustedMemory = IsTrustedSingleSegment(buffer);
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

        private readonly FixedWidthPipeSequenceReader owner;
        private readonly Action onReadCompleted;
        private ManualResetValueTaskSourceCore<bool> core;
        private ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter readAwaiter;
        private CancellationToken cancellationToken;
        private ExecutionContext? pendingExecutionContext;
        private bool pendingFlowSuppressed;
        private int handoffState;
        private bool pendingResult;
        private Exception? pendingException;
        private Exception? abortedException;

        public PendingRead(FixedWidthPipeSequenceReader owner)
        {
            this.owner = owner;
            onReadCompleted = OnReadCompleted;
        }

        public ValueTask<bool> Start(
            ConfiguredValueTaskAwaitable<ReadResult>.ConfiguredValueTaskAwaiter awaiter,
            CancellationToken cancellationToken)
        {
            core.Reset();
            core.RunContinuationsAsynchronously = false;
            this.cancellationToken = cancellationToken;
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
                        cancellationToken = default;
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
                    cancellationToken = default;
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
                if (!pendingResult)
                {
                    owner.currentRowData = default;
                }
            }
            else
            {
                owner.hasDeferredResult = false;
                owner.deferredResult = false;
                owner.currentRowData = default;
            }

            owner.hasCurrent = false;
            readAwaiter = default;
            cancellationToken = default;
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
                    owner.ProcessReadResult(result, cancellationToken);

                    while (true)
                    {
                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            abortFailure = ConsumeAbortException();
                            break;
                        }

                        if (owner.hasBufferedRead && owner.TryAdvanceBuffered(cancellationToken, allowRelease: true, out bool hasMore))
                        {
                            cancellationToken = default;
                            pendingResult = hasMore;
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
                            completionResult = hasMore;
                            break;
                        }

                        if (Volatile.Read(ref handoffState) == HANDOFF_ABORT_REQUESTED)
                        {
                            abortFailure = ConsumeAbortException();
                            break;
                        }

                        ValueTask<ReadResult> nextRead = owner.reader.ReadAsync(cancellationToken);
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

                        owner.ProcessReadResult(nextResult, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                readAwaiter = default;
                cancellationToken = default;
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

    private bool TryAdvanceBuffered(CancellationToken cancellationToken, bool allowRelease, out bool hasMore)
    {
        var unreadBuffer = bufferedData;
        if (options.RecordLength is { } recordLength)
        {
            while (FixedWidth.TryReadPipeFixedLengthRecord(ref unreadBuffer, recordLength, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (remainingSkipRows > 0 || pendingHeaderRow)
                {
                    int rowStartLine = trackSourceLineNumbers ? sourceLineNumber : 0;
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref previousRecordEndedWithCr);
                    }

                    if (remainingSkipRows > 0)
                    {
                        remainingSkipRows--;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    pendingHeaderRow = false;
                    if (captureHeaderRow)
                    {
                        currentRowData = rowData;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = rowStartLine;
                        hasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                recordCount++;
                FixedWidth.EnsureRecordCount(recordCount, options.MaxRecordCount);

                int recordStartLine = trackSourceLineNumbers ? sourceLineNumber : 0;
                if (trackSourceLineNumbers)
                {
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref previousRecordEndedWithCr);
                }

                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = recordStartLine;
                hasCurrent = true;
                bufferedData = unreadBuffer;
                hasMore = true;
                return true;
            }

            if (bufferedIsCompleted && unreadBuffer.Length > 0 && remainingSkipRows <= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (pendingHeaderRow)
                {
                    pendingHeaderRow = false;
                    ReadOnlySequence<byte> partialHeader = unreadBuffer;
                    unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                    if (captureHeaderRow)
                    {
                        currentRowData = partialHeader;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = trackSourceLineNumbers ? sourceLineNumber : 0;
                        hasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }

                    bufferedData = unreadBuffer;
                }
                else
                {
                    FixedWidth.EnsureRecordCount(recordCount + 1, options.MaxRecordCount);
                    FixedWidth.ThrowInvalidPipeRecordLength(
                        recordLength,
                        unreadBuffer.Length,
                        recordCount + 1,
                        sourceLineNumber,
                        trackSourceLineNumbers);
                }
            }
        }
        else
        {
            while (FixedWidth.TryReadPipeLineRecord(ref unreadBuffer, bufferedIsCompleted, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rowStartLine = trackSourceLineNumbers ? sourceLineNumber : 0;

                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (rowData.Length == 0 && options.SkipEmptyLines)
                {
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (pendingHeaderRow)
                {
                    pendingHeaderRow = false;
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    if (captureHeaderRow)
                    {
                        currentRowData = rowData;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = rowStartLine;
                        hasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (options.CommentCharacter is { } commentChar &&
                    new FixedWidthLineScanner().StartsWithComment(rowData, commentChar))
                {
                    if (trackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                recordCount++;
                FixedWidth.EnsureRecordCount(recordCount, options.MaxRecordCount);
                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = rowStartLine;
                hasCurrent = true;
                bufferedData = unreadBuffer;

                if (trackSourceLineNumbers)
                {
                    sourceLineNumber++;
                }

                hasMore = true;
                return true;
            }
        }

        if (!allowRelease)
        {
            bufferedData = unreadBuffer;
            hasMore = false;
            return false;
        }

        if (!bufferedIsCompleted)
        {
            ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length);
            hasMore = false;
            return false;
        }

        ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length);
        completed = true;
        hasMore = false;
        return true;
    }

    internal FixedWidthPipeRow CreateBorrowedCurrentRow(ref byte[]? rentedBuffer)
    {
        if (bufferedIsTrustedMemory)
        {
            return CreateBorrowedCurrentRowCore(ref rentedBuffer);
        }

        var scope = new CreateRowScope(this, rentedBuffer);
        var builder = AsyncValueTaskMethodBuilder.Create();
        try
        {
            builder.Start(ref scope);
            return scope.Result;
        }
        finally
        {
            rentedBuffer = scope.RentedBuffer;
        }
    }

    internal async ValueTask<bool> TryReadHeaderRowAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!options.HasHeaderRow)
        {
            return false;
        }

        captureHeaderRow = true;
        try
        {
            return await MoveNextAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            captureHeaderRow = false;
        }
    }

    internal ReadOnlySequence<byte> ConsumeCapturedHeaderRow()
    {
        ReadOnlySequence<byte> header = currentRowData;
        hasCurrent = false;
        currentRowData = default;
        return header;
    }

    private FixedWidthPipeRow CreateBorrowedCurrentRowCore(ref byte[]? rentedBuffer)
    {
        if (currentRowData.IsEmpty)
        {
            return new FixedWidthPipeRow(ReadOnlyMemory<byte>.Empty, currentRecordNumber, currentSourceLineNumber, options);
        }

        if (currentRowData.IsSingleSegment)
        {
            return new FixedWidthPipeRow(currentRowData.First, currentRecordNumber, currentSourceLineNumber, options);
        }

        int rowLength = checked((int)currentRowData.Length);
        byte[] buffer = rentedBuffer is { Length: var currentLen } && currentLen >= rowLength
            ? rentedBuffer
            : GrowRentedBuffer(ref rentedBuffer, rowLength);
        currentRowData.CopyTo(buffer.AsSpan(0, rowLength));
        return new FixedWidthPipeRow(buffer.AsMemory(0, rowLength), currentRecordNumber, currentSourceLineNumber, options);
    }

    private struct CreateRowScope(FixedWidthPipeSequenceReader owner, byte[]? rentedBuffer) : IAsyncStateMachine
    {
        public byte[]? RentedBuffer = rentedBuffer;
        public FixedWidthPipeRow Result;

        public void MoveNext() => Result = owner.CreateBorrowedCurrentRowCore(ref RentedBuffer);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] GrowRentedBuffer(ref byte[]? rentedBuffer, int requiredLength)
    {
        byte[] replacement = ArrayPool<byte>.Shared.Rent(Math.Max(requiredLength, 256));
        if (rentedBuffer is { } previous)
        {
            rentedBuffer = null;
            ArrayPool<byte>.Shared.Return(previous, clearArray: false);
        }

        rentedBuffer = replacement;
        return replacement;
    }

    public ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return default;
        }

        disposed = true;
        completed = true;
        hasDeferredResult = false;
        deferredResult = false;
        var scope = new DisposeScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask DisposeCore()
    {
        try
        {
            ExceptionDispatchInfo? releaseFailure = null;
            if (hasBufferedRead)
            {
                try
                {
                    ReleaseBufferedRead(bufferedData.Start, bufferedData.Length);
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    releaseFailure = ExceptionDispatchInfo.Capture(ex);
                }
            }

            ValueTask completeTask = reader.CompleteAsync();
            if (completeTask.IsCompleted)
            {
                completeTask.GetAwaiter().GetResult();
                releaseFailure?.Throw();
                return default;
            }

            return DisposeSlowAsync(completeTask, releaseFailure);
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
    }

    private static async ValueTask DisposeSlowAsync(ValueTask completeTask, ExceptionDispatchInfo? releaseFailure)
    {
        await completeTask.ConfigureAwait(false);
        releaseFailure?.Throw();
    }

    private struct DisposeScope(FixedWidthPipeSequenceReader owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private void ReleaseBufferedRead(SequencePosition consumed, long unreadBytes)
    {
        if (!hasBufferedRead)
        {
            return;
        }

        SequencePosition examined = bufferedExamined;
        previousUnreadBytes = unreadBytes;
        hasBufferedRead = false;
        bufferedIsTrustedMemory = false;
        bufferedIsCompleted = false;
        bufferedData = default;
        bufferedExamined = default;
        reader.AdvanceTo(consumed, examined);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(FixedWidthPipeSequenceReader));
        }
    }
}

internal readonly ref struct FixedWidthPipeSequenceRow
{
    private readonly ReadOnlySequence<byte> data;
    private readonly FixedWidthReadOptions options;

    internal FixedWidthPipeSequenceRow(
        ReadOnlySequence<byte> data,
        int recordNumber,
        int sourceLineNumber,
        FixedWidthReadOptions options)
    {
        this.data = data;
        this.options = options;
        RecordNumber = recordNumber;
        SourceLineNumber = sourceLineNumber;
    }

    internal int RecordNumber { get; }

    internal int SourceLineNumber { get; }

    internal int Length => checked((int)data.Length);

    internal bool TryGetContiguousRow(out FixedWidthByteSpanRow row)
    {
        if (data.IsSingleSegment)
        {
            row = new FixedWidthByteSpanRow(data.FirstSpan, RecordNumber, SourceLineNumber, options);
            return true;
        }

        row = default;
        return false;
    }

    internal FixedWidthByteSpanRow CreateContiguousRow(ReadOnlySpan<byte> buffer)
        => new(buffer, RecordNumber, SourceLineNumber, options);

    internal void CopyTo(Span<byte> destination) => data.CopyTo(destination);

    internal FixedWidthPipeRow ToOwnedRow()
        => FixedWidth.CreatePipeRow(data, RecordNumber, SourceLineNumber, options);
}
