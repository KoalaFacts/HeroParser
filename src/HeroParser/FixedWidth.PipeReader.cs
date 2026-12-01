using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;

namespace HeroParser;

public static partial class FixedWidth
{
    /// <summary>
    /// Asynchronously reads fixed-width rows from a <see cref="PipeReader"/>.
    /// </summary>
    /// <param name="reader">The pipe reader to read from.</param>
    /// <param name="options">Optional parser options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of fixed-width rows.</returns>
    /// <remarks>
    /// For zero-copy, O(1) low-allocation streaming, the yielded <see cref="FixedWidthPipeRow"/> borrows the active
    /// pipe/pooled buffer directly and remains valid only until the next <see cref="IAsyncEnumerator{T}.MoveNextAsync"/>
    /// call or enumerator disposal; call <see cref="FixedWidthPipeRow.Clone"/> to retain an independent copy across iterations.
    /// Row parsing honors the same fixed-width options as the existing span- and stream-based readers, including
    /// fixed-length mode, line-based mode, comments, skipped rows, headers, source line tracking, and short-row handling.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IAsyncEnumerable<FixedWidthPipeRow> ReadFromPipeReaderAsync(
        PipeReader reader,
        FixedWidthReadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= FixedWidthReadOptions.Default;
        options.Validate();
        return new FixedWidthPipeRowAsyncEnumerable(reader, options, cancellationToken);
    }

    internal static bool TryProcessUtf8Bom(ref ReadOnlySequence<byte> buffer, bool isCompleted, ref bool bomProcessed, out bool bomDetected)
    {
        bomDetected = false;
        if (bomProcessed)
        {
            return true;
        }

        if (buffer.Length < 3)
        {
            // Do not block a complete short record when the available bytes
            // already rule out a UTF-8 BOM. Only an EF or EF BB prefix is ambiguous.
            if (!buffer.IsEmpty)
            {
                var probe = new SequenceReader<byte>(buffer);
                if (probe.TryRead(out byte firstByte) &&
                    (firstByte != 0xEF || (probe.TryPeek(out byte secondByte) && secondByte != 0xBB)))
                {
                    bomProcessed = true;
                    return true;
                }
            }

            if (!isCompleted)
            {
                return false;
            }

            bomProcessed = true;
            return true;
        }

        Span<byte> prefix = stackalloc byte[3];
        buffer.Slice(0, 3).CopyTo(prefix);
        if (prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF)
        {
            buffer = buffer.Slice(3);
            bomDetected = true;
        }

        bomProcessed = true;
        return true;
    }

    internal static bool TryReadPipeFixedLengthRecord(
        ref ReadOnlySequence<byte> buffer,
        int recordLength,
        out ReadOnlySequence<byte> rowData)
    {
        if (buffer.Length < recordLength)
        {
            rowData = default;
            return false;
        }

        rowData = buffer.Slice(0, recordLength);
        buffer = buffer.Slice(recordLength);
        return true;
    }

    internal static bool TryReadPipeLineRecord(
        ref ReadOnlySequence<byte> buffer,
        bool isCompleted,
        out ReadOnlySequence<byte> rowData)
    {
        if (buffer.IsSingleSegment)
        {
            ReadOnlySpan<byte> span = buffer.FirstSpan;
            int idx = span.IndexOfAny((byte)'\r', (byte)'\n');
            if (idx >= 0)
            {
                int delimiterLength = 1;
                if (span[idx] == (byte)'\r')
                {
                    if (idx + 1 >= span.Length)
                    {
                        if (!isCompleted)
                        {
                            rowData = default;
                            return false;
                        }
                    }
                    else if (span[idx + 1] == (byte)'\n')
                    {
                        delimiterLength = 2;
                    }
                }

                rowData = buffer.Slice(0, idx);
                buffer = buffer.Slice(idx + delimiterLength);
                return true;
            }

            if (isCompleted && span.Length > 0)
            {
                rowData = buffer;
                buffer = buffer.Slice(span.Length);
                return true;
            }

            rowData = default;
            return false;
        }

        var reader = new SequenceReader<byte>(buffer);
        if (reader.TryReadToAny(out ReadOnlySequence<byte> candidate, "\r\n"u8, advancePastDelimiter: false))
        {
            _ = reader.TryRead(out byte delimiter);
            if (delimiter == (byte)'\r')
            {
                if (reader.Remaining == 0 && !isCompleted)
                {
                    rowData = default;
                    return false;
                }

                _ = reader.IsNext((byte)'\n', advancePast: true);
            }

            rowData = candidate;
            buffer = buffer.Slice(reader.Consumed);
            return true;
        }

        if (isCompleted && buffer.Length > 0)
        {
            rowData = buffer;
            buffer = buffer.Slice(buffer.Length);
            return true;
        }

        rowData = default;
        return false;
    }

    internal static void EnsureCanAddRecord(int currentRecordCount, int maxRecordCount)
    {
        if (currentRecordCount >= maxRecordCount)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.TooManyRecords,
                $"Maximum record count of {maxRecordCount} exceeded.");
        }
    }

    internal static void EnsureRecordCount(int recordCount, int maxRecordCount)
    {
        if (recordCount > maxRecordCount)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.TooManyRecords,
                $"Maximum record count of {maxRecordCount} exceeded.");
        }
    }

    internal static void ThrowInvalidPipeRecordLength(
        int expectedLength,
        long remainingLength,
        int recordNumber,
        int sourceLineNumber,
        bool trackSourceLineNumbers)
    {
        var message = $"Expected record length of {expectedLength}, but only {remainingLength} bytes remaining.";
        if (trackSourceLineNumbers)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.InvalidRecordLength,
                message,
                recordNumber,
                sourceLineNumber);
        }

        throw new FixedWidthException(
            FixedWidthErrorCode.InvalidRecordLength,
            message,
            recordNumber);
    }

    internal static FixedWidthPipeRow CreatePipeRow(
        ReadOnlySequence<byte> rowData,
        int recordNumber,
        int sourceLineNumber,
        FixedWidthReadOptions options)
    {
        int rowLength = checked((int)rowData.Length);
        if (rowLength == 0)
        {
            return new FixedWidthPipeRow(ReadOnlyMemory<byte>.Empty, recordNumber, sourceLineNumber, options);
        }

        var rowBytes = GC.AllocateUninitializedArray<byte>(rowLength);
        rowData.CopyTo(rowBytes);
        return new FixedWidthPipeRow(rowBytes, recordNumber, sourceLineNumber, options);
    }

    internal static bool TryGetFirstByte(ReadOnlySequence<byte> rowData, out byte value)
    {
        if (rowData.IsEmpty)
        {
            value = default;
            return false;
        }

        var firstSpan = rowData.FirstSpan;
        if (!firstSpan.IsEmpty)
        {
            value = firstSpan[0];
            return true;
        }

        // A non-empty multi-segment sequence may start with an empty segment.
        // SequenceReader skips empty segments without copying or allocating.
        var sequenceReader = new SequenceReader<byte>(rowData);
        return sequenceReader.TryPeek(out value);
    }
}

