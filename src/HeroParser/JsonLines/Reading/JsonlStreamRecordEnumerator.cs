using System.Runtime.CompilerServices;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Asynchronously reads records from a stream. Work is asynchronous only while the stream is read, not for each record.
/// </summary>
/// <param name="openStream">Provides the stream when enumeration starts.</param>
/// <param name="leaveOpen">Whether to leave the stream open at the end.</param>
/// <param name="prepare">Provides the read options and what turns lines into records, when enumeration starts.</param>
internal readonly struct JsonlStreamRecordEnumerator<T>(
    Func<Stream> openStream,
    bool leaveOpen,
    Func<(JsonlReadOptions Options, JsonlLineDeserializer<T> Deserializer)> prepare)
{
    private const int READ_SIZE = 64 * 1024;

    public async IAsyncEnumerable<T> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Stream stream = openStream();
        bool faulted = true;
        try
        {
            (JsonlReadOptions options, JsonlLineDeserializer<T> deserializer) = prepare();
            using var lineReader = new JsonlLineReader(stream, options, leaveOpen: true, READ_SIZE);
            var processor = new JsonlLineProcessor<T>(options, deserializer);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (lineReader.TryReadBufferedLine(out ReadOnlyMemory<byte> line, out long lineNumber))
                {
                    if (processor.TryProcess(line.Span, lineNumber, out T? value))
                    {
                        // The caller may stop here, which is not a failure.
                        faulted = false;
                        yield return value!;
                        faulted = true;
                    }
                }
                else if (!await lineReader.TryFillBufferAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            faulted = false;
        }
        finally
        {
            if (!leaveOpen)
                await DisposeAsync(stream, suppressFailure: faulted).ConfigureAwait(false);
        }
    }

    /// <summary>Disposes the stream without hiding an earlier failure behind one from the disposal.</summary>
    private static async ValueTask DisposeAsync(Stream stream, bool suppressFailure)
    {
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception) when (suppressFailure)
        {
            // The enumeration has already failed, and that exception reaches the caller.
        }
    }
}
