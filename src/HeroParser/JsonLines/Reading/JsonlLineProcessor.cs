using System.Globalization;
using System.Text;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Applies the read options to each line of one JSONL source: skipping, limits, deserialization and error handling.
/// </summary>
internal sealed class JsonlLineProcessor<T>(JsonlReadOptions options, JsonlLineDeserializer<T> deserializer)
{
    private long recordIndex;
    private int skipped;

    /// <summary>Gets the number of records produced so far.</summary>
    public long RecordsRead { get; private set; }

    /// <summary>Processes the next line.</summary>
    /// <param name="line">The line without its terminator.</param>
    /// <param name="lineNumber">The 1-based line number.</param>
    /// <param name="value">The record when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="false"/> when the line produces no record.</returns>
    public bool TryProcess(ReadOnlySpan<byte> line, long lineNumber, out T? value)
    {
        value = default;
        if (options.SkipEmptyLines && IsWhitespace(line))
            return false;

        if (skipped < options.SkipRows)
        {
            skipped++;
            return false;
        }

        if (RecordsRead >= options.MaxRowCount)
        {
            throw new JsonlException(
                JsonlErrorCode.TooManyRows,
                string.Create(CultureInfo.InvariantCulture, $"Number of records exceeds the configured MaxRowCount of {options.MaxRowCount:N0}."),
                lineNumber);
        }

        try
        {
            value = deserializer.Deserialize(line, lineNumber);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            Exception? failure = HandleFailure(ex, line, lineNumber);
            if (failure == ex)
                throw;
            if (failure is not null)
                throw failure;
            recordIndex++;
            return false;
        }

        recordIndex++;
        RecordsRead++;
        return true;
    }

    /// <summary>Returns the exception to throw, or null when the options say to skip the line.</summary>
    private Exception? HandleFailure(Exception ex, ReadOnlySpan<byte> line, long lineNumber)
    {
        Exception reported = ex is Validation.ValidationException vex
            ? new JsonlValidationHelper().AttachLineNumber(vex, lineNumber)
            : ex;

        if (options.OnError is not null)
        {
            var context = new JsonlDeserializeErrorContext
            {
                LineNumber = lineNumber,
                RecordIndex = recordIndex,
                RawLine = Encoding.UTF8.GetString(line),
                TargetType = typeof(T)
            };
            if (options.OnError(context, reported) == JsonlDeserializeErrorAction.SkipRecord)
                return null;
        }
        else if (ex is Validation.ValidationException)
        {
            return options.ValidationMode == Validation.ValidationMode.Lenient ? null : reported;
        }
        else if (ex is JsonlException)
        {
            return ex;
        }

        return new JsonlException(JsonlErrorCode.DeserializeError, $"Failed to deserialize line: {reported.Message}", lineNumber, reported);
    }

    private static bool IsWhitespace(ReadOnlySpan<byte> line)
    {
        foreach (byte b in line)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }
        return true;
    }
}
