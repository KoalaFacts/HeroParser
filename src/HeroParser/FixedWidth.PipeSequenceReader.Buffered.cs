using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;

namespace HeroParser;

internal sealed partial class FixedWidthPipeSequenceReader
{
    private bool TryAdvanceBuffered(CancellationToken cancellationToken, bool allowRelease, out bool hasMore)
    {
        var unreadBuffer = bufferedData;
        if (options.RecordLength is { } recordLength)
        {
            while (FixedWidth.TryReadPipeFixedLengthRecord(ref unreadBuffer, recordLength, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (remainingSkipRows > 0 || PendingHeaderRow)
                {
                    if (remainingSkipRows > 0)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        if (TrackSourceLineNumbers)
                        {
                            bool endedWithCr = PreviousRecordEndedWithCr;
                            sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                            PreviousRecordEndedWithCr = endedWithCr;
                        }

                        remainingSkipRows--;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        if (TrackSourceLineNumbers)
                        {
                            bool endedWithCr = PreviousRecordEndedWithCr;
                            sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                            PreviousRecordEndedWithCr = endedWithCr;
                        }

                        PendingHeaderRow = false;
                        bufferedData = unreadBuffer;
                        continue;
                    }

                    int rowStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;
                    if (TrackSourceLineNumbers)
                    {
                        bool endedWithCr = PreviousRecordEndedWithCr;
                        sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                        PreviousRecordEndedWithCr = endedWithCr;
                    }

                    PendingHeaderRow = false;
                    currentRowData = rowData;
                    currentRecordNumber = 0;
                    currentSourceLineNumber = rowStartLine;
                    HasCurrent = true;
                    bufferedData = unreadBuffer;
                    hasMore = true;
                    return true;
                }

                FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                recordCount++;

                int recordStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;
                if (TrackSourceLineNumbers)
                {
                    bool endedWithCr = PreviousRecordEndedWithCr;
                    sourceLineNumber += new FixedWidthLineScanner().CountNewlines(rowData, ref endedWithCr);
                    PreviousRecordEndedWithCr = endedWithCr;
                }

                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = recordStartLine;
                HasCurrent = true;
                bufferedData = unreadBuffer;
                hasMore = true;
                return true;
            }

            if (BufferedIsCompleted && unreadBuffer.Length > 0 && remainingSkipRows <= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (PendingHeaderRow)
                {
                    ReadOnlySequence<byte> partialHeader = unreadBuffer;
                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(partialHeader);
                        PendingHeaderRow = false;
                        unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                        bufferedData = unreadBuffer;
                    }
                    else
                    {
                        PendingHeaderRow = false;
                        unreadBuffer = unreadBuffer.Slice(unreadBuffer.End);
                        currentRowData = partialHeader;
                        currentRecordNumber = 0;
                        currentSourceLineNumber = TrackSourceLineNumbers ? sourceLineNumber : 0;
                        HasCurrent = true;
                        bufferedData = unreadBuffer;
                        hasMore = true;
                        return true;
                    }
                }
                else
                {
                    FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                    FixedWidth.ThrowInvalidPipeRecordLength(
                        recordLength,
                        unreadBuffer.Length,
                        recordCount < int.MaxValue ? recordCount + 1 : int.MaxValue,
                        sourceLineNumber,
                        TrackSourceLineNumbers);
                }
            }
        }
        else
        {
            while (FixedWidth.TryReadPipeLineRecord(ref unreadBuffer, BufferedIsCompleted, out var rowData))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rowStartLine = TrackSourceLineNumbers ? sourceLineNumber : 0;

                if (remainingSkipRows > 0)
                {
                    ValidateDiscardedRowIfNeeded(rowData);
                    remainingSkipRows--;
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (PendingHeaderRow)
                {
                    if (!CaptureHeaderRow)
                    {
                        ValidateDiscardedRowIfNeeded(rowData);
                        PendingHeaderRow = false;
                        if (TrackSourceLineNumbers)
                        {
                            sourceLineNumber++;
                        }

                        bufferedData = unreadBuffer;
                        continue;
                    }

                    PendingHeaderRow = false;
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    currentRowData = rowData;
                    currentRecordNumber = 0;
                    currentSourceLineNumber = rowStartLine;
                    HasCurrent = true;
                    bufferedData = unreadBuffer;
                    hasMore = true;
                    return true;
                }

                if (rowData.Length == 0 && options.SkipEmptyLines)
                {
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                if (options.CommentCharacter is { } commentChar &&
                    StartsWithComment(rowData, commentChar))
                {
                    ValidateDiscardedRowIfNeeded(rowData);
                    if (TrackSourceLineNumbers)
                    {
                        sourceLineNumber++;
                    }

                    bufferedData = unreadBuffer;
                    continue;
                }

                FixedWidth.EnsureCanAddRecord(recordCount, options.MaxRecordCount);
                recordCount++;
                currentRowData = rowData;
                currentRecordNumber = recordCount;
                currentSourceLineNumber = rowStartLine;
                HasCurrent = true;
                bufferedData = unreadBuffer;

                if (TrackSourceLineNumbers)
                {
                    sourceLineNumber++;
                }

                hasMore = true;
                return true;
            }
        }

        if (!allowRelease)
        {
            bufferedData = unreadBuffer;
            hasMore = false;
            return false;
        }

        if (!BufferedIsCompleted)
        {
            ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length);
            hasMore = false;
            return false;
        }

        ReleaseBufferedRead(unreadBuffer.Start, unreadBuffer.Length, markCompleted: true);
        Completed = true;
        hasMore = false;
        return true;
    }

    private bool CanUseBufferedFastPath()
    {
        if (!HasBufferedRead || !BufferedIsTrustedMemory)
        {
            return false;
        }

        bool switchedToUtf8Bom = Utf8BomDetected && !ConfiguredHasUtf8Preamble;
        if (auxState is { DecodeCommentFallback: true } && !switchedToUtf8Bom)
        {
            return false;
        }

        if (auxState is not { ValidateDiscardedRows: true })
        {
            return true;
        }

        return remainingSkipRows == 0 && (!PendingHeaderRow || CaptureHeaderRow);
    }
}
