using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;

namespace HeroParser;

internal sealed partial class FixedWidthPipeRowAsyncEnumerable(
    PipeReader reader,
    FixedWidthReadOptions options,
    CancellationToken methodCancellationToken) : IAsyncEnumerable<FixedWidthPipeRow>
{
    public IAsyncEnumerator<FixedWidthPipeRow> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(reader, options, methodCancellationToken, cancellationToken);

    private sealed partial class Enumerator : IAsyncEnumerator<FixedWidthPipeRow>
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

            if (!pendingCurrentMaterialization
                && !cancellationToken.IsCancellationRequested
                && sequenceReader is { } fastReader)
            {
                if (fastReader.TryMoveNextBorrowedRowFast(
                        cancellationToken,
                        ref rentedRowBuffer,
                        out FixedWidthPipeRow fastRow,
                        out Exception? fastError,
                        out bool advanced))
                {
                    Current = fastRow;
                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                    return ValueTask.FromResult(true);
                }

                if (advanced)
                {
                    // Mirror MoveNextActive: the row was consumed before materialization, so a
                    // non-terminal failure must retry materialization instead of advancing again.
                    pendingCurrentMaterialization = true;
                    if (fastError is null)
                        return CompleteReaderInIsolatedScope(cancellationToken);

                    if (fastError is FixedWidthException or IOException ||
                        (fastError is OperationCanceledException && cancellationToken.IsCancellationRequested))
                    {
                        Volatile.Write(ref lifecycleState, STATE_TERMINAL_IN_FLIGHT);
                        return DisposeAndRethrowAsync(fastError);
                    }

                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                    return ValueTask.FromException<bool>(fastError);
                }

                if (fastError is not null)
                {
                    if (fastError is FixedWidthException ||
                        (fastError is OperationCanceledException && cancellationToken.IsCancellationRequested))
                    {
                        Volatile.Write(ref lifecycleState, STATE_TERMINAL_IN_FLIGHT);
                        return DisposeAndRethrowAsync(fastError);
                    }

                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                    return ValueTask.FromException<bool>(fastError);
                }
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
    }
}
