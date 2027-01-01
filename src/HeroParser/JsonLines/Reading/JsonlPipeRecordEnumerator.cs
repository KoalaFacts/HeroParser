using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace HeroParser.JsonLines.Reading;

internal readonly struct JsonlPipeRecordEnumerator<T>(
    PipeReader reader,
    JsonlReadOptions options,
    JsonlLineDeserializer<T> deserializer)
{
    public async IAsyncEnumerable<T> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var processor = new JsonlLineProcessor<T>(options, deserializer);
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
                shouldYield = processor.TryProcess(line.Utf8.Span, line.LineNumber, out value);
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
}
