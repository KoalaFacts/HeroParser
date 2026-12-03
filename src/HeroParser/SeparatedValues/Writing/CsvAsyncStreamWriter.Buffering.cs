using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
#if NET6_0_OR_GREATER
using System.Threading.Tasks.Sources;
#endif
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvAsyncStreamWriter
{
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private async ValueTask EnsureCapacityAsync(int required, CancellationToken cancellationToken)
    {
        if (charBufferPosition + required > charBuffer.Length)
        {
            await FlushCharBufferAsync(cancellationToken).ConfigureAwait(false);

            // If still not enough capacity after flush, grow the buffer
            if (required > charBuffer.Length)
            {
                GrowCharBuffer(required);
            }
        }
    }

    private ValueTask EnsurePreambleWrittenAsync(CancellationToken cancellationToken)
    {
        if (haveWrittenPreamble)
            return ValueTask.CompletedTask;

        haveWrittenPreamble = true;
        var preamble = encoding.Preamble;
        if (preamble.IsEmpty)
            return ValueTask.CompletedTask;

        if (preamble.Length > byteBuffer.Length)
        {
            var oldByteBuffer = byteBuffer;
            byteBuffer = RentByteBuffer(preamble.Length);
            ReturnByteBuffer(oldByteBuffer);
        }

        preamble.CopyTo(byteBuffer);
        return stream.WriteAsync(byteBuffer.AsMemory(0, preamble.Length), cancellationToken);
    }

#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask FlushCharBufferAsync(CancellationToken cancellationToken)
    {
        if (charBufferPosition > 0)
        {
            if (!haveWrittenPreamble)
            {
                await EnsurePreambleWrittenAsync(cancellationToken).ConfigureAwait(false);
            }

            // Track total output size for DoS protection
            totalCharsWritten += charBufferPosition;
            if (maxOutputSize.HasValue && totalCharsWritten > maxOutputSize.Value)
            {
                throw new CsvException(
                    CsvErrorCode.OutputSizeExceeded,
                    $"Output size {totalCharsWritten} exceeds maximum of {maxOutputSize.Value}");
            }

            // Convert chars to bytes
            int byteCount = encoding.GetByteCount(charBuffer.AsSpan(0, charBufferPosition));

            // Ensure byte buffer is large enough
            if (byteCount > byteBuffer.Length)
            {
                var oldByteBuffer = byteBuffer;
                byteBuffer = RentByteBuffer(byteCount);
                ReturnByteBuffer(oldByteBuffer);
            }

            int bytesWritten = encoding.GetBytes(charBuffer.AsSpan(0, charBufferPosition), byteBuffer);

            // Write bytes to stream
            await stream.WriteAsync(byteBuffer.AsMemory(0, bytesWritten), cancellationToken).ConfigureAwait(false);

            charBufferPosition = 0;
        }
    }

    private void GrowCharBuffer(int minimumRequired)
    {
        int newSize = Math.Max(charBuffer.Length * 2, minimumRequired);
        var oldBuffer = charBuffer;
        charBuffer = RentCharBuffer(newSize);
        ReturnCharBuffer(oldBuffer);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(CsvAsyncStreamWriter));
        }
    }

    /// <summary>
    /// Asynchronously flushes the buffer and releases resources.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
#if NET6_0_OR_GREATER
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;

        try
        {
            await FlushCharBufferAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            ReturnCharBuffer(charBuffer);
            ReturnByteBuffer(byteBuffer);
            charBuffer = null!;
            byteBuffer = null!;

            if (!leaveOpen)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private char[] RentCharBuffer(int minimumLength)
    {
        return charPool.Rent(minimumLength);
    }

    private byte[] RentByteBuffer(int minimumLength)
    {
        return bytePool.Rent(minimumLength);
    }

    private void ReturnCharBuffer(char[] toReturn)
    {
        charPool.Return(toReturn, clearArray: false);
    }

    private void ReturnByteBuffer(byte[] toReturn)
    {
        bytePool.Return(toReturn, clearArray: false);
    }
}
