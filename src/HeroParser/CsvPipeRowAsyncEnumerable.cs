using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;
using System.Globalization;

namespace HeroParser;

internal sealed partial class CsvPipeRowAsyncEnumerable(
    PipeReader reader,
    CsvReadOptions options,
    CancellationToken methodCancellationToken) : IAsyncEnumerable<CsvPipeRow>
{
    public IAsyncEnumerator<CsvPipeRow> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(reader, options, methodCancellationToken, cancellationToken);

    private sealed partial class Enumerator : IAsyncEnumerator<CsvPipeRow>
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
        private readonly CsvReadOptions options;
        private AsyncState? asyncState;
        private CsvPipeSequenceReader? sequenceReader;
        private byte[]? rentedRowBuffer;
        private readonly CancellationToken cancellationToken;

        private int lifecycleState;
        private bool completed;
        private bool pendingCurrentMaterialization;
        private CsvPipeRow current;

        public Enumerator(
            PipeReader reader,
            CsvReadOptions options,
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

        public CsvPipeRow Current => current;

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

            if (completed)
            {
                current = default;
                Volatile.Write(ref lifecycleState, STATE_IDLE);
                return ValueTask.FromResult(false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                current = default;
                Volatile.Write(ref lifecycleState, STATE_IDLE);
                return ValueTask.FromCanceled<bool>(cancellationToken);
            }

            if (!pendingCurrentMaterialization && sequenceReader is { } sr)
            {
                bool hasFastRow;
                CsvException? limitError;
                try
                {
                    hasFastRow = sr.TryMoveNextBorrowedRowFast(ref current, out limitError);
                }
                catch
                {
                    current = default;
                    throw;
                }

                if (hasFastRow)
                {
                    Volatile.Write(ref lifecycleState, STATE_IDLE);
                    return ValueTask.FromResult(true);
                }

                if (limitError is not null)
                {
                    return DisposeAndRethrowAsync(limitError);
                }
            }

            current = default;
            return MoveNextSlow();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ValueTask<bool> MoveNextSlow()
        {
            bool handedOff = false;
            try
            {
                CsvPipeSequenceReader sr = sequenceReader ??= new CsvPipeSequenceReader(reader, options);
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
                        completed = true;
                        return ValueTask.FromResult(false);
                    }

                    pendingCurrentMaterialization = true;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return ValueTask.FromCanceled<bool>(cancellationToken);
                    }

                    try
                    {
                        current = sr.CreateBorrowedCurrentRow(ref rentedRowBuffer);
                        pendingCurrentMaterialization = false;
                        return ValueTask.FromResult(true);
                    }
                    catch (OperationCanceledException oce)
                    {
                        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
                        builder.SetException(oce);
                        return builder.Task;
                    }
                    catch (Exception ex) when (ex is not StackOverflowException)
                    {
                        if (ex is CsvException or IOException)
                        {
                            handedOff = true;
                            return DisposeAndRethrowAsync(ex);
                        }

                        return ValueTask.FromException<bool>(ex);
                    }
                }

                if (moveNextTask.IsFaulted)
                {
                    if (sr.ConsumeLastMoveNextWasRetryable())
                    {
                        return moveNextTask;
                    }

                    handedOff = true;
                    return DisposeOnTerminalFailureAsync(moveNextTask);
                }

                return moveNextTask;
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

        private ValueTask CompleteSequenceReaderOnTerminalFailure()
        {
            completed = true;
            pendingCurrentMaterialization = false;
            current = default;
            if (rentedRowBuffer is { } bufferToReturn)
            {
                rentedRowBuffer = null;
                ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
            }

            if (sequenceReader is { } readerToDispose)
            {
                sequenceReader = null;
                return readerToDispose.DisposeAsync();
            }

            return default;
        }

        private async ValueTask<bool> DisposeOnTerminalFailureAsync(ValueTask<bool> failedTask)
        {
            Volatile.Write(ref lifecycleState, STATE_TERMINAL_IN_FLIGHT);
            try
            {
                return await failedTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CsvException or IOException)
            {
                try
                {
                    await CompleteSequenceReaderOnTerminalFailure().ConfigureAwait(false);
                }
                catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                {
                    // Preserve the primary read failure if PipeReader.CompleteAsync also throws.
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
                    await CompleteSequenceReaderOnTerminalFailure().ConfigureAwait(false);
                }
                catch (Exception disposeEx) when (disposeEx is not StackOverflowException)
                {
                    // Preserve the primary read failure if PipeReader.CompleteAsync also throws.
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