internal sealed class FixedWidthPipeRowAsyncEnumerable(
    PipeReader reader,
    FixedWidthReadOptions options,
    CancellationToken methodCancellationToken) : IAsyncEnumerable<FixedWidthPipeRow>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IAsyncEnumerator<FixedWidthPipeRow> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(reader, options, methodCancellationToken, cancellationToken);

    private sealed class Enumerator : IAsyncEnumerator<FixedWidthPipeRow>
    {
        private sealed class AsyncState
        {
            public CancellationTokenSource? LinkedCancellationSource;
            public PendingMoveNext? PendingMoveNext;

            public void DisposeLinkedCancellation()
            {
                LinkedCancellationSource?.Dispose();
                LinkedCancellationSource = null;
            }
        }

        private const int STATE_IDLE = 0;
        private const int STATE_ACTIVE = 1;
        private const int STATE_PENDING = 2;
        private const int STATE_TERMINAL_IN_FLIGHT = 3;
        private const int STATE_DISPOSED = 4;
        private const int STATE_AWAITING_GET_RESULT = 5;

        private readonly PipeReader reader;
        private readonly FixedWidthReadOptions options;
        private AsyncState? asyncState;
        private FixedWidthPipeSequenceReader? sequenceReader;
        private byte[]? rentedRowBuffer;
        private readonly CancellationToken cancellationToken;

        private int lifecycleState;
        private bool completed;
        private bool readerCompleted;
        private bool pendingCurrentMaterialization;

        public Enumerator(
            PipeReader reader,
            FixedWidthReadOptions options,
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
                asyncState = new AsyncState { LinkedCancellationSource = linkedCts };
                cancellationToken = linkedCts.Token;
            }
        }

        public FixedWidthPipeRow Current { get; private set; }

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

            if (completed)
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
                return ValueTask.FromResult(false);
            }

            return MoveNextActive();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ValueTask<bool> MoveNextActive()
        {
            bool handedOff = false;
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    handedOff = true;
                    return CompleteReaderInIsolatedScope(cancellationToken);
                }

                FixedWidthPipeSequenceReader sr = sequenceReader ??= new FixedWidthPipeSequenceReader(reader, options);

                ValueTask<bool> moveNextTask = pendingCurrentMaterialization
                    ? ValueTask.FromResult(true)
                    : sr.MoveNextAsync(cancellationToken);
                if (!moveNextTask.IsCompleted)
                {
                    AsyncState state = asyncState ??= new AsyncState();
                    PendingMoveNext pending = state.PendingMoveNext is { CanReuse: true } reusable
                        ? reusable
                        : (state.PendingMoveNext = new PendingMoveNext(this));
                    Volatile.Write(ref lifecycleState, STATE_PENDING);
                    handedOff = true;
                    try
                    {
                        return pending.Start(moveNextTask);
                    }
                    catch
                    {
                        Volatile.Write(ref lifecycleState, STATE_IDLE);
                        throw;
                    }
                }

                if (moveNextTask.IsCompletedSuccessfully)
                {
                    if (!moveNextTask.Result)
                    {
                        handedOff = true;
                        return CompleteReaderInIsolatedScope(CancellationToken.None);
                    }

                    pendingCurrentMaterialization = true;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        handedOff = true;
                        return CompleteReaderInIsolatedScope(cancellationToken);
                    }

                    try
                    {
                        Current = sr.CreateBorrowedCurrentRow(ref rentedRowBuffer);
                        pendingCurrentMaterialization = false;
                        return ValueTask.FromResult(true);
                    }
                    catch (OperationCanceledException oce)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            handedOff = true;
                            return DisposeAndRethrowAsync(oce);
                        }

                        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
                        builder.SetException(oce);
                        return builder.Task;
                    }
                    catch (Exception ex) when (ex is not StackOverflowException)
                    {
                        if (ex is FixedWidthException or IOException)
                        {
                            handedOff = true;
                            return DisposeAndRethrowAsync(ex);
                        }

                        return ValueTask.FromException<bool>(ex);
                    }
                }

                bool retryable = (moveNextTask.IsCanceled && !cancellationToken.IsCancellationRequested)
                    || sr.ConsumeLastMoveNextWasRetryable();
                if (retryable)
                {
                    return moveNextTask;
                }

                handedOff = true;
                return DisposeOnTerminalFailureAsync(moveNextTask);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                return ValueTask.FromException<bool>(ex);
            }
            finally
            {
                if (!handedOff)
                {
                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                }
            }
        }

        private ValueTask<bool> CompleteReaderInIsolatedScope(CancellationToken cancelToken)
        {
            var scope = new CompleteTerminalScope(this, cancelToken);
            var builder = AsyncValueTaskMethodBuilder<bool>.Create();
            builder.Start(ref scope);
            return scope.Result;
        }

        private ValueTask CompleteReaderOnTerminal()
        {
            completed = true;
            pendingCurrentMaterialization = false;
            Current = default;
            if (rentedRowBuffer is { } bufferToReturn)
            {
                rentedRowBuffer = null;
                ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
            }

            if (sequenceReader is { } readerToDispose)
            {
                sequenceReader = null;
                readerCompleted = true;
                return readerToDispose.DisposeAsync();
            }

            if (!readerCompleted)
            {
                readerCompleted = true;
                var scope = new CompleteDirectScope(reader);
                var builder = AsyncValueTaskMethodBuilder.Create();
                builder.Start(ref scope);
                return scope.Result;
            }

            return default;
        }

        private async ValueTask<bool> CompleteAndReturnFalseAsync(ValueTask completeTask)
        {
            try
            {
                await completeTask.ConfigureAwait(false);
                return false;
            }
            finally
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }

        private async ValueTask<bool> CompleteAndCancelAsync(ValueTask completeTask, CancellationToken token)
        {
            try
            {
                await completeTask.ConfigureAwait(false);
            }
            catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
            {
                // Preserve cancellation if PipeReader.CompleteAsync fails.
            }
            finally
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }

            token.ThrowIfCancellationRequested();
            return false;
        }

        private async ValueTask<bool> DisposeOnTerminalFailureAsync(ValueTask<bool> failedTask)
        {
            Volatile.Write(ref lifecycleState, STATE_TERMINAL_IN_FLIGHT);
            try
            {
                return await failedTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                try
                {
                    await CompleteReaderOnTerminal().ConfigureAwait(false);
                }
                catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                {
                    // Preserve the primary failure if PipeReader.CompleteAsync also throws.
                }

                throw;
            }
            finally
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }

        private async ValueTask<bool> DisposeAndRethrowAsync(Exception failure)
        {
            Volatile.Write(ref lifecycleState, STATE_TERMINAL_IN_FLIGHT);
            try
            {
                try
                {
                    await CompleteReaderOnTerminal().ConfigureAwait(false);
                }
                catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                {
                    // Preserve the primary failure if PipeReader.CompleteAsync also throws.
                }

                ExceptionDispatchInfo.Capture(failure).Throw();
                return false;
            }
            finally
            {
                Volatile.Write(ref lifecycleState, STATE_IDLE);
            }
        }

        private sealed class PendingMoveNext : IValueTaskSource<bool>
        {
            private readonly Enumerator owner;
            private readonly Action onMoveNextCompleted;
            private ManualResetValueTaskSourceCore<bool> core;
            private ConfiguredValueTaskAwaitable<bool>.ConfiguredValueTaskAwaiter moveNextAwaiter;
            private PipeSynchronizationContextContinuation? syncContextContinuation;
            private int inFlight;
            private int awaitingGetResult;
            private long publishingState;
            private int publishEpoch;

            public PendingMoveNext(Enumerator owner)
            {
                this.owner = owner;
                onMoveNextCompleted = OnMoveNextCompleted;
            }

            public bool CanReuse => Volatile.Read(ref inFlight) == 0 && Volatile.Read(ref awaitingGetResult) == 0 && IsPublishCompleteForCurrentThread();

            private bool IsPublishCompleteForCurrentThread()
            {
                long pub = Volatile.Read(ref publishingState);
                return pub == 0 || (int)(uint)pub == Environment.CurrentManagedThreadId;
            }

            public ValueTask<bool> Start(ValueTask<bool> pending)
            {
                Volatile.Write(ref awaitingGetResult, 0);
                core.Reset();
                core.RunContinuationsAsynchronously = false;
                moveNextAwaiter = pending.ConfigureAwait(false).GetAwaiter();
                short token = core.Version;
                Volatile.Write(ref inFlight, 1);
                try
                {
                    moveNextAwaiter.OnCompleted(onMoveNextCompleted);
                }
                catch
                {
                    Volatile.Write(ref inFlight, 0);
                    throw;
                }

                return new ValueTask<bool>(this, token);
            }

            private void OnMoveNextCompleted()
            {
                var scope = new CallbackScope(this);
                var builder = AsyncValueTaskMethodBuilder.Create();
                builder.Start(ref scope);
            }

            private void OnMoveNextCompletedCore()
            {
                bool result = false;
                bool failedDuringRowCopy = false;
                Exception? failure = null;
                try
                {
                    bool hasRow = moveNextAwaiter.GetResult();
                    moveNextAwaiter = default;
                    if (!hasRow)
                    {
                        owner.completed = true;
                    }
                    else
                    {
                        owner.pendingCurrentMaterialization = true;
                        owner.cancellationToken.ThrowIfCancellationRequested();
                        failedDuringRowCopy = true;
                        owner.Current = owner.sequenceReader!.CreateBorrowedCurrentRow(ref owner.rentedRowBuffer);
                        owner.pendingCurrentMaterialization = false;
                        failedDuringRowCopy = false;
                        result = true;
                    }
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    moveNextAwaiter = default;
                    failure = ex;
                }

                if (failure is not null)
                {
                    if (owner.ShouldCompleteOnFailure(failure, failedDuringRowCopy))
                    {
                        ValueTask disposeTask = owner.CompleteReaderOnTerminal();
                        if (disposeTask.IsCompleted)
                        {
                            try
                            {
                                disposeTask.GetAwaiter().GetResult();
                            }
                            catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                            {
                                // Preserve the primary failure if PipeReader.CompleteAsync also throws.
                            }

                            CompleteException(failure);
                        }
                        else
                        {
                            _ = CompleteAfterFailureDisposeAsync(disposeTask, failure);
                        }
                    }
                    else
                    {
                        CompleteException(failure);
                    }
                }
                else if (!result)
                {
                    ValueTask disposeTask = owner.CompleteReaderOnTerminal();
                    if (disposeTask.IsCompleted)
                    {
                        try
                        {
                            disposeTask.GetAwaiter().GetResult();
                        }
                        catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                        {
                            CompleteException(disposeEx);
                            return;
                        }

                        CompleteResult(false);
                    }
                    else
                    {
                        _ = CompleteAfterEofDisposeAsync(disposeTask);
                    }
                }
                else
                {
                    CompleteResult(true);
                }
            }

            private async Task CompleteAfterFailureDisposeAsync(ValueTask disposeTask, Exception failure)
            {
                try
                {
                    await disposeTask.ConfigureAwait(false);
                }
                catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                {
                    // Preserve the primary failure if PipeReader.CompleteAsync also throws.
                }

                CompleteException(failure);
            }

            private async Task CompleteAfterEofDisposeAsync(ValueTask disposeTask)
            {
                try
                {
                    await disposeTask.ConfigureAwait(false);
                }
                catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                {
                    CompleteException(disposeEx);
                    return;
                }

                CompleteResult(false);
            }

            private void CompleteResult(bool result)
            {
                long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
                Volatile.Write(ref publishingState, publishToken);
                try
                {
                    Volatile.Write(ref awaitingGetResult, 1);
                    _ = Interlocked.CompareExchange(ref owner.lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
                    core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                    core.SetResult(result);
                }
                finally
                {
                    _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
                }
            }

            private void CompleteException(Exception exception)
            {
                long publishToken = ((long)(uint)Interlocked.Increment(ref publishEpoch) << 32) | (uint)Environment.CurrentManagedThreadId;
                Volatile.Write(ref publishingState, publishToken);
                try
                {
                    Volatile.Write(ref awaitingGetResult, 1);
                    _ = Interlocked.CompareExchange(ref owner.lifecycleState, STATE_AWAITING_GET_RESULT, STATE_PENDING);
                    core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                    core.SetException(exception);
                }
                finally
                {
                    _ = Interlocked.CompareExchange(ref publishingState, 0L, publishToken);
                }
            }

            public bool GetResult(short token)
            {
                bool releaseGate = token == core.Version &&
                    Interlocked.CompareExchange(ref awaitingGetResult, 0, 1) == 1;
                try
                {
                    return core.GetResult(token);
                }
                finally
                {
                    if (releaseGate)
                    {
                        Volatile.Write(ref inFlight, 0);
                        _ = Interlocked.CompareExchange(ref owner.lifecycleState, STATE_IDLE, STATE_AWAITING_GET_RESULT);
                    }
                }
            }
            public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
                => PipeSynchronizationContextContinuation.OnCompleted(ref core, ref syncContextContinuation, continuation, state, token, flags);

            private struct CallbackScope(PendingMoveNext owner) : IAsyncStateMachine
            {
                public readonly void MoveNext() => owner.OnMoveNextCompletedCore();
                public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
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
                return default;
            }

            if (prevLifecycle is not (STATE_IDLE or STATE_AWAITING_GET_RESULT))
            {
                return ValueTask.FromException(
                    new NotSupportedException("Cannot dispose an async enumerator while MoveNextAsync is still in progress."));
            }

            completed = true;
            pendingCurrentMaterialization = false;
            Current = default;
            if (rentedRowBuffer is { } bufferToReturn)
            {
                rentedRowBuffer = null;
                ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
            }

            bool handedOff = false;

            try
            {
                if (sequenceReader is { } readerToDispose)
                {
                    sequenceReader = null;
                    readerCompleted = true;
                    ValueTask disposeTask = readerToDispose.DisposeAsync();
                    if (disposeTask.IsCompleted)
                    {
                        disposeTask.GetAwaiter().GetResult();
                        return default;
                    }

                    handedOff = true;
                    return DisposeSlowAsync(disposeTask, asyncState);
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
                if (!handedOff)
                {
                    asyncState?.DisposeLinkedCancellation();
                }
            }
        }

        private bool ShouldCompleteOnFailure(Exception failure, bool failedDuringRowCopy)
        {
            if (failedDuringRowCopy)
            {
                return failure is FixedWidthException or IOException ||
                       (failure is OperationCanceledException && cancellationToken.IsCancellationRequested);
            }

            if (failure is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            return !(sequenceReader?.ConsumeLastMoveNextWasRetryable() ?? false);
        }

        private struct CompleteTerminalScope(Enumerator owner, CancellationToken cancelToken) : IAsyncStateMachine
        {
            public ValueTask<bool> Result;

            public void MoveNext()
            {
                ValueTask completeTask = owner.CompleteReaderOnTerminal();
                if (cancelToken.CanBeCanceled)
                {
                    if (completeTask.IsCompleted)
                    {
                        try
                        {
                            completeTask.GetAwaiter().GetResult();
                        }
                        catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                        {
                            // Preserve cancellation if PipeReader.CompleteAsync fails.
                        }
                        finally
                        {
                            Volatile.Write(ref owner.lifecycleState, STATE_IDLE);
                        }

                        Result = ValueTask.FromCanceled<bool>(cancelToken);
                    }
                    else
                    {
                        Volatile.Write(ref owner.lifecycleState, STATE_TERMINAL_IN_FLIGHT);
                        Result = owner.CompleteAndCancelAsync(completeTask, cancelToken);
                    }
                }
                else
                {
                    if (completeTask.IsCompletedSuccessfully)
                    {
                        Volatile.Write(ref owner.lifecycleState, STATE_IDLE);
                        Result = ValueTask.FromResult(false);
                    }
                    else
                    {
                        Volatile.Write(ref owner.lifecycleState, STATE_TERMINAL_IN_FLIGHT);
                        Result = owner.CompleteAndReturnFalseAsync(completeTask);
                    }
                }
            }

            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }

        private struct CompleteDirectScope(PipeReader reader) : IAsyncStateMachine
        {
            public ValueTask Result;

            public void MoveNext()
            {
                try
                {
                    Result = PipeAbandonedReadRegistry.CompletePipeSafelyAsync(reader);
                }
                catch (OperationCanceledException oce)
                {
                    var builder = AsyncValueTaskMethodBuilder.Create();
                    builder.SetException(oce);
                    Result = builder.Task;
                }
                catch (Exception ex) when (ex is not StackOverflowException)
                {
                    Result = ValueTask.FromException(ex);
                }
            }

            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }

        private struct DisposeScope(Enumerator owner) : IAsyncStateMachine
        {
            public ValueTask Result;

            public void MoveNext() => Result = owner.DisposeCore();
            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }

        private static async ValueTask DisposeSlowAsync(ValueTask disposeTask, AsyncState? state)
        {
            try
            {
                await disposeTask.ConfigureAwait(false);
            }
            finally
            {
                state?.DisposeLinkedCancellation();
            }
        }
    }
}

/// <summary>
/// Represents a single fixed-width row parsed from a <see cref="PipeReader"/>.
/// </summary>
/// <remarks>
/// Rows yielded by <see cref="FixedWidth.ReadFromPipeReaderAsync(PipeReader, FixedWidthReadOptions?, CancellationToken)"/>
/// borrow the active pipe/pooled buffer directly and are valid only until the next <c>MoveNextAsync</c> call or
/// enumerator disposal; call <see cref="Clone"/> to retain an independent copy across iterations.
/// Field access mirrors <see cref="FixedWidthByteSpanRow"/>, using byte offsets and lengths.
/// </remarks>
public readonly struct FixedWidthPipeRow
{
    private readonly ReadOnlyMemory<byte> data;
    private readonly FixedWidthReadOptions options;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal FixedWidthPipeRow(ReadOnlyMemory<byte> data, int recordNumber, int sourceLineNumber, FixedWidthReadOptions options)
    {
        this.data = data;
        this.options = options;
        RecordNumber = recordNumber;
        SourceLineNumber = sourceLineNumber;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal FixedWidthPipeRow(byte[] data, int recordNumber, int sourceLineNumber, FixedWidthReadOptions options)
        : this((ReadOnlyMemory<byte>)data, recordNumber, sourceLineNumber, options)
    {
    }

    /// <summary>Gets the 1-based record number.</summary>
    public int RecordNumber { get; }

    /// <summary>
    /// Gets the 1-based source line number where this record started.
    /// Only populated when <see cref="FixedWidthReadOptions.TrackSourceLineNumbers"/> is <see langword="true"/>.
    /// </summary>
    public int SourceLineNumber { get; }

    /// <summary>Gets the length of the record in bytes.</summary>
    public int Length => data.Length;

    /// <summary>Gets the raw record as a UTF-8 byte span.</summary>
    public ReadOnlySpan<byte> RawRecord => data.Span;

    /// <summary>
    /// Creates an independent copy of this row whose memory remains valid after the enumerator advances or is disposed.
    /// </summary>
    /// <returns>A detached <see cref="FixedWidthPipeRow"/> owning its own backing buffer.</returns>
    public FixedWidthPipeRow Clone()
    {
        if (options is null)
        {
            return default;
        }

        if (data.IsEmpty)
        {
            return new FixedWidthPipeRow(ReadOnlyMemory<byte>.Empty, RecordNumber, SourceLineNumber, options);
        }

        byte[] copy = GC.AllocateUninitializedArray<byte>(data.Length);
        data.Span.CopyTo(copy);
        return new FixedWidthPipeRow(copy, RecordNumber, SourceLineNumber, options);
    }

    /// <summary>
    /// Gets a field at the specified byte position using the default padding options.
    /// </summary>
    public FixedWidthByteSpanColumn GetField(int start, int length)
    {
        char padChar = options.DefaultPadChar;
        if (padChar <= 0x7F)
            return GetField(start, length, (byte)padChar, options.DefaultAlignment);

        // The configured default is a Unicode character, not a padding byte.
        // Preserve complete UTF-8 sequences and never truncate it to a low byte.
        var raw = GetField(start, length, 0, FieldAlignment.None);
        return new FixedWidthByteSpanColumn(
            FixedWidthByteSpanRow.TrimUnicodePadding(raw.ByteSpan, padChar, options.DefaultAlignment));
    }

    /// <summary>
    /// Gets a field at the specified byte position with custom padding options.
    /// </summary>
    public FixedWidthByteSpanColumn GetField(int start, int length, byte padByte, FieldAlignment alignment)
    {
        if (start < 0)
            throw new ArgumentOutOfRangeException(nameof(start), start, "Start position cannot be negative.");

        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length), length, "Field length cannot be negative.");

        int recordLength = data.Length;
        long fieldEnd = (long)start + length;
        if (fieldEnd > recordLength)
        {
            if (!options.AllowShortRows)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.FieldOutOfBounds,
                    $"Field at position {start} with length {length} extends beyond the record length ({recordLength}). " +
                    $"Enable AllowShortRows to handle short records gracefully.",
                    RecordNumber,
                    SourceLineNumber);
            }

            if (start >= recordLength)
            {
                return new FixedWidthByteSpanColumn([]);
            }
        }

        int actualLength = Math.Min(length, recordLength - start);
        ReadOnlySpan<byte> span = data.Span.Slice(start, actualLength);

        span = alignment switch
        {
            FieldAlignment.Left => TrimEnd(span, padByte),
            FieldAlignment.Right => TrimStart(span, padByte),
            FieldAlignment.Center => Trim(span, padByte),
            FieldAlignment.None => span,
            _ => span
        };

        return new FixedWidthByteSpanColumn(span);
    }

    /// <summary>
    /// Gets the raw field at the specified byte position without trimming.
    /// </summary>
    public FixedWidthByteSpanColumn GetRawField(int start, int length)
        => GetField(start, length, 0, FieldAlignment.None);

    /// <summary>
    /// Converts the entire record to a UTF-8 decoded string.
    /// </summary>
    public string ToDecodedString() => System.Text.Encoding.UTF8.GetString(data.Span);

    private static ReadOnlySpan<byte> TrimStart(ReadOnlySpan<byte> span, byte padByte)
    {
        int start = 0;
        while (start < span.Length && span[start] == padByte)
        {
            start++;
        }

        return span[start..];
    }

    private static ReadOnlySpan<byte> TrimEnd(ReadOnlySpan<byte> span, byte padByte)
    {
        int end = span.Length;
        while (end > 0 && span[end - 1] == padByte)
        {
            end--;
        }

        return span[..end];
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> span, byte padByte)
        => TrimEnd(TrimStart(span, padByte), padByte);
}
