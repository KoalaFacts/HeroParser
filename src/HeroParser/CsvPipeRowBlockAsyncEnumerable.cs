using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Core;

namespace HeroParser;

internal sealed class CsvPipeRowBlockAsyncEnumerable(
    PipeReader reader,
    CsvReadOptions options,
    CancellationToken methodCancellationToken) : IAsyncEnumerable<CsvPipeRowBlock>
{
    private const int DEFAULT_BLOCK_CAPACITY = 256;

    public IAsyncEnumerator<CsvPipeRowBlock> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(reader, options, methodCancellationToken, cancellationToken);

    private sealed class Enumerator : IAsyncEnumerator<CsvPipeRowBlock>
    {
        private readonly PipeReader reader;
        private readonly CsvReadOptions options;
        private readonly CancellationToken cancellationToken;
        private readonly CancellationTokenSource? linkedCancellationSource;
        private CsvPipeSequenceReader? sequenceReader;
        private CsvPipeRow[]? blockRows;
        private byte[]? rentedRowBuffer;
        private Exception? pendingError;
        private bool disposed;
        private bool completed;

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
                linkedCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(
                    methodCancellationToken,
                    enumeratorCancellationToken);
                cancellationToken = linkedCancellationSource.Token;
            }
        }

        public CsvPipeRowBlock Current { get; private set; }

        public async ValueTask<bool> MoveNextAsync()
        {
            if (disposed || completed)
                return false;

            if (pendingError is { } error)
            {
                pendingError = null;
                await DisposeForPendingFailureAsync().ConfigureAwait(false);
                ExceptionDispatchInfo.Capture(error).Throw();
                return false;
            }

            if (cancellationToken.IsCancellationRequested)
                cancellationToken.ThrowIfCancellationRequested();

            CsvPipeSequenceReader? reader = sequenceReader;
            if (reader is not null)
            {
                CsvPipeRow[] rows = blockRows ??= ArrayPool<CsvPipeRow>.Shared.Rent(DEFAULT_BLOCK_CAPACITY);
                int pendingCount = reader.TakeBorrowedRowBatch(rows.AsSpan(), out CsvException? pendingLimitError);
                if (pendingLimitError is not null)
                {
                    pendingError = pendingLimitError;
                    if (pendingCount > 0)
                    {
                        Current = new CsvPipeRowBlock(rows, pendingCount);
                        return true;
                    }

                    pendingError = null;
                    await DisposeForPendingFailureAsync().ConfigureAwait(false);
                    ExceptionDispatchInfo.Capture(pendingLimitError).Throw();
                    return false;
                }

                if (pendingCount > 0)
                {
                    Current = new CsvPipeRowBlock(rows, pendingCount);
                    return true;
                }
            }
            else
            {
                reader = sequenceReader = new CsvPipeSequenceReader(this.reader, options);
            }

            if (!await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                completed = true;
                Current = default;
                return false;
            }

            CsvPipeRow[] block = blockRows ??= ArrayPool<CsvPipeRow>.Shared.Rent(DEFAULT_BLOCK_CAPACITY);
            block[0] = reader.CreateBorrowedCurrentRow(ref rentedRowBuffer);
            int count = 1 + reader.TakeBorrowedRowBatch(block.AsSpan(1), out CsvException? limitError);
            if (limitError is not null)
                pendingError = limitError;

            Current = new CsvPipeRowBlock(block, count);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            if (!disposed)
                await DisposeCoreAsync().ConfigureAwait(false);
        }

        private async ValueTask DisposeForPendingFailureAsync()
        {
            try
            {
                await DisposeCoreAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                // Preserve the primary limit failure if PipeReader cleanup also throws.
            }
        }

        private async ValueTask DisposeCoreAsync()
        {
            if (disposed)
                return;

            disposed = true;
            Current = default;
            try
            {
                if (sequenceReader is { } readerToDispose)
                {
                    sequenceReader = null;
                    await readerToDispose.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                if (rentedRowBuffer is { } bufferToReturn)
                {
                    rentedRowBuffer = null;
                    ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
                }

                if (blockRows is { } rowsToReturn)
                {
                    blockRows = null;
                    ArrayPool<CsvPipeRow>.Shared.Return(rowsToReturn, clearArray: false);
                }

                linkedCancellationSource?.Dispose();
            }
        }
    }
}
