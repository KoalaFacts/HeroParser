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

internal sealed class FixedWidthPipeRowAsyncEnumerable : IAsyncEnumerable<FixedWidthPipeRow>, IAsyncEnumerator<FixedWidthPipeRow>
{
    private const int STATE_UNACQUIRED = 0;
    private const int STATE_IDLE = 1;
    private const int STATE_TERMINAL_IN_FLIGHT = 2;

    private readonly PipeReader reader;
    private readonly FixedWidthReadOptions options;
    private readonly CancellationToken methodCancellationToken;
    private CancellationTokenSource? linkedCancellationSource;
    private CancellationToken cancellationToken;

    private FixedWidthPipeSequenceReader? sequenceReader;
    private PendingMoveNext? pendingMoveNext;
    private byte[]? rentedRowBuffer;
    private int state;
    private bool completed;
    private bool readerCompleted;

    public FixedWidthPipeRowAsyncEnumerable(
        PipeReader reader,
        FixedWidthReadOptions options,
        CancellationToken cancellationToken)
    {
        this.reader = reader;
        this.options = options;
        methodCancellationToken = cancellationToken;
    }

    public IAsyncEnumerator<FixedWidthPipeRow> GetAsyncEnumerator(CancellationToken enumeratorCancellationToken = default)
    {
        FixedWidthPipeRowAsyncEnumerable enumerator =
            Interlocked.CompareExchange(ref state, STATE_IDLE, STATE_UNACQUIRED) == STATE_UNACQUIRED
                ? this
                : new FixedWidthPipeRowAsyncEnumerable(reader, options, methodCancellationToken) { state = STATE_IDLE };

        enumerator.InitializeCancellation(enumeratorCancellationToken);
        return enumerator;
    }

