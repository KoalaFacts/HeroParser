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
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    internal static void EnsureCanAddRecord(int currentRecordCount, int maxRecordCount)
    {
        if (currentRecordCount >= maxRecordCount)
        {
            throw new FixedWidthException(
                FixedWidthErrorCode.TooManyRecords,
                $"Maximum record count of {maxRecordCount} exceeded.");
        }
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
