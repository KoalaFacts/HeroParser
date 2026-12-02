using System.Diagnostics.CodeAnalysis;

namespace HeroParser.Mapping;

/// <summary>
/// Interface that bridges the constraint gap between writer builders and <see cref="TabularMap{T}"/> (<c>class, new()</c> constrained).
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
public interface ITabularWriteMapSource<T>
{
    /// <summary>
    /// Builds format-agnostic write column definitions from the map configuration.
    /// </summary>
    [RequiresUnreferencedCode("Fluent mapping uses reflection. Use [GenerateBinder] attribute for AOT/trimming support.")]
    [RequiresDynamicCode("Fluent mapping uses expression compilation. Use [GenerateBinder] attribute for AOT/trimming support.")]
    TabularWriteColumn<T>[] BuildWriteColumns();
}
