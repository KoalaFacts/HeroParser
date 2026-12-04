using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace HeroParser.JsonLines.Reading;

internal readonly partial struct JsonlPipeLineReader
{
    internal sealed partial class LineEnumerator : IAsyncEnumerator<JsonlLine>, IPipePendingReadHost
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
    }
}
