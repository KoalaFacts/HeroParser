using System.Text.Json;
using HeroParser.Internal;
using HeroParser.Validation;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Fluent builder for configuring and executing JSONL reading operations with record deserialization.
/// </summary>
/// <typeparam name="T">The record type to deserialize.</typeparam>
public sealed partial class JsonlRecordReaderBuilder<T>
{
    private JsonSerializerOptions? serializerOptions;
    private int maxLineSizeBytes = 1 * 1024 * 1024;
    private int maxRowCount = 1_000_000;
    private bool skipEmptyLines = true;
    private int skipRows;
    private ValidationMode validationMode = ValidationMode.Strict;
    private JsonlDeserializeErrorHandler? onError;
    private IProgress<JsonlProgress>? progress;
    private int progressIntervalRows = 1000;

    internal JsonlRecordReaderBuilder() { }

    private JsonlReadOptions BuildOptions() => new()
    {
        SerializerOptions = serializerOptions,
        MaxLineSizeBytes = maxLineSizeBytes,
        MaxRowCount = maxRowCount,
        SkipEmptyLines = skipEmptyLines,
        SkipRows = skipRows,
        ValidationMode = validationMode,
        OnError = onError,
        Progress = progress,
        ProgressIntervalRows = progressIntervalRows
    };

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    private JsonlRecordReader<T> CreateFileReader(string path)
    {
        Stream stream = new CompressedFile(path).OpenRead();
        try
        {
            return CreateReader(stream, leaveOpen: false);
        }
        catch
        {
            // The reader owns the file only once it exists; close it if options validation fails.
            stream.Dispose();
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("JSONL deserialization without a JsonTypeInfo<T> uses reflection. Call WithTypeInfo for AOT/trimming support.")]
    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("JSONL deserialization without a JsonTypeInfo<T> uses runtime code generation.")]
    private JsonlRecordReader<T> CreateReader(Stream stream, bool leaveOpen)
        => new(stream, BuildOptions(), leaveOpen);
}
