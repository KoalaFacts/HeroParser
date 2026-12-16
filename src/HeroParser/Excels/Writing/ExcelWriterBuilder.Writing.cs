using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using HeroParser.Excels.Core;
using HeroParser.Excels.Xlsx;
using HeroParser.Mapping;
using HeroParser.Validation;

namespace HeroParser.Excels.Writing;

public sealed partial class ExcelWriterBuilder<T> where T : new()
{
    /// <summary>
    /// Writes records to an Excel file at the specified path.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="records">The records to write.</param>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public void ToFile(string path, IEnumerable<T> records)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(records);

        using var fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        ToStream(fileStream, records, leaveOpen: false);
    }

    /// <summary>
    /// Writes records to a stream as an Excel (.xlsx) file.
    /// </summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream is not closed after writing.</param>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public void ToStream(Stream stream, IEnumerable<T> records, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var options = GetOptions();
        var recordWriter = GetRecordWriter(options);

        using var xlsxWriter = new XlsxWriter(stream, leaveOpen: leaveOpen, injectionProtection: options.InjectionProtection);
        using var sheetWriter = xlsxWriter.StartSheet(sheetName);
        recordWriter.WriteRecords(sheetWriter, records, options, sheetName, xlsxWriter, headerStyle, columnStyles, mergedCellRanges, autoMergeColumns);
    }

    /// <summary>
    /// Writes records to an in-memory Excel (.xlsx) file and returns the bytes.
    /// </summary>
    /// <param name="records">The records to write.</param>
    /// <returns>The .xlsx file content as a byte array.</returns>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public byte[] ToBytes(IEnumerable<T> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        using var ms = new MemoryStream();
        ToStream(ms, records, leaveOpen: true);
        return ms.ToArray();
    }

    /// <summary>
    /// Asynchronously writes records to an Excel file at the specified path.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A ValueTask that completes when writing is done.</returns>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public ValueTask ToFileAsync(string path, IEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(records);

        return new ValueTask(Task.Run(() => ToFile(path, records), cancellationToken));
    }

    /// <summary>
    /// Asynchronously writes records from an async sequence to an Excel file at the specified path.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="records">The async sequence of records to write.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A ValueTask that completes when writing is done.</returns>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public async ValueTask ToFileAsync(string path, IAsyncEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(records);

        var materialized = await MaterializeAsync(records, cancellationToken).ConfigureAwait(false);
        await Task.Run(() => ToFile(path, materialized), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes records to a stream as an Excel (.xlsx) file.
    /// </summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="records">The records to write.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream is not closed after writing.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A ValueTask that completes when writing is done.</returns>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public ValueTask ToStreamAsync(Stream stream, IEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        return new ValueTask(Task.Run(() => ToStream(stream, records, leaveOpen), cancellationToken));
    }

    /// <summary>
    /// Asynchronously writes records from an async sequence to a stream as an Excel (.xlsx) file.
    /// </summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="records">The async sequence of records to write.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, the stream is not closed after writing.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A ValueTask that completes when writing is done.</returns>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public async ValueTask ToStreamAsync(Stream stream, IAsyncEnumerable<T> records, bool leaveOpen = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        var materialized = await MaterializeAsync(records, cancellationToken).ConfigureAwait(false);
        await Task.Run(() => ToStream(stream, materialized, leaveOpen), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes records to an in-memory Excel (.xlsx) file and returns the bytes.
    /// </summary>
    /// <param name="records">The records to write.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A ValueTask that returns the .xlsx file content as a byte array.</returns>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public ValueTask<byte[]> ToBytesAsync(IEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        return new ValueTask<byte[]>(Task.Run(() => ToBytes(records), cancellationToken));
    }

    /// <summary>
    /// Asynchronously writes records from an async sequence to an in-memory Excel (.xlsx) file and returns the bytes.
    /// </summary>
    /// <param name="records">The async sequence of records to write.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A ValueTask that returns the .xlsx file content as a byte array.</returns>
    [RequiresUnreferencedCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT/trimming support.")]
    [RequiresDynamicCode("Falls back to reflection when no generated writer is registered. Use [GenerateBinder] for AOT support.")]
    public async ValueTask<byte[]> ToBytesAsync(IAsyncEnumerable<T> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        var materialized = await MaterializeAsync(records, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => ToBytes(materialized), cancellationToken).ConfigureAwait(false);
    }

}
