using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Records;
using HeroParser.FixedWidths.Streaming;
using HeroParser.Internal;
using HeroParser.Validation;
using CustomConverterDictionary = System.Collections.Generic.IReadOnlyDictionary<System.Type, HeroParser.FixedWidths.Records.InternalFixedWidthConverter>;

namespace HeroParser.FixedWidths.Records.Binding;

internal sealed partial class FixedWidthRecordBinder<T> : IFixedWidthSourceBinder<T> where T : new()
{
    /// <summary>
    /// Binds records from an async streaming fixed-width reader incrementally.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:Members attributed with RequiresUnreferencedCode may break when trimming",
        Justification = "Generated records preserve public property metadata for error-handler and custom-converter reflection fallback. Setters use PropertyInfo.SetValue, not runtime code generation. Ungenerated records require preserved reflection metadata.")]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
        Justification = "Generated records preserve public property metadata for error-handler and custom-converter reflection fallback. Setters use PropertyInfo.SetValue, not runtime code generation. Ungenerated records require preserved reflection metadata.")]
    internal static async IAsyncEnumerable<T> BindAsync(
        FixedWidthAsyncStreamReader reader,
        CultureInfo? culture,
        FixedWidthDeserializeErrorHandler? errorHandler,
        IReadOnlyList<string>? nullValues = null,
        CustomConverterDictionary? customConverters = null,
        IProgress<FixedWidthProgress>? progress = null,
        int progressIntervalRows = 1000,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var binder =
            errorHandler is null && customConverters is null &&
            FixedWidthRecordBinderFactory.TryCreateGeneratedBinder<T>(culture, nullValues, out var generatedBinder)
                ? generatedBinder!
                : errorHandler is null && customConverters is null &&
                  FixedWidthRecordBinderFactory.TryCreateDescriptorBinder<T>(culture, nullValues, out var descriptorBinder)
                    ? descriptorBinder!
                    : Create(culture, errorHandler, nullValues, customConverters);

        await foreach (var record in BindAsync(
            reader,
            binder,
            progress,
            progressIntervalRows,
            cancellationToken).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    /// <summary>
    /// Binds records from an async streaming fixed-width reader incrementally using the provided binder.
    /// </summary>
    internal static async IAsyncEnumerable<T> BindAsync(
        FixedWidthAsyncStreamReader reader,
        IFixedWidthSourceBinder<T> binder,
        IProgress<FixedWidthProgress>? progress = null,
        int progressIntervalRows = 1000,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(binder);

        int recordsProcessed = 0;

        while (await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool bound = binder.TryBind(reader.Current, out var record, errors: null);
            recordsProcessed++;

            if (progress is not null && recordsProcessed % progressIntervalRows == 0)
            {
                progress.Report(new FixedWidthProgress
                {
                    RecordsProcessed = recordsProcessed
                });
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (bound)
            {
                yield return record;
            }
        }

        progress?.Report(new FixedWidthProgress
        {
            RecordsProcessed = recordsProcessed
        });
    }

    internal static Encoding ResolveEffectivePipeEncoding(Encoding encoding, bool utf8BomDetected, bool configuredHasUtf8Preamble)
    {
        if (!utf8BomDetected || configuredHasUtf8Preamble)
        {
            return encoding;
        }

        return Encoding.UTF8;
    }

    /// <summary>
    /// Binds records from pipe-backed fixed-width rows asynchronously.
    /// </summary>
    internal static async IAsyncEnumerable<T> BindAsync(
        FixedWidthPipeSequenceReader reader,
        FixedWidthReadOptions options,
        Encoding encoding,
        CultureInfo? culture,
        FixedWidthDeserializeErrorHandler? errorHandler,
        IReadOnlyList<string>? nullValues = null,
        CustomConverterDictionary? customConverters = null,
        IProgress<FixedWidthProgress>? progress = null,
        int progressIntervalRows = 1000,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (errorHandler is null &&
            customConverters is null &&
            Utf8SpanParser.IsUtf8Encoding(encoding) &&
            FixedWidthRecordBinderFactory.TryCreateGeneratedByteBinder<T>(culture, nullValues, out var generatedByteBinder))
        {
            FixedWidthDescriptorBinder<T>? fallbackDescriptorBinder = null;
            if (!Utf8SpanParser.SupportsDirectUtf8Bytes(encoding))
            {
                fallbackDescriptorBinder =
                    FixedWidthRecordBinderFactory.TryCreateDescriptorBinder<T>(culture, nullValues, out var descriptorCharBinder)
                        ? descriptorCharBinder as FixedWidthDescriptorBinder<T>
                        : null;
            }

            await foreach (var record in BindAsync(
                reader,
                generatedByteBinder!,
                fallbackDescriptorBinder,
                encoding,
                progress,
                progressIntervalRows,
                cancellationToken).ConfigureAwait(false))
            {
                yield return record;
            }

            yield break;
        }

        var binder =
            errorHandler is null && customConverters is null &&
            FixedWidthRecordBinderFactory.TryCreateGeneratedBinder<T>(culture, nullValues, out var generatedBinder)
                ? generatedBinder!
                : errorHandler is null && customConverters is null &&
                  FixedWidthRecordBinderFactory.TryCreateDescriptorBinder<T>(culture, nullValues, out var descriptorBinder)
                    ? descriptorBinder!
                    : Create(culture, errorHandler, nullValues, customConverters);

        await foreach (var record in BindAsync(
            reader,
            binder,
            options,
            encoding,
            progress,
            progressIntervalRows,
            cancellationToken).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    /// <summary>
    /// Binds records from borrowed pipe-backed fixed-width rows asynchronously using the provided binder.
    /// </summary>
    internal static async IAsyncEnumerable<T> BindAsync(
        FixedWidthPipeSequenceReader reader,
        IFixedWidthByteSourceBinder<T> binder,
        FixedWidthDescriptorBinder<T>? fallbackDescriptorBinder,
        Encoding encoding,
        IProgress<FixedWidthProgress>? progress = null,
        int progressIntervalRows = 1000,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(encoding);

        int recordsProcessed = 0;
        Encoding? effectiveEncoding = null;
        bool validateUtf8Fallback = false;
        byte[]? contiguousRowBuffer = null;

        try
        {
            while (await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = reader.Current;

                if (effectiveEncoding is null)
                {
                    effectiveEncoding = ResolveEffectivePipeEncoding(encoding, reader.Utf8BomDetected, reader.ConfiguredHasUtf8Preamble);
                    validateUtf8Fallback = !Utf8SpanParser.SupportsDirectUtf8Bytes(effectiveEncoding);
                }

                bool bound;
                T record;
                ReadOnlySpan<byte> rawSpan;
                FixedWidthByteSpanRow contiguousRow;
                if (row.TryGetContiguousRow(out var fastContiguousRow))
                {
                    contiguousRow = fastContiguousRow;
                    rawSpan = fastContiguousRow.RawRecord;
                }
                else
                {
                    int rowLength = row.Length;
                    if (contiguousRowBuffer is null || contiguousRowBuffer.Length < rowLength)
                    {
                        if (contiguousRowBuffer is { } oldContiguous)
                        {
                            contiguousRowBuffer = null;
                            ArrayPool<byte>.Shared.Return(oldContiguous);
                        }

                        contiguousRowBuffer = ArrayPool<byte>.Shared.Rent(rowLength);
                    }

                    row.CopyTo(contiguousRowBuffer);
                    rawSpan = contiguousRowBuffer.AsSpan(0, rowLength);
                    contiguousRow = row.CreateContiguousRow(rawSpan);
                }

                if (validateUtf8Fallback)
                {
                    if (!Utf8.IsValid(rawSpan))
                    {
                        _ = effectiveEncoding.GetCharCount(rawSpan);
                    }

                    bound = fallbackDescriptorBinder is not null && !fallbackDescriptorBinder.AreAllFieldsValidUtf8(contiguousRow)
                        ? fallbackDescriptorBinder.TryBindWithEncoding(contiguousRow, effectiveEncoding, out record, errors: null)
                        : binder.TryBind(contiguousRow, out record, errors: null);
                }
                else
                {
                    bound = binder.TryBind(contiguousRow, out record, errors: null);
                }

                recordsProcessed++;

                if (progress is not null && recordsProcessed % progressIntervalRows == 0)
                {
                    progress.Report(new FixedWidthProgress
                    {
                        RecordsProcessed = recordsProcessed
                    });
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (bound)
                {
                    yield return record;
                }
            }
        }
        finally
        {
            if (contiguousRowBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(contiguousRowBuffer);
            }
        }

        progress?.Report(new FixedWidthProgress
        {
            RecordsProcessed = recordsProcessed
        });
    }

    /// <summary>
    /// Binds records from borrowed pipe-backed fixed-width rows asynchronously using the provided binder.
    /// </summary>
    internal static async IAsyncEnumerable<T> BindAsync(
        FixedWidthPipeSequenceReader reader,
        IFixedWidthSourceBinder<T> binder,
        FixedWidthReadOptions options,
        Encoding encoding,
        IProgress<FixedWidthProgress>? progress = null,
        int progressIntervalRows = 1000,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(encoding);

        if (Utf8SpanParser.IsUtf8Encoding(encoding) && binder is IFixedWidthByteSourceBinder<T> byteBinder)
        {
            await foreach (var record in BindAsync(
                reader,
                byteBinder,
                fallbackDescriptorBinder: binder as FixedWidthDescriptorBinder<T>,
                encoding,
                progress,
                progressIntervalRows,
                cancellationToken).ConfigureAwait(false))
            {
                yield return record;
            }

            yield break;
        }

        int recordsProcessed = 0;
        Encoding? effectiveEncoding = null;
        byte[]? contiguousRowBuffer = null;
        char[]? decodedBuffer = null;

        try
        {
            while (await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = reader.Current;

                ReadOnlySpan<byte> rawRecord;
                if (row.TryGetContiguousRow(out var contiguousRow))
                {
                    rawRecord = contiguousRow.RawRecord;
                }
                else
                {
                    int rowLength = row.Length;
                    if (contiguousRowBuffer is null || contiguousRowBuffer.Length < rowLength)
                    {
                        if (contiguousRowBuffer is { } oldContiguous)
                        {
                            contiguousRowBuffer = null;
                            ArrayPool<byte>.Shared.Return(oldContiguous);
                        }

                        contiguousRowBuffer = ArrayPool<byte>.Shared.Rent(rowLength);
                    }

                    row.CopyTo(contiguousRowBuffer);
                    rawRecord = contiguousRowBuffer.AsSpan(0, rowLength);
                }

                effectiveEncoding ??= ResolveEffectivePipeEncoding(encoding, reader.Utf8BomDetected, reader.ConfiguredHasUtf8Preamble);
                int charCount = effectiveEncoding.GetCharCount(rawRecord);
                if (decodedBuffer is null || decodedBuffer.Length < charCount)
                {
                    if (decodedBuffer is { } oldDecoded)
                    {
                        decodedBuffer = null;
                        ArrayPool<char>.Shared.Return(oldDecoded);
                    }

                    decodedBuffer = ArrayPool<char>.Shared.Rent(charCount);
                }

                int charsWritten = effectiveEncoding.GetChars(rawRecord, decodedBuffer);
                var decodedRow = new FixedWidthCharSpanRow(
                    decodedBuffer.AsSpan(0, charsWritten),
                    row.RecordNumber,
                    row.SourceLineNumber,
                    options);

                bool bound = binder.TryBind(decodedRow, out var record, errors: null);
                recordsProcessed++;

                if (progress is not null && recordsProcessed % progressIntervalRows == 0)
                {
                    progress.Report(new FixedWidthProgress
                    {
                        RecordsProcessed = recordsProcessed
                    });
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (bound)
                {
                    yield return record;
                }
            }
        }
        finally
        {
            if (contiguousRowBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(contiguousRowBuffer);
            }

            if (decodedBuffer is not null)
            {
                ArrayPool<char>.Shared.Return(decodedBuffer);
            }
        }

        progress?.Report(new FixedWidthProgress
        {
            RecordsProcessed = recordsProcessed
        });
    }

}
