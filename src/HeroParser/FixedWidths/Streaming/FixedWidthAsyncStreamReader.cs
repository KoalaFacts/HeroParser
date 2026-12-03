using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.FixedWidths;
using System.Globalization;

namespace HeroParser.FixedWidths.Streaming;

/// <summary>
/// Async fixed-width reader that streams from a file or stream without loading the entire payload into memory.
/// </summary>
public sealed partial class FixedWidthAsyncStreamReader : IAsyncDisposable
{
    // Absolute maximum buffer size (128 MB) to prevent unbounded memory growth
    internal const int ABSOLUTE_MAX_BUFFER_SIZE = 128 * 1024 * 1024;

    private const int LEASE_DISPOSED_BIT = 0x4000_0000;
    private const int LEASE_AWAITING_GET_RESULT_BIT = 0x2000_0000;
    private const int LEASE_ACTIVE_MASK = 0x1FFF_FFFF;

    private readonly ArrayPool<char> charPool;
    private readonly ArrayPool<byte> bytePool;
    private readonly CountingReadStream countingStream;
    private readonly FixedWidthReadOptions options;
    private readonly bool trackLineNumbers;
    private readonly int readChunkSize;
    private readonly int maxBufferSize;

    internal int GetMaxBufferSize() => maxBufferSize;
    internal bool HasRetainedStagedBuffer => stagedChars is not null;
    private readonly byte[] configuredPreamble;
    private Encoding activeEncoding;
    private Decoder decoder;
    private char[] buffer;
    private char[]? stagedChars;
    private int stagedOffset;
    private int stagedLength;
    private byte[] byteBuffer;
    private int leaseState;
    private int byteOffset;
    private int byteLength;
    private bool configuredPreambleSettled;
    private bool detectEncoding;
    private bool streamEof;
    private bool decoderFlushed;
    private int preambleMatched;
    private int offset;
    private int length;
    private int recordCount;
    // Keep track of fully skipped preamble records across canceled reads.
    private long initialRowsSkipped;
    private int sourceLineNumber;
    private bool previousRecordEndedWithCr;
    private bool endOfStream;
    private bool pendingCapCrConsumed;
    private bool hasCurrent;
    private int currentRowStart;
    private int currentRowLength;
    private int currentLineNumber;
    private int currentSourceLineNumber;
    private int lineScanned;
    private bool hasDeferredResult;
    private bool deferredResult;
    private bool suppressCleanupFailure;
    private SteadyStateRefillSource? steadyRefillSource;
    private RawByteReadSource? rawReadSource;

    internal void SuppressCleanupFailureOnDispose() => suppressCleanupFailure = true;

    private bool IsSteadyState =>
        configuredPreambleSettled
        && !detectEncoding
        && initialRowsSkipped >= (options.HasHeaderRow ? (long)options.SkipRows + 1 : options.SkipRows);

    /// <summary>The current row; valid until the next <see cref="MoveNextAsync"/> call.</summary>
    public FixedWidthCharSpanRow Current
    {
        get
        {
            ThrowIfDisposed();
            if (!hasCurrent)
            {
                throw new InvalidOperationException("No current row is available. Call MoveNextAsync() first.");
            }

            return new FixedWidthCharSpanRow(
                buffer.AsSpan(currentRowStart, currentRowLength),
                currentLineNumber,
                currentSourceLineNumber,
                options);
        }
    }

    /// <summary>Gets the number of raw bytes consumed from the underlying stream.</summary>
    public long BytesRead => countingStream.BytesRead;

    internal FixedWidthAsyncStreamReader(
        Stream stream,
        FixedWidthReadOptions options,
        Encoding encoding,
        bool leaveOpen,
        int initialBufferSize,
        int maxBufferSize = ABSOLUTE_MAX_BUFFER_SIZE)
    {
        if (!stream.CanRead)
        {
            throw new ArgumentException("Stream was not readable.", nameof(stream));
        }

        this.options = options;
        trackLineNumbers = options.TrackSourceLineNumbers;
        this.maxBufferSize = maxBufferSize;
        int logicalReadSize = initialBufferSize > 0 ? Math.Max(initialBufferSize, 128) : 1024;
        readChunkSize = Math.Min(logicalReadSize, maxBufferSize);
        // Resolve the decoder and snapshot any configured preamble once before renting pooled arrays
        // so constructor failures never leak pooled buffers and fragmented reads avoid per-chunk allocations.
        activeEncoding = encoding;
        decoder = encoding.GetDecoder();
        try
        {
            var preambleSpan = encoding.Preamble;
            configuredPreamble = preambleSpan.IsEmpty ? [] : preambleSpan.ToArray();
        }
        catch (NotSupportedException)
        {
            configuredPreamble = [];
        }
        // Use shared pools for better memory efficiency - arrays are always cleared on return.
        charPool = ArrayPool<char>.Shared;
        bytePool = ArrayPool<byte>.Shared;
        countingStream = new CountingReadStream(stream, options, leaveOpen);
        long minCharCapacity = Math.Max(
            Math.Max(initialBufferSize, 4096),
            activeEncoding.GetMaxCharCount(readChunkSize));
        buffer = RentBuffer((int)Math.Min(minCharCapacity, maxBufferSize));
        try
        {
            byteBuffer = bytePool.Rent(readChunkSize);
        }
        catch
        {
            ReturnBuffer(buffer);
            buffer = null!;
            throw;
        }
        byteOffset = 0;
        byteLength = 0;
        configuredPreambleSettled = configuredPreamble.Length == 0;
        detectEncoding = true;
        streamEof = false;
        decoderFlushed = false;
        preambleMatched = 0;
        offset = 0;
        length = 0;
        recordCount = 0;
        initialRowsSkipped = 0;
        sourceLineNumber = 1;
        previousRecordEndedWithCr = false;
        endOfStream = false;
        leaseState = 0;
        hasCurrent = false;
        currentRowStart = 0;
        currentRowLength = 0;
        currentLineNumber = 0;
        currentSourceLineNumber = 1;
    }

