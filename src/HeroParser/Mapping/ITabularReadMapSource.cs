namespace HeroParser.Mapping;

/// <summary>
/// Provides a <see cref="TabularRecordDescriptor{T}"/> for reading tabular data (CSV or Excel).
/// This interface decouples the descriptor factory from the <c>class</c> constraint on <see cref="TabularMap{T}"/>,
/// allowing reader builders to work with maps without requiring a <c>class</c> constraint on their type parameter.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
public interface ITabularReadMapSource<T> where T : new()
{
    /// <summary>
    /// Builds a read descriptor from the configured mappings.
    /// </summary>
    TabularRecordDescriptor<T> BuildReadDescriptor();
}
