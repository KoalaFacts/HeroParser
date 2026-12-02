using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using HeroParser.Mapping;

namespace HeroParser.SeparatedValues.Mapping;

/// <summary>
/// Fluent CSV mapping class inheriting format-agnostic <see cref="TabularMap{T}"/>.
/// </summary>
/// <typeparam name="T">The record type to map (must have a parameterless constructor).</typeparam>
[RequiresUnreferencedCode("CsvMap uses expression trees and reflection for property binding. Use [GenerateBinder] for AOT/trimming support.")]
[RequiresDynamicCode("CsvMap uses expression trees and reflection. Use [GenerateBinder] for AOT support.")]
public class CsvMap<T> : TabularMap<T> where T : class, new()
{
    /// <summary>
    /// Maps a property on <typeparamref name="T"/> to a CSV column with optional configuration.
    /// </summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="property">An expression selecting the property to map (e.g., <c>t =&gt; t.Name</c>).</param>
    /// <param name="configure">Optional column configuration action.</param>
    /// <returns>This map instance for method chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the property has already been mapped.</exception>
    public new CsvMap<T> Map<TProperty>(Expression<Func<T, TProperty>> property, Action<TabularColumnBuilder>? configure = null)
    {
        base.Map(property, configure);
        return this;
    }
}
