namespace HeroParser.Htbs.Reading;

public sealed partial class HtbRecordReader<T>
{
    // Whether a failed record can be skipped at all. Only then does its end have to be found again.
    private readonly bool maySkipFailedRecords;

    // Where the current record is being read: the column, and the position at which its value starts. The column is
    // past the last one between records. A binder that reads a whole record doesn't tell its column, so the record
    // then counts from its first value, which is still in the buffer.
    private int currentColumn;
    private long currentValueStart;
    private bool readsWholeRecord;
    private bool recordIsBuffered;
    private long lastSkipPosition = -1;

    private T ReadSkippableRecord()
    {
        // A record that is completely in the buffer can be read again from its start when a value fails. A larger one
        // is read by column, which keeps track of the position.
        recordIsBuffered = BufferNextRecord(columnTypes, readsOnlyWhole);
        ReadMask(nullMask);
        if (bindsWholeRecords && (recordIsBuffered || readsOnlyWhole))
        {
            StartValues(wholeRecord: true);
            if (binder!.TryReadRecord(this, nullMask, out T? whole))
            {
                EndValues();
                return whole;
            }
            bindsWholeRecords = false;
        }

        return ReadColumns();
    }

    private void StartValues(bool wholeRecord)
    {
        currentColumn = 0;
        currentValueStart = BytesRead;
        readsWholeRecord = wholeRecord;
    }

    private void StartColumn(int column)
    {
        currentColumn = column;
        currentValueStart = BytesRead;
    }

    private void EndValues() => currentColumn = columnTypes.Length;

    // A struct that is not completely in the buffer is cut off by the end of the stream.
    private bool CanSkipFailedRecord => currentColumn >= columnTypes.Length || !readsWholeRecord || recordIsBuffered;

    /// <summary>
    /// Whether reading got any further since the last skip. When it didn't, the stream itself keeps failing, and
    /// trying again would go on until the row limit, or forever without one.
    /// </summary>
    private bool HasAdvancedSinceLastSkip()
    {
        long previous = lastSkipPosition;
        lastSkipPosition = BytesRead;
        return lastSkipPosition > previous;
    }

    /// <summary>Moves to the end of a record that failed, so that reading continues with the next one.</summary>
    private void SkipRestOfFailedRecord()
    {
        for (int i = FindFirstUnreadColumn(); i < columnTypes.Length; i++)
        {
            if (!IsNull(i))
                SkipColumnValue(columnTypes[i]);
        }

        EndValues();
    }

    /// <inheritdoc cref="SkipRestOfFailedRecord"/>
    private async ValueTask SkipRestOfFailedRecordAsync(CancellationToken cancellationToken)
    {
        for (int i = FindFirstUnreadColumn(); i < columnTypes.Length; i++)
        {
            if (!IsNull(i))
                await SkipColumnValueAsync(columnTypes[i], cancellationToken).ConfigureAwait(false);
        }

        EndValues();
    }

    private int FindFirstUnreadColumn()
    {
        if (currentColumn >= columnTypes.Length)
            return currentColumn;

        if (readsWholeRecord)
            RewindInBuffer(currentValueStart);

        // Every value takes at least one byte and is taken from the buffer in one piece, before it is converted.
        return BytesRead > currentValueStart ? currentColumn + 1 : currentColumn;
    }

    private bool IsNull(int column) => (nullMask[column / 8] & (1 << (column % 8))) != 0;
}
