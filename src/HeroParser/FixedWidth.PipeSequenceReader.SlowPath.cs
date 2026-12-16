using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed partial class FixedWidthPipeSequenceReader
{
    private ValueTask<bool> MoveNextSlow(CancellationToken cancellationToken, bool releaseBufferedFirst = false)
    {
        var scope = new MoveNextSlowScope(this, cancellationToken, releaseBufferedFirst);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSlowCore(CancellationToken cancellationToken, bool releaseBufferedFirst)
    {
        bool handedOffToPending = false;
        try
        {
            if (releaseBufferedFirst && HasBufferedRead)
            {
                bool wasCompleted = BufferedIsCompleted;
                ReleaseBufferedRead(bufferedData.Start, bufferedData.Length, markCompleted: wasCompleted);
                if (wasCompleted)
                {
                    Completed = true;
                    return ValueTask.FromResult(false);
                }
            }

            while (true)
            {
                if (!HasBufferedRead)
                {
                    if (auxState is { AbandonedPendingRead: { } abandoned } cold)
                    {
                        if (abandoned.TryDrainOrGetActiveDrainTask(out Task? activeDrainTask))
                        {
                            cold.AbandonedPendingRead = null;
                        }
                        else if (activeDrainTask is not null)
                        {
                            Volatile.Write(ref lifecycleState, STATE_PENDING);
                            handedOffToPending = true;
                            return WaitForAbandonedDrainAndMoveNextAsync(activeDrainTask, cancellationToken);
                        }
                        else
                        {
                            Volatile.Write(ref lastMoveNextAbortedForRetry, true);
                            throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                        }
                    }

                    if (!PipeAbandonedReadRegistry.TryDrainOrGetActiveDrainTask(reader, out Task? sharedDrainTask))
                    {
                        if (sharedDrainTask is not null)
                        {
                            Volatile.Write(ref lifecycleState, STATE_PENDING);
                            handedOffToPending = true;
                            return WaitForAbandonedDrainAndMoveNextAsync(sharedDrainTask, cancellationToken);
                        }

                        Volatile.Write(ref lastMoveNextAbortedForRetry, true);
                        throw new InvalidOperationException("Cannot start a new PipeReader read before the previous abandoned read has completed.");
                    }

                    ValueTask<ReadResult> readTask = ReplayUnadvancedOrReadAsync(cancellationToken, out bool completedWithoutRead);
                    if (completedWithoutRead)
                    {
                        Completed = true;
                        return ValueTask.FromResult(false);
                    }
                    if (!readTask.IsCompleted)
                    {
                        AuxState state = auxState ??= new AuxState();
                        PipePendingRead<FixedWidthPipeSequenceReader> pending = state.PendingRead is { CanReuse: true } reusable
                            ? reusable
                            : (state.PendingRead = new PipePendingRead<FixedWidthPipeSequenceReader>(this));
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

                    ProcessReadResult(readTask.Result, cancellationToken);
                    if (!HasBufferedRead)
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
            if (ex is FixedWidthException or IOException)
            {
                SuppressCleanupFailure = true;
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

    private async ValueTask<bool> WaitForAbandonedDrainAndMoveNextAsync(Task activeDrainTask, CancellationToken cancellationToken)
    {
        try
        {
            await activeDrainTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (auxState is { AbandonedPendingRead: { } abandoned } cold && abandoned.TryDrainCompleted())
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
        return await MoveNextSlow(cancellationToken).ConfigureAwait(false);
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

}
