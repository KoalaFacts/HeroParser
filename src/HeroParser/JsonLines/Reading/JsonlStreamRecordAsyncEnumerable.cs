using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Asynchronously reads records from a stream. Records that are already buffered complete synchronously, without an async
/// state machine for each of them; only reading the stream goes through one.
/// </summary>
/// <param name="openStream">Provides the stream when enumeration starts.</param>
/// <param name="leaveOpen">Whether to leave the stream open at the end.</param>
/// <param name="prepare">Provides the read options and what turns lines into records, when enumeration starts.</param>
/// <param name="methodCancellationToken">Token passed to the method that created this sequence.</param>
internal sealed class JsonlStreamRecordAsyncEnumerable<T>(
    Func<Stream> openStream,
    bool leaveOpen,
    Func<(JsonlReadOptions Options, JsonlLineDeserializer<T> Deserializer)> prepare,
    CancellationToken methodCancellationToken) : IAsyncEnumerable<T>
{
    private const int READ_SIZE = 64 * 1024;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(openStream, leaveOpen, prepare, methodCancellationToken, cancellationToken);

    private sealed class Enumerator : IAsyncEnumerator<T>
    {
        private const int STATE_IDLE = 0;
        private const int STATE_ACTIVE = 1;
        private const int STATE_FINISHED = 2;

        private readonly Func<Stream> openStream;
        private readonly bool leaveOpen;
        private readonly Func<(JsonlReadOptions Options, JsonlLineDeserializer<T> Deserializer)> prepare;
        private readonly CancellationTokenSource? linkedCancellation;
        private readonly CancellationToken cancellationToken;

        private Stream? stream;
        private JsonlLineReader? lineReader;
        private JsonlLineProcessor<T>? processor;
        private int state;

        public Enumerator(
            Func<Stream> openStream,
            bool leaveOpen,
            Func<(JsonlReadOptions Options, JsonlLineDeserializer<T> Deserializer)> prepare,
            CancellationToken methodCancellationToken,
            CancellationToken enumeratorCancellationToken)
        {
            this.openStream = openStream;
            this.leaveOpen = leaveOpen;
            this.prepare = prepare;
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
            // Not an atomic step, which would cost much for a short record. A call made while another one is pending is
            // still refused; only calls from two threads at the same instant could miss each other.
            if (state != STATE_IDLE)
            {
                return state == STATE_FINISHED
                    ? new ValueTask<bool>(false)
                    : ValueTask.FromException<bool>(new NotSupportedException("Concurrent MoveNextAsync calls are not supported."));
            }

            state = STATE_ACTIVE;
            // Setters and error handlers are user code, and the contexts they change must not reach the caller. An async
            // method takes care of that; here it is done by hand, which needs a context that can be captured.
            if (processor is null || ExecutionContext.Capture() is not { } context)
                return ReadOnAsync(hasBuffered: processor is not null);

            SynchronizationContext? synchronization = SynchronizationContext.Current;
            bool found = false;
            Exception? failure = null;
            try
            {
                found = TryReadBufferedRecord();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            if (SynchronizationContext.Current != synchronization)
                SynchronizationContext.SetSynchronizationContext(synchronization);
            if (ExecutionContext.Capture() != context)
                ExecutionContext.Restore(context);

            if (found)
            {
                Volatile.Write(ref state, STATE_IDLE);
                return new ValueTask<bool>(true);
            }
            return failure is null ? ReadOnAsync(hasBuffered: false) : FailAsync(failure);
        }

        public ValueTask DisposeAsync()
        {
            int previous = Interlocked.CompareExchange(ref state, STATE_FINISHED, STATE_IDLE);
            return previous switch
            {
                // The caller stopped here, which is not a failure, so one from the disposal is reported.
                STATE_IDLE => ReleaseAsync(suppressFailure: false),
                STATE_ACTIVE => ValueTask.FromException(
                    new NotSupportedException("Cannot dispose an async enumerator while MoveNextAsync is still in progress.")),
                _ => default
            };
        }

        private bool TryReadBufferedRecord()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!lineReader!.TryReadBufferedLine(out ReadOnlyMemory<byte> line, out long lineNumber))
                    return false;
                if (processor!.TryProcess(line.Span, lineNumber, out T? value))
                {
                    Current = value!;
                    return true;
                }
            }
        }

        /// <summary>Opens the stream if necessary, and reads it until there is a record or the end.</summary>
        /// <param name="hasBuffered">Whether lines may be left in the buffer.</param>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> ReadOnAsync(bool hasBuffered)
        {
            try
            {
                if (processor is null)
                {
                    Open();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                while (hasBuffered || await lineReader!.TryFillBufferAsync(cancellationToken).ConfigureAwait(false))
                {
                    hasBuffered = false;
                    if (TryReadBufferedRecord())
                    {
                        Volatile.Write(ref state, STATE_IDLE);
                        return true;
                    }
                }
            }
            catch
            {
                await ReleaseAsync(suppressFailure: true).ConfigureAwait(false);
                throw;
            }
            await ReleaseAsync(suppressFailure: false).ConfigureAwait(false);
            return false;
        }

        private void Open()
        {
            stream = openStream();
            (JsonlReadOptions options, JsonlLineDeserializer<T> deserializer) = prepare();
            lineReader = new JsonlLineReader(stream, options, leaveOpen: true, READ_SIZE);
            processor = new JsonlLineProcessor<T>(options, deserializer);
        }

        private async ValueTask<bool> FailAsync(Exception failure)
        {
            await ReleaseAsync(suppressFailure: true).ConfigureAwait(false);
            ExceptionDispatchInfo.Throw(failure);
            return false;
        }

        /// <summary>Releases the stream, which happens as soon as the end or a failure is reported.</summary>
        /// <param name="suppressFailure">Whether an earlier failure reaches the caller, which one from here must not hide.</param>
        private async ValueTask ReleaseAsync(bool suppressFailure)
        {
            Volatile.Write(ref state, STATE_FINISHED);
            lineReader?.Dispose();
            linkedCancellation?.Dispose();
            if (leaveOpen || stream is null)
                return;
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception) when (suppressFailure)
            {
                // The enumeration has already failed, and that exception reaches the caller.
            }
        }
    }
}