    private void InitializeCancellation(CancellationToken enumeratorCancellationToken)
    {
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

    public FixedWidthPipeRow Current { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> MoveNextAsync()
    {
        Current = default;

        if (completed)
        {
            return ValueTask.FromResult(false);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return CompleteReaderInIsolatedScope(cancellationToken);
        }

        sequenceReader ??= new FixedWidthPipeSequenceReader(reader, options);

        ValueTask<bool> moveNextTask = sequenceReader.MoveNextAsync(cancellationToken);
        if (!moveNextTask.IsCompleted)
        {
            return (pendingMoveNext ??= new PendingMoveNext(this)).Start(moveNextTask);
        }

        if (moveNextTask.IsCompletedSuccessfully)
        {
            if (!moveNextTask.Result)
            {
                return CompleteReaderInIsolatedScope(CancellationToken.None);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return CompleteReaderInIsolatedScope(cancellationToken);
            }

            try
            {
                Current = sequenceReader.CreateBorrowedCurrentRow(ref rentedRowBuffer);
                return ValueTask.FromResult(true);
            }
            catch (OperationCanceledException oce)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return DisposeAndRethrowAsync(oce);
                }

                var builder = AsyncValueTaskMethodBuilder<bool>.Create();
                builder.SetException(oce);
                return builder.Task;
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                return ex is FixedWidthException or IOException
                    ? DisposeAndRethrowAsync(ex)
                    : ValueTask.FromException<bool>(ex);
            }
        }

        bool retryable = (moveNextTask.IsCanceled && !cancellationToken.IsCancellationRequested)
            || sequenceReader.ConsumeLastMoveNextWasRetryable();
        return retryable
            ? moveNextTask
            : DisposeOnTerminalFailureAsync(moveNextTask);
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
            Volatile.Write(ref state, STATE_IDLE);
        }
    }

    private async ValueTask<bool> CompleteAndCancelAsync(ValueTask completeTask, CancellationToken cancellationToken)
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
            Volatile.Write(ref state, STATE_IDLE);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    private async ValueTask<bool> DisposeOnTerminalFailureAsync(ValueTask<bool> failedTask)
    {
        Volatile.Write(ref state, STATE_TERMINAL_IN_FLIGHT);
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
            Volatile.Write(ref state, STATE_IDLE);
        }
    }

    private async ValueTask<bool> DisposeAndRethrowAsync(Exception failure)
    {
        Volatile.Write(ref state, STATE_TERMINAL_IN_FLIGHT);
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
            Volatile.Write(ref state, STATE_IDLE);
        }
    }

    private sealed class PendingMoveNext : IValueTaskSource<bool>
    {
        private readonly FixedWidthPipeRowAsyncEnumerable owner;
        private readonly Action onMoveNextCompleted;
        private ManualResetValueTaskSourceCore<bool> core;
        private ConfiguredValueTaskAwaitable<bool>.ConfiguredValueTaskAwaiter moveNextAwaiter;
        private int inFlight;

        public PendingMoveNext(FixedWidthPipeRowAsyncEnumerable owner)
        {
            this.owner = owner;
            onMoveNextCompleted = OnMoveNextCompleted;
        }

        internal bool IsInFlight => Volatile.Read(ref inFlight) != 0;

        public ValueTask<bool> Start(ValueTask<bool> pending)
        {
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
                    owner.cancellationToken.ThrowIfCancellationRequested();
                    failedDuringRowCopy = true;
                    owner.Current = owner.sequenceReader!.CreateBorrowedCurrentRow(ref owner.rentedRowBuffer);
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
                bool shouldComplete = failedDuringRowCopy
                    ? failure is FixedWidthException or IOException ||
                      (failure is OperationCanceledException && owner.cancellationToken.IsCancellationRequested)
                    : !((failure is OperationCanceledException && !owner.cancellationToken.IsCancellationRequested)
                        || (owner.sequenceReader?.ConsumeLastMoveNextWasRetryable() ?? false));
                if (shouldComplete)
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
            Volatile.Write(ref inFlight, 0);
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetResult(result);
        }

        private void CompleteException(Exception exception)
        {
            Volatile.Write(ref inFlight, 0);
            core.RunContinuationsAsynchronously = !RuntimeHelpers.TryEnsureSufficientExecutionStack();
            core.SetException(exception);
        }

        public bool GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => PipeSynchronizationContextContinuation.OnCompleted(ref core, continuation, state, token, flags);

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

    private ValueTask DisposeCore()
    {
        if (Volatile.Read(ref state) == STATE_TERMINAL_IN_FLIGHT || pendingMoveNext is { IsInFlight: true })
        {
            return ValueTask.FromException(
                new NotSupportedException("Cannot dispose an async enumerator while MoveNextAsync is still in progress."));
        }

        completed = true;
        Current = default;
        if (rentedRowBuffer is { } bufferToReturn)
        {
            rentedRowBuffer = null;
            ArrayPool<byte>.Shared.Return(bufferToReturn, clearArray: false);
        }

        CancellationTokenSource? ctsToDispose = linkedCancellationSource;
        linkedCancellationSource = null;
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
                return DisposeSlowAsync(disposeTask, ctsToDispose);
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
                ctsToDispose?.Dispose();
            }
        }
    }

    private struct CompleteTerminalScope(FixedWidthPipeRowAsyncEnumerable owner, CancellationToken cancelToken) : IAsyncStateMachine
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

                    Result = ValueTask.FromCanceled<bool>(cancelToken);
                }
                else
                {
                    Volatile.Write(ref owner.state, STATE_TERMINAL_IN_FLIGHT);
                    Result = owner.CompleteAndCancelAsync(completeTask, cancelToken);
                }
            }
            else
            {
                if (completeTask.IsCompletedSuccessfully)
                {
                    Result = ValueTask.FromResult(false);
                }
                else
                {
                    Volatile.Write(ref owner.state, STATE_TERMINAL_IN_FLIGHT);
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
                Result = reader.CompleteAsync();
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

    private struct DisposeScope(FixedWidthPipeRowAsyncEnumerable owner) : IAsyncStateMachine
    {
        public ValueTask Result;

        public void MoveNext() => Result = owner.DisposeCore();
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static async ValueTask DisposeSlowAsync(ValueTask disposeTask, CancellationTokenSource? ctsToDispose)
    {
        using (ctsToDispose)
        {
            await disposeTask.ConfigureAwait(false);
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
