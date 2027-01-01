using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Enumerates strongly-typed records deserialized from a JSONL stream. Each line is parsed independently.
/// </summary>
/// <typeparam name="T">The record type to deserialize.</typeparam>
public sealed class JsonlRecordReader<T> : IEnumerable<T>, IDisposable
{
    private readonly JsonlLineReader lineReader;
    private readonly JsonlReadOptions options;
    private readonly JsonlLineDeserializer<T> deserializer;
    private bool enumerated;
    private bool disposed;

    /// <summary>
    /// Initializes a new reader using a <see cref="JsonTypeInfo{T}"/> for AOT-safe deserialization.
    /// </summary>
    public JsonlRecordReader(Stream stream, JsonTypeInfo<T> typeInfo, JsonlReadOptions? options = null, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(typeInfo);
        this.options = options ?? JsonlReadOptions.Default;
        this.options.Validate();
        deserializer = new JsonlLineDeserializer<T>(typeInfo, this.options);
        lineReader = new JsonlLineReader(stream, this.options, leaveOpen);
    }

    /// <summary>
    /// Initializes a new reader using reflection-based <see cref="System.Text.Json"/> deserialization.
    /// Pass a <see cref="JsonTypeInfo{T}"/> for AOT/trimming support.
    /// </summary>
    [RequiresUnreferencedCode("JSON deserialization without JsonTypeInfo<T> uses reflection. Pass a JsonTypeInfo<T> from a JsonSerializerContext for AOT/trimming support.")]
    [RequiresDynamicCode("JSON deserialization without JsonTypeInfo<T> uses runtime code generation.")]
    public JsonlRecordReader(Stream stream, JsonlReadOptions? options = null, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        this.options = options ?? JsonlReadOptions.Default;
        this.options.Validate();
        deserializer = new JsonlLineDeserializer<T>(this.options);
        lineReader = new JsonlLineReader(stream, this.options, leaveOpen);
    }

    /// <inheritdoc/>
    public IEnumerator<T> GetEnumerator()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (enumerated)
        {
            throw new InvalidOperationException(
                "A JsonlRecordReader<T> can only be enumerated once. Materialize results to a list if multiple passes are needed.");
        }
        enumerated = true;
        return EnumerateCore();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private IEnumerator<T> EnumerateCore()
    {
        // Records can be read only once, so nothing is needed afterwards, even if the caller never disposes the reader.
        using JsonlLineReader source = lineReader;
        var processor = new JsonlLineProcessor<T>(options, deserializer);
        while (lineReader.TryReadLine(out ReadOnlyMemory<byte> line, out long lineNumber))
        {
            if (!processor.TryProcess(line.Span, lineNumber, out T? value))
                continue;

            if (options.Progress is not null && (processor.RecordsRead % options.ProgressIntervalRows) == 0)
            {
                options.Progress.Report(new JsonlProgress
                {
                    LineNumber = lineNumber,
                    BytesRead = lineReader.BytesRead,
                    RecordsRead = processor.RecordsRead
                });
            }

            yield return value!;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lineReader.Dispose();
    }
}

internal readonly struct JsonlValidationHelper
{
    public bool IsJsonNullLiteral(ReadOnlySpan<byte> utf8)
        => utf8.Trim(" \t\r\n"u8).SequenceEqual("null"u8);

    public Validation.ValidationException AttachLineNumber(Validation.ValidationException exception, long lineNumber)
    {
        int clampedLine = (int)Math.Min(lineNumber, int.MaxValue);
        if (clampedLine <= 0)
            return exception;

        IReadOnlyList<Validation.ValidationError> existing = exception.Errors;
        bool needsUpdate = false;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].RowNumber == 0)
            {
                needsUpdate = true;
                break;
            }
        }

        if (!needsUpdate)
            return exception;

        var updated = new Validation.ValidationError[existing.Count];
        for (int i = 0; i < existing.Count; i++)
        {
            var err = existing[i];
            updated[i] = err.RowNumber == 0
                ? err with { RowNumber = clampedLine }
                : err;
        }

        return new Validation.ValidationException(updated);
    }
}
