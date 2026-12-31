using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace HeroParser.FixedWidths.Writing;

/// <summary>
/// Factory for creating cached FixedWidthRecordWriter instances.
/// </summary>
public static partial class FixedWidthRecordWriterFactory
{
    private static readonly ConcurrentDictionary<Type, Func<FixedWidthWriteOptions, object>> generatedFactories = new();
    private static readonly ConcurrentDictionary<(Type, FixedWidthWriteOptions), object> reflectionCache = new();

    static FixedWidthRecordWriterFactory()
    {
        RegisterGeneratedWriters(generatedFactories);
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
    /// of <see cref="FixedWidth"/>.WriteToText / ToFile / ToStream — those facades work correctly for any
    /// type decorated with <c>[GenerateBinder]</c>.
    /// </remarks>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:Members attributed with RequiresUnreferencedCode may break when trimming",
        Justification = "Reflection fallback only runs when no [GenerateBinder] is registered for T. Users under AOT are expected to decorate T.")]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
        Justification = "Reflection fallback only runs when no [GenerateBinder] is registered for T. Users under AOT are expected to decorate T.")]
    public static FixedWidthRecordWriter<T> GetWriter<T>(FixedWidthWriteOptions options)
    {
        // Try generated writer first (not cached - each call creates new instance with options)
        if (generatedFactories.TryGetValue(typeof(T), out var factory))
        {
            return ((FixedWidthRecordWriter<T>)factory(options)).PreferGeneratedWriter();
        }

        // Fall back to reflection-based writer (cached)
        var key = (typeof(T), options);
        return (FixedWidthRecordWriter<T>)reflectionCache.GetOrAdd(key, _ => new FixedWidthRecordWriter<T>(options));
    }

    private static readonly ConcurrentDictionary<Type, object> directWriters = new();

    /// <summary>
    /// Registers a strongly-typed direct source writer.
    /// </summary>
    public static void RegisterDirectWriter<T>(IFixedWidthSourceWriter<T> directWriter) where T : new()
    {
        ArgumentNullException.ThrowIfNull(directWriter);
        directWriters[typeof(T)] = directWriter;
    }

    /// <summary>
    /// Tries to get a registered direct source writer.
    /// </summary>
    public static bool TryGetDirectWriter<T>([NotNullWhen(true)] out IFixedWidthSourceWriter<T>? directWriter)
    {
        if (directWriters.TryGetValue(typeof(T), out var obj))
        {
            directWriter = (IFixedWidthSourceWriter<T>)obj;
            return true;
        }

        directWriter = null;
        return false;
    }

    /// <summary>
    /// Allows generated writers in referencing assemblies to register themselves at module load.
    /// </summary>
    /// <param name="type">The record type the writer handles.</param>
    /// <param name="factory">Factory for creating the writer with options.</param>
    public static void RegisterGeneratedWriter(Type type, Func<FixedWidthWriteOptions, object> factory)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(factory);

        generatedFactories[type] = factory;
    }

    /// <summary>
    /// Populated by the source generator; becomes a no-op when no generators run.
    /// </summary>
    /// <param name="factories">Cache to register writer factories into.</param>
    static partial void RegisterGeneratedWriters(ConcurrentDictionary<Type, Func<FixedWidthWriteOptions, object>> factories);
}