    /// <summary>
    /// Advances to the next record, reading from the underlying stream asynchronously as needed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when another record was parsed; otherwise, <see langword="false"/>.</returns>
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            EnterActiveOperation();
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }

        bool handedOff = false;
        try
        {
            hasCurrent = false;
            if (cancellationToken.IsCancellationRequested)
            {
                return FromCanceledException(new OperationCanceledException(cancellationToken));
            }

            if (options.MaxInputSize is not null)
            {
                options.ValidateInputSize(countingStream.BytesRead);
            }

            if (hasDeferredResult)
            {
                hasDeferredResult = false;
                hasCurrent = deferredResult;
                return ValueTask.FromResult(deferredResult);
            }

            if (!IsSteadyState)
            {
                handedOff = true;
                return MoveNextInitialAsync(cancellationToken);
            }

            if (TryMoveNextSteadyState(cancellationToken, allowStreamRead: false, out bool hasRow, out _, out bool useCapFallback))
            {
                return ValueTask.FromResult(hasRow);
            }

            handedOff = true;
            return MoveNextSteadySlow(cancellationToken, useCapFallback);
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            if (!handedOff)
            {
                ExitActiveOperation();
            }
        }
    }

    private ValueTask<bool> MoveNextSteadySlow(CancellationToken cancellationToken, bool startWithCapFallback)
    {
        var scope = new MoveNextSteadySlowScope(this, cancellationToken, startWithCapFallback);
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.Start(ref scope);
        return scope.Result;
    }

    private ValueTask<bool> MoveNextSteadySlowCore(CancellationToken cancellationToken, bool startWithCapFallback)
    {
        bool handedOff = false;
        try
        {
            if (startWithCapFallback)
            {
                lineScanned = 0;
                handedOff = true;
                return MoveNextCapFallbackAsync(cancellationToken);
            }

            while (true)
            {
                if (TryMoveNextSteadyState(cancellationToken, allowStreamRead: true, out bool hasRow, out ValueTask<int> pendingRead, out bool useCapFallback))
                {
                    return ValueTask.FromResult(hasRow);
                }

                if (useCapFallback)
                {
                    lineScanned = 0;
                    handedOff = true;
                    return MoveNextCapFallbackAsync(cancellationToken);
                }

                if (pendingRead.IsCompleted)
                {
                    CompleteSteadyByteRead(pendingRead.GetAwaiter().GetResult(), cancellationToken);
                    continue;
                }

                SteadyStateRefillSource source;
                if (Volatile.Read(ref steadyRefillSource) is { CanReuse: true } reusable)
                {
                    source = reusable;
                }
                else
                {
                    source = new SteadyStateRefillSource(this);
                    Volatile.Write(ref steadyRefillSource, source);
                }
                handedOff = true;
                return source.Start(pendingRead, cancellationToken);
            }
        }
        catch (OperationCanceledException oce)
        {
            return FromCanceledException(oce);
        }
        catch (Exception ex) when (ex is not StackOverflowException)
        {
            return ValueTask.FromException<bool>(ex);
        }
        finally
        {
            if (!handedOff)
            {
                ExitActiveOperation();
            }
        }
    }

    private struct MoveNextSteadySlowScope(
        FixedWidthAsyncStreamReader owner,
        CancellationToken cancellationToken,
        bool startWithCapFallback) : IAsyncStateMachine
    {
        public ValueTask<bool> Result;

        public void MoveNext() => Result = owner.MoveNextSteadySlowCore(cancellationToken, startWithCapFallback);
        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    private static ValueTask<bool> FromCanceledException(OperationCanceledException oce)
    {
        var builder = AsyncValueTaskMethodBuilder<bool>.Create();
        builder.SetException(oce);
        return builder.Task;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> MoveNextInitialAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Use a widened sum and resume any partial skip after cancellation.
            if (recordCount == 0)
            {
                if (initialRowsSkipped < options.SkipRows)
                {
                    await SkipInitialRowsAsync(options.SkipRows, cancellationToken).ConfigureAwait(false);
                }

                if (options.HasHeaderRow && initialRowsSkipped == options.SkipRows)
                {
                    await SkipHeaderRowAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (options.RecordLength is { } fixedLength)
            {
                return await MoveNextFixedLengthAsync(fixedLength, cancellationToken).ConfigureAwait(false);
            }

            return await MoveNextLineBasedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitActiveOperation();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> MoveNextCapFallbackAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await MoveNextLineBasedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitActiveOperation();
        }
    }
}
