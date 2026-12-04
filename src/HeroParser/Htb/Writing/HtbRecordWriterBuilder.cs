using System.Diagnostics.CodeAnalysis;
using HeroParser.Htbs;
using HeroParser.Internal;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// Fluent builder for configuring and executing HTB writing operations.
/// </summary>
/// <typeparam name="T">The record type to serialize.</typeparam>
public sealed class HtbRecordWriterBuilder<T> where T : new()
{
    private int? maxRowCount;
    private long? maxOutputSize;
    private HtbSerializeErrorHandler? onError;
    private IProgress<HtbWriteProgress>? progress;
    private int progressIntervalRows = 1000;

    internal HtbRecordWriterBuilder() { }

    /// <summary>
    /// Sets the maximum number of rows allowed to be written.
    /// </summary>
    public HtbRecordWriterBuilder<T> WithMaxRows(int? maxRows)
    {
        maxRowCount = maxRows;
        return this;
    }

    /// <summary>
    /// Sets the maximum size of the output stream in bytes.
    /// </summary>
    public HtbRecordWriterBuilder<T> WithMaxOutputSize(long size)
    {
        maxOutputSize = size;
        return this;
    }

    /// <summary>
    /// Sets a per-record serialization error handler.
    /// </summary>
    public HtbRecordWriterBuilder<T> OnError(HtbSerializeErrorHandler handler)
    {
        onError = handler;
        return this;
    }

    /// <summary>
    /// Sets a progress reporter.
    /// </summary>
    public HtbRecordWriterBuilder<T> WithProgress(IProgress<HtbWriteProgress> progressReporter, int intervalRows = 1000)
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

    /// <summary>
    /// Serializes records synchronously into the specified stream.
    /// </summary>
    /// <param name="stream">Destination stream.</param>
    /// <param name="records">Records to serialize.</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves <paramref name="stream"/> open after writing.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public void ToStream(Stream stream, IEnumerable<T> records, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var options = BuildOptions();
        options.Validate();

        using var writer = new HtbRecordWriter<T>(stream, options, leaveOpen);
        writer.WriteRecords(records);
    }

    /// <summary>
    /// Serializes records synchronously to the specified file path.
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public void ToFile(string path, IEnumerable<T> records)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(records);

        using var stream = new CompressedFile(path).OpenWrite();
        ToStream(stream, records, leaveOpen: true);
    }

    /// <summary>
    /// Serializes records synchronously into an in-memory HTB byte array.
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public byte[] ToBytes(IEnumerable<T> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        using var ms = new MemoryStream();
        ToStream(ms, records, leaveOpen: true);
        return ms.ToArray();
    }

    /// <summary>
    /// Serializes records asynchronously into the specified stream with explicit stream ownership and cancellation support.
    /// </summary>
    /// <param name="stream">Destination stream.</param>
    /// <param name="records">Records to serialize.</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves <paramref name="stream"/> open after writing.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public async ValueTask ToStreamAsync(
        Stream stream,
        IEnumerable<T> records,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var options = BuildOptions();
        options.Validate();

        var writer = new HtbRecordWriter<T>(stream, options, leaveOpen);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteRecordsAsync(records, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serializes records asynchronously to the specified file path with cancellation support.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="records">Records to serialize.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public async ValueTask ToFileAsync(
        string path,
        IEnumerable<T> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();

        var stream = new CompressedFile(path).OpenWrite(bufferSize: 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            await ToStreamAsync(stream, records, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serializes records asynchronously into an in-memory HTB byte array.
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public async ValueTask<byte[]> ToBytesAsync(
        IEnumerable<T> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        using var ms = new MemoryStream();
        await ToStreamAsync(ms, records, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>
    /// Serializes an async enumerable sequence of records into the specified stream with explicit stream ownership and cancellation support.
    /// </summary>
    /// <param name="stream">Destination stream.</param>
    /// <param name="records">Async enumerable records to serialize.</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves <paramref name="stream"/> open after writing.</param>
    /// <param name="cancellationToken">Token used to cancel enumeration and async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public async ValueTask ToStreamAsync(
        Stream stream,
        IAsyncEnumerable<T> records,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var options = BuildOptions();
        options.Validate();

        var writer = new HtbRecordWriter<T>(stream, options, leaveOpen);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteRecordsAsync(records, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serializes an async enumerable sequence of records to the specified file path with cancellation support.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="records">Async enumerable records to serialize.</param>
    /// <param name="cancellationToken">Token used to cancel enumeration and async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public async ValueTask ToFileAsync(
        string path,
        IAsyncEnumerable<T> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();

        var stream = new CompressedFile(path).OpenWrite(bufferSize: 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            await ToStreamAsync(stream, records, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serializes an async enumerable sequence of records into an in-memory HTB byte array.
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public async ValueTask<byte[]> ToBytesAsync(
        IAsyncEnumerable<T> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        using var ms = new MemoryStream();
        await ToStreamAsync(ms, records, leaveOpen: true, cancellationToken).ConfigureAwait(false);
        return ms.ToArray();
    }
}
