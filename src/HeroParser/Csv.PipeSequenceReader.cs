using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser;

public static partial class Csv
{
    /// <summary>
    /// Creates a borrowed CSV reader over a <see cref="PipeReader"/> without copying each row.
    /// </summary>
    /// <param name="reader">The pipe reader to read from.</param>
    /// <param name="options">Optional parser options.</param>
    /// <returns>
    /// A reader whose <see cref="CsvPipeSequenceReader.Current"/> row is backed by the underlying
    /// <see cref="ReadOnlySequence{T}"/> and is only valid until the next <c>MoveNextAsync</c> call.
    /// </returns>
    public static CsvPipeSequenceReader CreatePipeSequenceReader(
        PipeReader reader,
        CsvReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        options ??= CsvReadOptions.Default;
        options.Validate();
        return new CsvPipeSequenceReader(reader, options);
    }

    internal static bool TryProcessUtf8Bom(ref ReadOnlySequence<byte> buffer, bool isCompleted, ref bool bomProcessed)
    {
        if (bomProcessed)
        {
            return true;
        }

        if (buffer.Length < 3)
        {
            // A live pipe need not wait for three bytes if the available prefix
            // already rules out a BOM. Only EF and EF BB remain ambiguous.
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
        }

        bomProcessed = true;
        return true;
    }

    internal static int CountNewlines(ReadOnlySequence<byte> sequence)
    {
        int count = 0;
        bool previousWasCr = false;

        foreach (var segment in sequence)
        {
            var span = segment.Span;
            if (span.IsEmpty)
            {
                // Empty sequence segments must not break a CRLF pair between non-empty segments.
                continue;
            }

            int start = 0;

            if (previousWasCr)
            {
                if (!span.IsEmpty && span[0] == (byte)'\n')
                {
                    start = 1;
                }

                previousWasCr = false;
            }

            for (int i = start; i < span.Length; i++)
            {
                if (span[i] == (byte)'\n')
                {
                    count++;
                }
                else if (span[i] == (byte)'\r')
                {
                    count++;
                    if (i + 1 < span.Length && span[i + 1] == (byte)'\n')
                    {
                        i++;
                    }
                    else if (i + 1 == span.Length)
                    {
                        previousWasCr = true;
                    }
                }
            }
        }

        return count;
    }

    internal static bool IsLineTerminated(ReadOnlySpan<byte> span, int consumed)
    {
        if ((uint)(consumed - 1) >= (uint)span.Length)
        {
            return false;
        }

        byte last = span[consumed - 1];
        return last is (byte)'\n' or (byte)'\r';
    }

    internal static int ParsePipeSequenceRow(
        ReadOnlySequence<byte> rowData,
        CsvReadOptions options,
        int rowNumber,
        byte quote,
        byte? escape,
        Span<int> columnEnds)
    {
        if (rowData.IsEmpty)
        {
            return 0;
        }

        if (rowData.IsSingleSegment)
        {
            var parseResult = new CsvRowParser(options).ParseRow<byte, NoTrackLineNumbers>(
                rowData.FirstSpan,
                columnEnds);

            return parseResult.ColumnCount;
        }

        const byte space = (byte)' ';
        const byte tab = (byte)'\t';
        byte delimiter = (byte)options.Delimiter;
        bool enableQuotes = options.EnableQuotedFields;

        if (options.CommentCharacter is { } commentChar)
        {
            var commentReader = new SequenceReader<byte>(rowData);
            while (commentReader.TryRead(out byte value))
            {
                if (value == (byte)commentChar)
                {
                    return 0;
                }

                if (value != space && value != tab)
                {
                    break;
                }
            }
        }

        columnEnds[0] = -1;

        var reader = new SequenceReader<byte>(rowData);
        int columnCount = 0;
        int currentStart = 0;
        bool inQuotes = false;
        int quoteStartPosition = -1;

        while (reader.TryRead(out byte current))
        {
            int index = checked((int)(reader.Consumed - 1));

            if (escape.HasValue && current == escape.Value && reader.Remaining > 0)
            {
                reader.Advance(1);
                continue;
            }

            if (enableQuotes && current == quote)
            {
                if (inQuotes && reader.TryPeek(out byte next) && next == quote)
                {
                    reader.Advance(1);
                    continue;
                }

                if (!inQuotes)
                {
                    quoteStartPosition = index;
                }

                inQuotes = !inQuotes;
                continue;
            }

            if (enableQuotes && inQuotes && !options.AllowNewlinesInsideQuotes &&
                (current == (byte)'\r' || current == (byte)'\n'))
            {
                throw new CsvException(
                    CsvErrorCode.ParseError,
                    "Newlines inside quoted fields are disabled. Enable AllowNewlinesInsideQuotes to parse them.");
            }

            if (enableQuotes && inQuotes)
            {
                continue;
            }

            if (current == delimiter)
            {
                AppendPipeColumn(index, ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
            }
        }

        if (enableQuotes && inQuotes)
        {
            throw CsvException.UnterminatedQuote(
                "Unterminated quoted field detected while parsing CSV data.",
                rowNumber,
                quoteStartPosition);
        }

        AppendFinalPipeColumn(checked((int)rowData.Length), ref columnCount, ref currentStart, columnEnds, options.MaxColumnCount, options.MaxFieldSize);
        return columnCount;
    }

    private static void AppendPipeColumn(
        int delimiterIndex,
        ref int columnCount,
        ref int currentStart,
        Span<int> columnEnds,
        int maxColumns,
        int? maxFieldLength)
    {
        if (columnCount + 1 > maxColumns)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumns,
                $"Row has more than {maxColumns} columns");
        }

        int fieldLength = delimiterIndex - currentStart;
        if (maxFieldLength.HasValue && fieldLength > maxFieldLength.Value)
        {
            throw new CsvException(
                CsvErrorCode.ParseError,
                $"Field length {fieldLength} exceeds maximum allowed length of {maxFieldLength.Value}");
        }

        columnEnds[columnCount + 1] = delimiterIndex;
        columnCount++;
        currentStart = delimiterIndex + 1;
    }

    private static void AppendFinalPipeColumn(
        int rowLength,
        ref int columnCount,
        ref int currentStart,
        Span<int> columnEnds,
        int maxColumns,
        int? maxFieldLength)
    {
        if (columnCount + 1 > maxColumns)
        {
            throw new CsvException(
                CsvErrorCode.TooManyColumns,
                $"Row has more than {maxColumns} columns");
        }

        int fieldLength = rowLength - currentStart;
        if (maxFieldLength.HasValue && fieldLength > maxFieldLength.Value)
        {
            throw new CsvException(
                CsvErrorCode.ParseError,
                $"Field length {fieldLength} exceeds maximum allowed length of {maxFieldLength.Value}");
        }

        columnEnds[columnCount + 1] = rowLength;
        columnCount++;
    }
}
