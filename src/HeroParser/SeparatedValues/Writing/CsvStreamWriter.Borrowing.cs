using System.Numerics;
using HeroParser.Validation;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvStreamWriter
{
    // Written out before a row that may not fit, so that ordinary rows never enlarge the buffer.
    internal const int ROW_RESERVE = 1024;

    // True for a writer that fills the buffer of a CsvAsyncStreamWriter, which alone may write it out.
    private readonly bool borrowsBuffer;

    // While a generated writer writes a record, its values follow the options as the property accessors do.
    private bool writesRecord;
    private string? recordNumberFormat;
    private NumericRangeCheck?[]? recordRanges;

    /// <summary>
    /// Starts a record of a generated writer: null becomes <see cref="CsvWriteOptions.NullValue"/>, numbers use
    /// <see cref="CsvWriteOptions.NumberFormat"/>, booleans are never quoted, and the row stays in the buffer until
    /// <see cref="EndRecord"/>, so that it can be discarded.
    /// </summary>
    /// <param name="ranges">For each column, the range its numbers must lie in, or null if none has one.</param>
    internal void BeginRecord(NumericRangeCheck?[]? ranges)
    {
        recordRanges = ranges;
        IsOutOfRange = false;
        writesRecord = true;
        recordNumberFormat = numberFormat;
    }

    /// <summary>Ends a record, whether it was written or failed.</summary>
    internal void EndRecord()
    {
        writesRecord = false;
        recordNumberFormat = null;
        recordRanges = null;
        if (!borrowsBuffer && buffer.Length - bufferPosition < ROW_RESERVE)
            FlushBuffer();
    }

    /// <summary>Whether a number of the current or last record lies outside the range of its column.</summary>
    internal bool IsOutOfRange { get; private set; }

    private void CheckRange<T>(T value)
    {
        int column = currentRowColumnCount - 1;
        if (column < recordRanges!.Length && recordRanges[column] is { } range && !range.Contains(value))
            IsOutOfRange = true;
    }

    private static bool IsNumber<T>()
        => typeof(T) == typeof(int) || typeof(T) == typeof(long) || typeof(T) == typeof(decimal) ||
            typeof(T) == typeof(double) || typeof(T) == typeof(float) || typeof(T) == typeof(short) ||
            typeof(T) == typeof(byte) || typeof(T) == typeof(uint) || typeof(T) == typeof(ulong) ||
            typeof(T) == typeof(ushort) || typeof(T) == typeof(sbyte) || typeof(T) == typeof(Half) ||
            typeof(T) == typeof(Int128) || typeof(T) == typeof(UInt128) || typeof(T) == typeof(BigInteger);

    /// <summary>
    /// Creates a writer that has no output of its own. It writes into the buffer that <see cref="Borrow"/> gives it,
    /// and enlarges that buffer instead of flushing it.
    /// </summary>
    internal static CsvStreamWriter CreateBorrowing(CsvWriteOptions options)
        => new(TextWriter.Null, options, leaveOpen: true, borrowsBuffer: true);

    /// <summary>Continues another writer's output.</summary>
    internal void Borrow(CsvBufferState state)
    {
        buffer = state.Buffer;
        bufferPosition = state.Position;
        totalCharsWritten = state.FlushedChars;
        isFirstFieldInRow = state.IsFirstFieldInRow;
        currentRowColumnCount = state.ColumnCount;
    }

    /// <summary>The state from which the owner of the buffer goes on. The buffer can be another one than before.</summary>
    internal CsvBufferState GetState()
        => new(buffer, bufferPosition, totalCharsWritten, isFirstFieldInRow, currentRowColumnCount);

    private void GrowBufferKeepingContent(int required)
    {
        char[] smaller = buffer;
        char[] larger = RentBuffer(Math.Max(smaller.Length * 2, bufferPosition + required));
        smaller.AsSpan(0, bufferPosition).CopyTo(larger);
        buffer = larger;
        ReturnBuffer(smaller);
    }
}
