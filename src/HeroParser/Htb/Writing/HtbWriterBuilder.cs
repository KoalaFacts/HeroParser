using System.Data;
using System.Data.Common;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// Non-generic fluent builder for exporting an <see cref="IDataReader"/> to the HTB binary format without reflection.
/// </summary>
public sealed class HtbWriterBuilder
{
    private HtbSchema? schema;
    private int? maxRowCount;
    private long? maxOutputSize;
    private HtbSerializeErrorHandler? onError;
    private IProgress<HtbWriteProgress>? progress;
    private int progressIntervalRows = 1000;

    internal HtbWriterBuilder() { }

    /// <summary>Sets an explicit HTB schema; when omitted, the schema is inferred from the reader.</summary>
    public HtbWriterBuilder WithSchema(HtbSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        this.schema = schema;
        return this;
    }

    /// <summary>Sets the maximum number of rows allowed to be written.</summary>
    public HtbWriterBuilder WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        return this;
    }

    /// <summary>Sets the maximum size of the output stream in bytes.</summary>
    public HtbWriterBuilder WithMaxOutputSize(long? size)
    {
        maxOutputSize = size;
        return this;
    }

    /// <summary>Sets a per-record serialization error handler.</summary>
    public HtbWriterBuilder OnError(HtbSerializeErrorHandler handler)
    {
        onError = handler;
        return this;
    }

    /// <summary>Sets a progress reporter.</summary>
    public HtbWriterBuilder WithProgress(IProgress<HtbWriteProgress> progressReporter, int intervalRows = 1000)
    {
        progress = progressReporter;
        progressIntervalRows = intervalRows;
        return this;
    }

    private HtbWriteOptions BuildOptions() => new()
    {
        MaxRowCount = maxRowCount,
        MaxOutputSize = maxOutputSize,
        OnError = onError,
        Progress = progress,
        ProgressIntervalRows = progressIntervalRows
    };

    /// <summary>Streams rows from an <see cref="IDataReader"/> into a writable <see cref="Stream"/> without reflection.</summary>
    public void ToStream(Stream stream, IDataReader reader, bool leaveOpen = true)
        => Htb.WriteFromDataReader(stream, reader, BuildOptions(), schema, leaveOpen);

    /// <summary>Streams rows from an <see cref="IDataReader"/> directly to an HTB file without reflection.</summary>
    public void ToFile(string path, IDataReader reader)
        => Htb.WriteFromDataReaderToFile(path, reader, BuildOptions(), schema);

    /// <summary>Serializes rows from an <see cref="IDataReader"/> into an in-memory HTB byte array without reflection.</summary>
    public byte[] ToBytes(IDataReader reader)
        => Htb.WriteFromDataReaderToBytes(reader, BuildOptions(), schema);

    /// <summary>Asynchronously streams rows from a <see cref="DbDataReader"/> into a writable <see cref="Stream"/> without reflection.</summary>
    public ValueTask ToStreamAsync(Stream stream, DbDataReader reader, bool leaveOpen = true, CancellationToken cancellationToken = default)
        => Htb.WriteFromDataReaderAsync(stream, reader, BuildOptions(), schema, leaveOpen, cancellationToken);

    /// <summary>Asynchronously streams rows from a <see cref="DbDataReader"/> directly to an HTB file without reflection.</summary>
    public ValueTask ToFileAsync(string path, DbDataReader reader, CancellationToken cancellationToken = default)
        => Htb.WriteFromDataReaderToFileAsync(path, reader, BuildOptions(), schema, cancellationToken);

    /// <summary>Asynchronously serializes rows from a <see cref="DbDataReader"/> into an in-memory HTB byte array without reflection.</summary>
    public ValueTask<byte[]> ToBytesAsync(DbDataReader reader, CancellationToken cancellationToken = default)
        => Htb.WriteFromDataReaderToBytesAsync(reader, BuildOptions(), schema, cancellationToken);
}
