using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Reading.Binders;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Streaming;

namespace HeroParser.SeparatedValues.Reading.Records;

/// <summary>
/// Binds the rows of a <see cref="CsvAsyncStreamReader"/> to records. Rows that are already buffered complete
/// synchronously, without an async state machine per record; only a pending read goes through one.
/// </summary>
/// <param name="open">Validates the options and opens the source. Runs on the first <c>MoveNextAsync</c> of each enumeration.</param>
/// <param name="methodCancellationToken">Token passed to the method that created this sequence.</param>
internal sealed class CsvStreamRecordAsyncEnumerable<T>(
    Func<(CsvAsyncStreamReader Reader, CsvRecordOptions Options)> open,
    CancellationToken methodCancellationToken) : IAsyncEnumerable<T>
    where T : new()
{
    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(open, methodCancellationToken, cancellationToken);

    private sealed class Enumerator : IAsyncEnumerator<T>
    {
        private const int DEFAULT_PROGRESS_INTERVAL = 1000;
        private const int STATE_IDLE = 0;
        private const int STATE_ACTIVE = 1;
        private const int STATE_FINISHED = 2;

        private readonly Func<(CsvAsyncStreamReader Reader, CsvRecordOptions Options)> open;
        private readonly CancellationTokenSource? linkedCancellation;
        private readonly CancellationToken cancellationToken;

        private CsvAsyncStreamReader? reader;
        private ICsvSourceBinder<byte, T>? binder;
        private IProgress<CsvProgress>? progress;
        private int progressInterval;
        private int recordCount;
        private int state;

        public Enumerator(
            Func<(CsvAsyncStreamReader Reader, CsvRecordOptions Options)> open,
            CancellationToken methodCancellationToken,
            CancellationToken enumeratorCancellationToken)
        {
            this.open = open;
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
                linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(methodCancellationToken, enumeratorCancellationToken);
                cancellationToken = linkedCancellation.Token;
            }
        }

        public T Current { get; private set; } = default!;

        public ValueTask<bool> MoveNextAsync()
        {
            var scope = new MoveNextScope(this);
            var builder = AsyncValueTaskMethodBuilder<bool>.Create();
            builder.Start(ref scope);
            return scope.Result;
        }

        // Binding can run user code (setters, converters, progress handlers). Starting through the builder
        // restores the caller's execution context afterwards, as an async method would.
        private struct MoveNextScope(Enumerator owner) : IAsyncStateMachine
        {
            public ValueTask<bool> Result;

            public void MoveNext() => Result = owner.MoveNextCore();
            public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
        }

        private ValueTask<bool> MoveNextCore()
        {
            int previous = Interlocked.CompareExchange(ref state, STATE_ACTIVE, STATE_IDLE);
            if (previous == STATE_FINISHED)
            {
                return new ValueTask<bool>(false);
            }

            if (previous != STATE_IDLE)
            {
                return ValueTask.FromException<bool>(
                    new NotSupportedException("Concurrent MoveNextAsync calls are not supported."));
            }

            try
            {
                CsvAsyncStreamReader source = reader ?? Open();
                while (true)
                {
                    ValueTask<bool> moveNext = source.MoveNextAsync(cancellationToken);
                    if (!moveNext.IsCompletedSuccessfully)
                    {
                        return AwaitMoveNextAsync(source, moveNext);
                    }

                    if (!moveNext.Result)
                    {
                        ReportFinalProgress();
                        return FinishAsync();
                    }

                    if (TryBind(source.Current))
                    {
                        Volatile.Write(ref state, STATE_IDLE);
                        return new ValueTask<bool>(true);
                    }
                }
            }
            catch (Exception ex)
            {
                return FailAsync(ex);
            }
        }

        private CsvAsyncStreamReader Open()
        {
            (CsvAsyncStreamReader opened, CsvRecordOptions options) = open();
            reader = opened;
            binder = CsvRecordBinderFactory.GetByteBinder<T>(options);
            progress = options.Progress;
            progressInterval = options.ProgressIntervalRows > 0 ? options.ProgressIntervalRows : DEFAULT_PROGRESS_INTERVAL;
            return opened;
        }

        private async ValueTask<bool> AwaitMoveNextAsync(CsvAsyncStreamReader source, ValueTask<bool> moveNext)
        {
            try
            {
                while (await moveNext.ConfigureAwait(false))
                {
                    if (TryBind(source.Current))
                    {
                        Volatile.Write(ref state, STATE_IDLE);
                        return true;
                    }

                    moveNext = source.MoveNextAsync(cancellationToken);
                }

                ReportFinalProgress();
            }
            catch
            {
                await ReleaseAfterFailureAsync().ConfigureAwait(false);
                throw;
            }

            return await FinishAsync().ConfigureAwait(false);
        }

        private bool TryBind(CsvRow<byte> row)
        {
            ICsvSourceBinder<byte, T> activeBinder = binder!;
            if (activeBinder.NeedsHeaderResolution)
            {
                activeBinder.BindHeader(row, row.LineNumber);
                return false;
            }

            if (!activeBinder.TryBind(row.ForBinding(), row.LineNumber, out T record, errors: null))
            {
                return false;
            }

            recordCount++;
            if (progress is not null && recordCount % progressInterval == 0)
            {
                Csv.ReportProgress(progress, recordCount);
            }

            Current = record;
            return true;
        }

        private void ReportFinalProgress()
        {
            if (progress is not null && recordCount > 0)
            {
                Csv.ReportProgress(progress, recordCount);
            }
        }

        // The source is released as soon as the last row or a failure is reported, not only on DisposeAsync.
        private async ValueTask<bool> FinishAsync()
        {
            await ReleaseAsync().ConfigureAwait(false);
            return false;
        }

        private async ValueTask<bool> FailAsync(Exception failure)
        {
            await ReleaseAfterFailureAsync().ConfigureAwait(false);
            ExceptionDispatchInfo.Throw(failure);
            return false;
        }

        private async ValueTask ReleaseAfterFailureAsync()
        {
            try
            {
                await ReleaseAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Preserve the read or binding failure when cleanup also faults.
            }
        }

        private async ValueTask ReleaseAsync()
        {
            Volatile.Write(ref state, STATE_FINISHED);
            CsvAsyncStreamReader? toDispose = reader;
            reader = null;
            try
            {
                if (toDispose is not null)
                {
                    await toDispose.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                linkedCancellation?.Dispose();
            }
        }

        public ValueTask DisposeAsync()
        {
            int previous = Interlocked.CompareExchange(ref state, STATE_FINISHED, STATE_IDLE);
            return previous switch
            {
                STATE_IDLE => ReleaseAsync(),
                STATE_ACTIVE => ValueTask.FromException(
                    new NotSupportedException("Cannot dispose an async enumerator while MoveNextAsync is still in progress.")),
                _ => default
            };
        }
    }
}
