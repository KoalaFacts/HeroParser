using System.Diagnostics.CodeAnalysis;
using HeroParser.Htbs;
using HeroParser.Htbs.Writing;
using HeroParser.Internal;

namespace HeroParser;

public static partial class Htb
{
    /// <summary>
    /// Serializes records synchronously into an in-memory HTB byte array using default or specified options.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="records">The records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <returns>The HTB binary content as a byte array.</returns>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static byte[] WriteToBytes<T>(IEnumerable<T> records, HtbWriteOptions? options = null) where T : new()
    {
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();

        using var output = new PooledOutputStream();
        using var writer = new HtbRecordWriter<T>(output, options, leaveOpen: true);
        writer.BufferRecords(records);
        return writer.ToArray();
    }

    /// <summary>
    /// Serializes records asynchronously into an in-memory HTB byte array.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="records">The records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    /// <returns>A ValueTask returning the HTB binary content as a byte array.</returns>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static async ValueTask<byte[]> WriteToBytesAsync<T>(
        IEnumerable<T> records,
        HtbWriteOptions? options = null,
        CancellationToken cancellationToken = default) where T : new()
    {
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();

        using var output = new PooledOutputStream();
        var writer = new HtbRecordWriter<T>(output, options, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            await writer.BufferRecordsAsync(records, cancellationToken).ConfigureAwait(false);
            return writer.ToArray();
        }
    }

    /// <summary>
    /// Serializes an async enumerable sequence of records into an in-memory HTB byte array.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="records">The async sequence of records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token used to cancel enumeration and async I/O.</param>
    /// <returns>A ValueTask returning the HTB binary content as a byte array.</returns>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static async ValueTask<byte[]> WriteToBytesAsync<T>(
        IAsyncEnumerable<T> records,
        HtbWriteOptions? options = null,
        CancellationToken cancellationToken = default) where T : new()
    {
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();

        using var output = new PooledOutputStream();
        var writer = new HtbRecordWriter<T>(output, options, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            await writer.BufferRecordsAsync(records, cancellationToken).ConfigureAwait(false);
            return writer.ToArray();
        }
    }

    /// <summary>
    /// Serializes records synchronously to the specified file path.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="path">Destination file path.</param>
    /// <param name="records">The records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static void WriteToFile<T>(string path, IEnumerable<T> records, HtbWriteOptions? options = null) where T : new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();

        using var stream = new CompressedFile(path).OpenWrite();
        using var writer = new HtbRecordWriter<T>(stream, options, leaveOpen: true);
        writer.WriteRecords(records);
    }

    /// <summary>
    /// Serializes records asynchronously to the specified file path.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="path">Destination file path.</param>
    /// <param name="records">The records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static async ValueTask WriteToFileAsync<T>(
        string path,
        IEnumerable<T> records,
        HtbWriteOptions? options = null,
        CancellationToken cancellationToken = default) where T : new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var stream = new CompressedFile(path).OpenWrite(bufferSize: 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var writer = new HtbRecordWriter<T>(stream, options, leaveOpen: true);
            await using (writer.ConfigureAwait(false))
            {
                await writer.WriteRecordsAsync(records, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Serializes an async enumerable sequence of records asynchronously to the specified file path.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="path">Destination file path.</param>
    /// <param name="records">The async sequence of records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token used to cancel enumeration and async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static async ValueTask WriteToFileAsync<T>(
        string path,
        IAsyncEnumerable<T> records,
        HtbWriteOptions? options = null,
        CancellationToken cancellationToken = default) where T : new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var stream = new CompressedFile(path).OpenWrite(bufferSize: 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var writer = new HtbRecordWriter<T>(stream, options, leaveOpen: true);
            await using (writer.ConfigureAwait(false))
            {
                await writer.WriteRecordsAsync(records, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Serializes records synchronously into the specified stream.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="stream">Destination stream.</param>
    /// <param name="records">The records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves <paramref name="stream"/> open after writing.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static void WriteToStream<T>(
        Stream stream,
        IEnumerable<T> records,
        HtbWriteOptions? options = null,
        bool leaveOpen = true) where T : new()
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();

        using var writer = new HtbRecordWriter<T>(stream, options, leaveOpen);
        writer.WriteRecords(records);
    }

    /// <summary>
    /// Serializes records asynchronously into the specified stream.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="stream">Destination stream.</param>
    /// <param name="records">The records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves <paramref name="stream"/> open after writing.</param>
    /// <param name="cancellationToken">Token used to cancel async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static async ValueTask WriteToStreamAsync<T>(
        Stream stream,
        IEnumerable<T> records,
        HtbWriteOptions? options = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default) where T : new()
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();

        var writer = new HtbRecordWriter<T>(stream, options, leaveOpen);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteRecordsAsync(records, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serializes an async enumerable sequence of records asynchronously into the specified stream.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="stream">Destination stream.</param>
    /// <param name="records">The async sequence of records to serialize.</param>
    /// <param name="options">Optional writer configuration; uses <see cref="HtbWriteOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/> (default), leaves <paramref name="stream"/> open after writing.</param>
    /// <param name="cancellationToken">Token used to cancel enumeration and async I/O.</param>
    [RequiresUnreferencedCode("Reflection-based HTB serialization is not Native AOT-safe.")]
    public static async ValueTask WriteToStreamAsync<T>(
        Stream stream,
        IAsyncEnumerable<T> records,
        HtbWriteOptions? options = null,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default) where T : new()
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        options ??= HtbWriteOptions.Default;
        options.Validate();

        var writer = new HtbRecordWriter<T>(stream, options, leaveOpen);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteRecordsAsync(records, cancellationToken).ConfigureAwait(false);
        }
    }
}
