using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser;

public sealed partial class CsvPipeSequenceReader
{
    /// <summary>
    /// Zero-copy fast path for <see cref="CsvPipeRowAsyncEnumerable"/>: when buffered batch rows are ready,
    /// constructs a <see cref="CsvPipeRow"/> that borrows the pipe's <see cref="ReadOnlyMemory{T}"/> and
    /// the cursor's <c>ends</c> array directly without copying bytes or packing headers.
    /// </summary>
    internal bool TryMoveNextBorrowedRowFast(ref CsvPipeRow row, out CsvException? limitError)
    {
        if (Volatile.Read(ref lifecycleState) != STATE_DISPOSED &&
            BufferedIsTrustedMemory &&
            auxState is not { HasDeferredResult: true } &&
            cursor is not null)
        {
            readerFlags = (ushort)(readerFlags & ~(FLAG_HAS_CURRENT | FLAG_CURRENT_FROM_BATCH));

            while (cursor.TryTake(out var batchRow))
            {
                if ((options.MaxRowSize is { } maxRowSize && batchRow.Length > maxRowSize) ||
                    rowNumber >= options.MaxRowCount)
                {
                    limitError = CreateBatchLimitError(batchRow.Length);
                    row = default;
                    return false;
                }

                rowNumber++;
                if (remainingSkipRows > 0)
                {
                    remainingSkipRows--;
                    continue;
                }

                row = new CsvPipeRow(
                    bufferedFirstMemory.Slice(cursor.WindowBase + batchRow.RowStart, batchRow.Length),
                    cursor.ScratchEnds,
                    batchRow.EndsStart,
                    batchRow.RowStart,
                    batchRow.ColumnCount,
                    rowNumber,
                    TrackLineNumbers ? batchRow.SourceLine : rowNumber,
                    options.TrimFields,
                    EnableQuotes,
                    quote,
                    escape);
                limitError = null;
                return true;
            }
        }

        limitError = null;
        row = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CsvException CreateBatchLimitError(int rowLength)
    {
        try
        {
            Csv.EnsureRowSize(rowLength, options.MaxRowSize);
            Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
            rowNumber++;
            throw new InvalidOperationException("Unreachable: expected CSV limit validation failure.");
        }
        catch (CsvException ex)
        {
            return ex;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CsvPipeSequenceRow GetUntrustedCurrentRow()
    {
        var scope = new UntrustedCurrentRowScope(this);
        var builder = AsyncValueTaskMethodBuilder.Create();
        builder.Start(ref scope);
        return CreateCurrentRowFromUntrustedBuffer(scope.RowLength);
    }

    private CsvPipeSequenceRow CreateCurrentRowFromUntrustedBuffer(int rowLength)
    {
        ReadOnlySequence<byte> rowSequence = rowLength == 0
            ? ReadOnlySequence<byte>.Empty
            : new ReadOnlySequence<byte>(auxState!.UntrustedRowBuffer!, 0, rowLength);

        if (CurrentFromBatch)
        {
            var row = currentBatchRow;
            return new CsvPipeSequenceRow(
                rowSequence,
                cursor!.EndsOf(row),
                row.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                quote,
                escape,
                baseOffset: row.RowStart,
                parserOptions: options,
                dataShift: -row.RowStart);
        }

        return new CsvPipeSequenceRow(
            rowSequence,
            columnEndsBuffer.AsSpan(0, currentBatchRow.ColumnCount + 1),
            currentBatchRow.ColumnCount,
            currentRowNumber,
            currentSourceLineNumber,
            options.TrimFields,
            quote,
            escape,
            baseOffset: 0,
            parserOptions: options);
    }

    private int CopyCurrentRowToUntrustedBuffer()
    {
        AuxState cold = auxState ??= new AuxState();
        if (CurrentFromBatch)
        {
            var row = currentBatchRow;
            int rowLength = row.Length;
            if (rowLength == 0)
            {
                return 0;
            }

            byte[] buffer = cold.UntrustedRowBuffer is { Length: var currentLen } && currentLen >= rowLength
                ? cold.UntrustedRowBuffer
                : GrowRentedBuffer(ref cold.UntrustedRowBuffer, rowLength);
            bufferedData.FirstSpan.Slice(cursor!.WindowBase + row.RowStart, rowLength).CopyTo(buffer.AsSpan(0, rowLength));
            return rowLength;
        }
        else
        {
            if (currentRowData.IsEmpty)
            {
                return 0;
            }

            int rowLength = checked((int)currentRowData.Length);
            byte[] buffer = cold.UntrustedRowBuffer is { Length: var currentLen } && currentLen >= rowLength
                ? cold.UntrustedRowBuffer
                : GrowRentedBuffer(ref cold.UntrustedRowBuffer, rowLength);
            currentRowData.CopyTo(buffer.AsSpan(0, rowLength));
            return rowLength;
        }
    }

    private struct UntrustedCurrentRowScope(CsvPipeSequenceReader owner) : IAsyncStateMachine
    {
        public int RowLength;

        public void MoveNext()
        {
            owner.AcquireActiveLifecycleOrThrow();
            try
            {
                RowLength = owner.CopyCurrentRowToUntrustedBuffer();
            }
            finally
            {
                Volatile.Write(ref owner.lifecycleState, STATE_IDLE);
            }
        }

        public readonly void SetStateMachine(IAsyncStateMachine stateMachine) { }
    }

    internal CsvPipeRow CreateBorrowedCurrentRow(ref byte[]? rentedBuffer)
    {
        if (BufferedIsTrustedMemory)
        {
            return CreateBorrowedCurrentRowCore(ref rentedBuffer);
        }

        var scope = new CreateRowScope(this, rentedBuffer);
        var builder = AsyncValueTaskMethodBuilder.Create();
        try
        {
            builder.Start(ref scope);
            return scope.Result;
        }
        finally
        {
            rentedBuffer = scope.RentedBuffer;
        }
    }

    private CsvPipeRow CreateBorrowedCurrentRowCore(ref byte[]? rentedBuffer)
    {
        if (CurrentFromBatch)
        {
            var batchRow = currentBatchRow;
            ReadOnlyMemory<byte> rowMemory;
            if (BufferedIsTrustedMemory)
            {
                rowMemory = bufferedFirstMemory.Slice(cursor!.WindowBase + batchRow.RowStart, batchRow.Length);
            }
            else if (batchRow.Length == 0)
            {
                rowMemory = ReadOnlyMemory<byte>.Empty;
            }
            else
            {
                byte[] copyBuffer = rentedBuffer is { Length: var len } && len >= batchRow.Length
                    ? rentedBuffer
                    : GrowRentedBuffer(ref rentedBuffer, batchRow.Length);
                bufferedData.FirstSpan.Slice(cursor!.WindowBase + batchRow.RowStart, batchRow.Length).CopyTo(copyBuffer.AsSpan(0, batchRow.Length));
                rowMemory = copyBuffer.AsMemory(0, batchRow.Length);
            }

            return new CsvPipeRow(
                rowMemory,
                cursor!.ScratchEnds,
                batchRow.EndsStart,
                batchRow.RowStart,
                batchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                EnableQuotes,
                quote,
                escape);
        }

        if (currentRowData.IsEmpty)
        {
            return new CsvPipeRow(
                ReadOnlyMemory<byte>.Empty,
                columnEndsBuffer,
                endsStart: 0,
                baseOffset: 0,
                currentBatchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                EnableQuotes,
                quote,
                escape);
        }

        if (BufferedIsTrustedMemory && currentRowData.IsSingleSegment)
        {
            return new CsvPipeRow(
                currentRowData.First,
                columnEndsBuffer,
                endsStart: 0,
                baseOffset: 0,
                currentBatchRow.ColumnCount,
                currentRowNumber,
                currentSourceLineNumber,
                options.TrimFields,
                EnableQuotes,
                quote,
                escape);
        }

        int rowLength = checked((int)currentRowData.Length);
        byte[] buffer = rentedBuffer is { Length: var currentLen } && currentLen >= rowLength
            ? rentedBuffer
            : GrowRentedBuffer(ref rentedBuffer, rowLength);
        currentRowData.CopyTo(buffer.AsSpan(0, rowLength));

        return new CsvPipeRow(
            buffer.AsMemory(0, rowLength),
            columnEndsBuffer,
            endsStart: 0,
            baseOffset: 0,
            currentBatchRow.ColumnCount,
            currentRowNumber,
            currentSourceLineNumber,
            options.TrimFields,
            EnableQuotes,
            quote,
            escape);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] GrowRentedBuffer(ref byte[]? rentedBuffer, int requiredLength)
    {
        byte[] replacement = ArrayPool<byte>.Shared.Rent(Math.Max(requiredLength, 256));
        if (rentedBuffer is { } previous)
        {
            rentedBuffer = null;
            ArrayPool<byte>.Shared.Return(previous, clearArray: false);
        }

        rentedBuffer = replacement;
        return replacement;
    }

    /// <summary>
    /// Makes a row taken from the cursor's batch current, applying the row-size, row-count and skip rules
    /// the per-row path applies. Returns false when the row was skipped.
    /// </summary>
    private bool EmitBatchRow(CsvBatchRow row)
    {
        Csv.EnsureRowSize(row.Length, options.MaxRowSize);

        Csv.EnsureCanAddRow(rowNumber, options.MaxRowCount);
        rowNumber++;

        if (remainingSkipRows > 0)
        {
            remainingSkipRows--;
            return false;
        }

        currentBatchRow = row;
        CurrentFromBatch = true;
        currentRowNumber = rowNumber;
        currentSourceLineNumber = TrackLineNumbers ? row.SourceLine : rowNumber;
        HasCurrent = true;
        return true;
    }
}
