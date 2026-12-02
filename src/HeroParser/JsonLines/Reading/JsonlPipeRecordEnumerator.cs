using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;

namespace HeroParser.JsonLines.Reading;

internal delegate T? JsonlPipeLineDeserializer<T>(ReadOnlySpan<byte> utf8, long lineNumber);

internal static class JsonlPipeRecordEnumerator
{
    public static async IAsyncEnumerable<T> EnumerateAsync<T>(
        PipeReader reader,
        JsonlReadOptions options,
        JsonlPipeLineDeserializer<T> deserializeLine,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long recordsRead = 0;
        long recordIndex = 0;
        int skipped = 0;

        var lineEnumerator = new JsonlPipeLineReader(reader, options).CreateEnumerator(cancellationToken);
        await using var lineEnumeratorDisposal = lineEnumerator.ConfigureAwait(false);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await lineEnumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch
            {
                lineEnumerator.SuppressCleanupFailureOnDispose();
                throw;
            }

            if (!hasNext)
            {
                break;
            }

            bool shouldYield;
            T? value;
            try
            {
                JsonlLine line = lineEnumerator.Current;
                ReadOnlySpan<byte> bytes = line.Utf8.Span;

                if (options.SkipEmptyLines && IsAllWhitespace(bytes))
                {
                    shouldYield = false;
                    value = default;
                }
                else if (skipped < options.SkipRows)
                {
                    skipped++;
                    shouldYield = false;
                    value = default;
                }
                else if (recordsRead >= options.MaxRowCount)
                {
                    throw new JsonlException(
                        JsonlErrorCode.TooManyRows,
                        string.Create(CultureInfo.InvariantCulture, $"Number of records exceeds the configured MaxRowCount of {options.MaxRowCount:N0}."),
                        line.LineNumber);
                }
                else
                {
                    shouldYield = true;
                    try
                    {
                        value = deserializeLine(bytes, line.LineNumber);
                        recordIndex++;
                        recordsRead++;
                    }
                    catch (Exception ex) when (options.OnError is not null && ex is not (OutOfMemoryException or OperationCanceledException))
                    {
                        Exception reportedException = ex is Validation.ValidationException vex
                            ? new JsonlValidationHelper().AttachLineNumber(vex, line.LineNumber)
                            : ex;

                        var ctx = new JsonlDeserializeErrorContext
                        {
                            LineNumber = line.LineNumber,
                            RecordIndex = recordIndex,
                            RawLine = Encoding.UTF8.GetString(bytes),
                            TargetType = typeof(T)
                        };

                        JsonlDeserializeErrorAction action = options.OnError(ctx, reportedException);
                        if (action == JsonlDeserializeErrorAction.Throw)
                        {
                            throw new JsonlException(
                                JsonlErrorCode.DeserializeError,
                                $"Failed to deserialize line: {reportedException.Message}",
                                line.LineNumber,
                                reportedException);
                        }

                        recordIndex++;
                        shouldYield = false;
                        value = default;
                    }
                    catch (Validation.ValidationException vex)
                    {
                        if (options.ValidationMode != Validation.ValidationMode.Lenient)
                        {
                            throw new JsonlValidationHelper().AttachLineNumber(vex, line.LineNumber);
                        }

                        recordIndex++;
                        shouldYield = false;
                        value = default;
                    }
                    catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException or JsonlException))
                    {
                        throw new JsonlException(
                            JsonlErrorCode.DeserializeError,
                            $"Failed to deserialize line: {ex.Message}",
                            line.LineNumber,
                            ex);
                    }
                }
            }
            catch
            {
                lineEnumerator.SuppressCleanupFailureOnDispose();
                throw;
            }

            if (shouldYield)
            {
                yield return value!;
            }
        }
    }

    private static bool IsAllWhitespace(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }
        return true;
    }
}
