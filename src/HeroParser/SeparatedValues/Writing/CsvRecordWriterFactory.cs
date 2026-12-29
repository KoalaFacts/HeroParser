using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.Validation;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// Factory for creating record writers.
/// Resolves writers from generated code when available, falling back to runtime reflection.
/// </summary>
/// <remarks>
/// Thread-Safety: All operations are thread-safe. Each call to <see cref="GetWriter{T}"/>
/// creates a new writer instance with its own reusable buffers.
/// Property accessor metadata is cached for performance.
/// </remarks>
public static partial class CsvRecordWriterFactory
{
    private static readonly ConcurrentDictionary<Type, Func<CsvWriteOptions?, object>> generatedFactories = new();
    private static readonly ConcurrentDictionary<Type, object> directWriters = new();

    static CsvRecordWriterFactory()
    {
        RegisterGeneratedWriters(generatedFactories);
    }

    /// <summary>
    /// Registers a direct writer for a record type.
    /// </summary>
    public static void RegisterDirectWriter<T>(ICsvSourceWriter<T> directWriter)
    {
        ArgumentNullException.ThrowIfNull(directWriter);
        directWriters[typeof(T)] = directWriter;
    }

    /// <summary>
    /// Resolves a registered direct writer for a record type, if any.
    /// </summary>
    internal static ICsvSourceWriter<T>? GetDirectWriter<T>()
    {
        if (directWriters.TryGetValue(typeof(T), out var writerObj))
        {
            return (ICsvSourceWriter<T>)writerObj;
        }
        return null;
    }

    /// <summary>
    /// Creates a new record writer for the specified type and options.
    /// Prefers generated writers when available, falling back to reflection-based writers.
    /// </summary>
    /// <remarks>
    /// Under Native AOT or aggressive trimming, callers are expected to decorate <typeparamref name="T"/>
    /// with <c>[GenerateBinder]</c> so the registry fast-path is hit. The reflection fallback below exists
    /// for the non-AOT runtime case and will throw at construction time if trimming has removed the
    /// required members. The IL2026/IL3050 warnings are suppressed here to avoid noise at every call site
    /// of <see cref="Csv"/>.WriteToText / ToFile / ToStream — those facades work correctly for any type
    /// decorated with <c>[GenerateBinder]</c>.
    /// </remarks>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:Members attributed with RequiresUnreferencedCode may break when trimming",
        Justification = "Reflection fallback only runs when no [GenerateBinder] is registered for T. Users under AOT are expected to decorate T.")]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
        Justification = "Reflection fallback only runs when no [GenerateBinder] is registered for T. Users under AOT are expected to decorate T.")]
    public static CsvRecordWriter<T> GetWriter<T>(CsvWriteOptions? options = null)
    {
        options ??= CsvWriteOptions.Default;

        // Try generated writer first
        if (generatedFactories.TryGetValue(typeof(T), out var factory))
        {
            return ((CsvRecordWriter<T>)factory(options)).PreferGeneratedWriter();
        }

        // Fall back to reflection-based writer (property accessors are cached internally)
        return new CsvRecordWriter<T>(options);
    }

    /// <summary>
    /// Attempts to create a generated writer for the specified type.
    /// </summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="options">Writer options.</param>
    /// <param name="writer">The generated writer, if available.</param>
    /// <returns>True if a generated writer was found; otherwise, false.</returns>
    public static bool TryGetWriter<T>(CsvWriteOptions? options, out CsvRecordWriter<T>? writer)
    {
        if (generatedFactories.TryGetValue(typeof(T), out var factory))
        {
            options ??= CsvWriteOptions.Default;
            writer = ((CsvRecordWriter<T>)factory(options)).PreferGeneratedWriter();
            return true;
        }

        writer = null;
        return false;
    }

    /// <summary>
    /// Allows generated writers in referencing assemblies to register themselves at module load.
    /// </summary>
    /// <param name="type">The record type the writer handles.</param>
    /// <param name="factory">Factory for creating the writer with options.</param>
    public static void RegisterGeneratedWriter(Type type, Func<CsvWriteOptions?, object> factory)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(factory);

        generatedFactories[type] = factory;
    }

    /// <summary>
    /// Populated by the source generator; becomes a no-op when no generators run.
    /// </summary>
    /// <param name="factories">Cache to register writer factories into.</param>
    static partial void RegisterGeneratedWriters(ConcurrentDictionary<Type, Func<CsvWriteOptions?, object>> factories);
}
