using System.Diagnostics.CodeAnalysis;

namespace HeroParser.Htbs.Reading;

public sealed partial class HtbRecordReader<T>
{
    /// <summary>
    /// Reads the next record asynchronously from the stream.
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    public ValueTask<bool> ReadNextAsync()
        => ReadNextAsync(CancellationToken.None);

    /// <summary>
    /// Reads the next record asynchronously from the stream with cancellation support.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel async I/O and stop reading.</param>
    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    public ValueTask<bool> ReadNextAsync(CancellationToken cancellationToken)
    {
        // A record that is already in the buffer needs no I/O, so it is read without an async state machine.
        if (recordHeaderParsed
            && !cancellationToken.IsCancellationRequested
            && RecordsRead < options.MaxRowCount
            && IsNextRecordBuffered(columnTypes))
        {
            try
            {
                if (TryReadBufferedRecord())
                {
                    return new ValueTask<bool>(true);
                }
            }
            catch (Exception ex)
            {
                if (!ShouldSkipFailedRecord(ex))
                {
                    return ValueTask.FromException<bool>(ex);
                }
                return SkipFailedRecordAndReadNextAsync(cancellationToken);
            }
        }

        return ReadNextUnbufferedAsync(cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    private async ValueTask<bool> SkipFailedRecordAndReadNextAsync(CancellationToken cancellationToken)
    {
        await SkipRestOfFailedRecordAsync(cancellationToken).ConfigureAwait(false);
        return await ReadNextUnbufferedAsync(cancellationToken).ConfigureAwait(false);
    }

    [RequiresUnreferencedCode("Reflection-based HTB deserialization requires dynamic binding which is not Native AOT-safe.")]
    private async ValueTask<bool> ReadNextUnbufferedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        activeCancellationToken = cancellationToken;
        try
        {
            if (!recordHeaderParsed)
            {
                await ParseRecordHeaderAsync(cancellationToken).ConfigureAwait(false);
            }

            while (RecordsRead < options.MaxRowCount)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (await IsEndOfStreamAsync(cancellationToken).ConfigureAwait(false))
                    {
                        CurrentRecord = default;
                        return false;
                    }

                    if (await BufferNextRecordAsync(columnTypes, readsOnlyWhole, cancellationToken).ConfigureAwait(false))
                    {
                        if (TryReadBufferedRecord())
                        {
                            return true;
                        }
                        continue;
                    }

                    // The record is larger than the buffer, or the stream ends inside it.
                    T rec = await ReadRecordByColumnAsync(cancellationToken).ConfigureAwait(false);
                    if (AcceptRecord(rec))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException || !ShouldSkipFailedRecord(ex))
                    {
                        throw;
                    }
                    await SkipRestOfFailedRecordAsync(cancellationToken).ConfigureAwait(false);
                    if (!HasAdvancedSinceLastSkip())
                    {
                        throw;
                    }
                }
            }

            if (RecordsRead >= options.MaxRowCount && !await IsEndOfStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                throw CreateMaxRowCountException();
            }

            CurrentRecord = default;
            return false;
        }
        finally
        {
            activeCancellationToken = default;
        }
    }

    [RequiresUnreferencedCode("Validation using attributes requires reflection.")]
    private bool TryReadBufferedRecord() => AcceptRecord(ReadRecord());

    /// <summary>Counts and validates a record. Returns <see langword="false"/> when SkipRows drops it.</summary>
    [RequiresUnreferencedCode("Validation using attributes requires reflection.")]
    private bool AcceptRecord(T record)
    {
        IncrementRecordCount();
        if (RecordsRead <= options.SkipRows)
        {
            return false;
        }

        ValidateRecord(record);
        CurrentRecord = record;
        return true;
    }

    private async ValueTask<T> ReadRecordByColumnAsync(CancellationToken cancellationToken)
    {
        await ReadMaskAsync(nullMask, cancellationToken).ConfigureAwait(false);
        StartValues(wholeRecord: false);

        T rec = new();
        for (int i = 0; i < columnTypes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StartColumn(i);
            bool isNull = IsNull(i);
            if (binder!.IsColumnBound(i))
            {
                await binder.BindFieldAsync(rec, i, this, isNull).ConfigureAwait(false);
            }
            else if (!isNull)
            {
                await SkipColumnValueAsync(columnTypes[i], cancellationToken).ConfigureAwait(false);
            }
        }
        EndValues();
        return rec;
    }
}
