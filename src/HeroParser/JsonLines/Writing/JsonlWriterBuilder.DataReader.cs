using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// Non-generic fluent builder for exporting an <see cref="IDataReader"/> to UTF-8 JSONL without reflection.
/// </summary>
public sealed class JsonlWriterBuilder
{
    private JsonSerializerOptions? serializerOptions;
    private string newLine = "\n";
    private Encoding? encoding;
    private int? maxRowCount;
    private long? maxOutputSize;
    private bool writeFinalNewline;
    private JsonlSerializeErrorHandler? onError;

    internal JsonlWriterBuilder() { }

    /// <summary>Sets serializer options (e.g., <see cref="JsonSerializerOptions.Encoder"/>) for JSONL output.</summary>
    public JsonlWriterBuilder WithJsonOptions(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        serializerOptions = options;
        return this;
    }

    /// <summary>Sets the line separator (default <c>"\n"</c>).</summary>
    public JsonlWriterBuilder WithNewLine(string newLine)
    {
        if (string.IsNullOrEmpty(newLine))
            throw new ArgumentException("NewLine must not be empty.", nameof(newLine));
        this.newLine = newLine;
        return this;
    }

    /// <summary>Sets the output encoding (default UTF-8 without BOM).</summary>
    public JsonlWriterBuilder WithEncoding(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        this.encoding = encoding;
        return this;
    }

    /// <summary>Caps the number of records that may be written.</summary>
    public JsonlWriterBuilder WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        return this;
    }

    /// <summary>Caps the maximum output byte count.</summary>
    public JsonlWriterBuilder WithMaxOutputSize(long? bytes)
    {
        maxOutputSize = bytes;
        return this;
    }

    /// <summary>Whether to emit a final newline after the last record (default <see langword="false"/>).</summary>
    public JsonlWriterBuilder WithFinalNewline(bool value = true)
    {
        writeFinalNewline = value;
        return this;
    }

    /// <summary>Registers a per-record serialization error handler.</summary>
    public JsonlWriterBuilder OnError(JsonlSerializeErrorHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        onError = handler;
        return this;
    }

    private JsonlWriteOptions BuildOptions() => new()
    {
        SerializerOptions = serializerOptions,
        NewLine = newLine,
        Encoding = encoding,
        MaxRowCount = maxRowCount,
        MaxOutputSize = maxOutputSize,
        WriteFinalNewline = writeFinalNewline,
        OnError = onError
    };

    /// <summary>Streams rows from an <see cref="IDataReader"/> into a writable <see cref="Stream"/> without reflection.</summary>
    public void ToStream(Stream stream, IDataReader reader, bool leaveOpen = true)
        => Jsonl.WriteFromDataReader(stream, reader, BuildOptions(), leaveOpen);

    /// <summary>Streams rows from an <see cref="IDataReader"/> directly to a JSONL file without reflection.</summary>
    public void ToFile(string path, IDataReader reader)
        => Jsonl.WriteFromDataReaderToFile(path, reader, BuildOptions());

    /// <summary>Serializes rows from an <see cref="IDataReader"/> into a JSONL string without reflection.</summary>
    public string ToText(IDataReader reader)
        => Jsonl.WriteFromDataReaderToText(reader, BuildOptions());

    /// <summary>Asynchronously streams rows from a <see cref="DbDataReader"/> into a writable <see cref="Stream"/> without reflection.</summary>
    public ValueTask ToStreamAsync(Stream stream, DbDataReader reader, bool leaveOpen = true, CancellationToken cancellationToken = default)
        => Jsonl.WriteFromDataReaderAsync(stream, reader, BuildOptions(), leaveOpen, cancellationToken);

    /// <summary>Asynchronously streams rows from a <see cref="DbDataReader"/> directly to a JSONL file without reflection.</summary>
    public ValueTask ToFileAsync(string path, DbDataReader reader, CancellationToken cancellationToken = default)
        => Jsonl.WriteFromDataReaderToFileAsync(path, reader, BuildOptions(), cancellationToken);
}
