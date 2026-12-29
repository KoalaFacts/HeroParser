namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvAsyncStreamWriter
{
    private CsvStreamWriter? rowWriter;

    /// <summary>
    /// Lends the buffer to a synchronous writer, so that a whole row can be written without async calls.
    /// Call <see cref="TakeBufferBack"/> before anything else is written, also when the row fails.
    /// </summary>
    internal CsvStreamWriter LendBuffer()
    {
        ThrowIfDisposed();
        rowWriter ??= CsvStreamWriter.CreateBorrowing(options);
        rowWriter.Borrow(new(charBuffer, charBufferPosition, totalCharsWritten, isFirstFieldInRow, currentRowColumnCount));
        return rowWriter;
    }

    /// <summary>Goes on after what the synchronous writer has written.</summary>
    internal void TakeBufferBack(CsvStreamWriter borrower)
        => (charBuffer, charBufferPosition, totalCharsWritten, isFirstFieldInRow, currentRowColumnCount) = borrower.GetState();

    /// <summary>Writes the buffer out if another row may not fit.</summary>
    internal ValueTask FlushNearlyFullBufferAsync(CancellationToken cancellationToken)
        => charBuffer.Length - charBufferPosition >= CsvStreamWriter.ROW_RESERVE ? ValueTask.CompletedTask : FlushCharBufferAsync(cancellationToken);
}
