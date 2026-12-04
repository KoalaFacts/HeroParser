using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;

namespace HeroParser;

internal sealed partial class FixedWidthPipeRowAsyncEnumerable
{
    private sealed partial class Enumerator
    {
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
