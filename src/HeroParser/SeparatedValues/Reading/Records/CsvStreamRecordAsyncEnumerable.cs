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
        private bool bindsPlainFields;  // the header is resolved, and the binder can take fields without a row object
        private bool rowTaken;          // the current row of the reader is still to be bound
        private Exception? failure;     // thrown while a plain row was read, still to be reported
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
            if (bindsPlainFields && state == STATE_IDLE)
            {
                // Not an atomic step, which would cost more than reading a short row does. A call made while another one
                // is pending is still refused; only calls from two threads at the same instant could miss each other.
                state = STATE_ACTIVE;
                if (TryMoveNextPlain(reader!))
                {
                    Volatile.Write(ref state, STATE_IDLE);
                    return new ValueTask<bool>(true);
                }

                Volatile.Write(ref state, STATE_IDLE);
            }

            return MoveNextInScope();
        }

        /// <summary>
        /// Takes a scanned row whose fields the binder can use as they are. Otherwise <see cref="MoveNextCore"/> continues,
        /// with the row in <see cref="rowTaken"/> or the exception in <see cref="failure"/> if there is one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryMoveNextPlain(CsvAsyncStreamReader source)
        {
            ExecutionContext? context = ExecutionContext.Capture();
            bool bound = false;
            try
            {
                if (source.TryMoveNextScanned(cancellationToken))
                {
                    rowTaken = true;
                    if (source.TryGetPlainFields(out CsvPlainFields fields, out int columnCount, out int quote) &&
                        binder!.TryBindPlainFields(fields, columnCount, quote, out T record))
                    {
                        rowTaken = false;
                        recordCount++;
                        Current = record;
                        bound = true;
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // Setters are user code, and what they change in the context must not reach the caller.
            if (context is not null && ExecutionContext.Capture() != context)
                ExecutionContext.Restore(context);
            return bound;
        }

        private ValueTask<bool> MoveNextInScope()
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
                if (failure is { } plainFailure)
                {
                    failure = null;
                    return FailAsync(plainFailure);
                }

                CsvAsyncStreamReader source = reader ?? Open();
                while (true)
                {
                    // state keeps calls from overlapping, so rows that are already scanned need no further check for it.
                    if (rowTaken)
                    {
                        rowTaken = false;
                    }
                    else if (!source.TryMoveNextScanned(cancellationToken))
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
                    }

                    if (TryBind(source))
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
            bindsPlainFields = !binder.NeedsHeaderResolution && binder.BindsPlainFields && progress is null;
            progressInterval = options.ProgressIntervalRows > 0 ? options.ProgressIntervalRows : DEFAULT_PROGRESS_INTERVAL;
            return opened;
        }

        private async ValueTask<bool> AwaitMoveNextAsync(CsvAsyncStreamReader source, ValueTask<bool> moveNext)
        {
            try
            {
                while (await moveNext.ConfigureAwait(false))
                {
                    if (TryBind(source))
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

        private bool TryBind(CsvAsyncStreamReader source)
        {
            if (!TryBindRow(source.Current, out T? record))
            {
                return false;
            }

            recordCount++;
            if (progress is not null && recordCount % progressInterval == 0)
            {
                Csv.ReportProgress(progress, recordCount);
            }

            Current = record!;
            return true;
        }

        private bool TryBindRow(CsvRow<byte> row, out T? record)
        {
            ICsvSourceBinder<byte, T> activeBinder = binder!;
            if (activeBinder.NeedsHeaderResolution)
            {
                activeBinder.BindHeader(row, row.LineNumber);
                bindsPlainFields = activeBinder.BindsPlainFields && progress is null;
                record = default;
                return false;
            }

            return activeBinder.TryBind(row.ForBinding(), row.LineNumber, out record, errors: null);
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
