using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using HeroParser.SeparatedValues.Mapping;

namespace HeroParser.Mapping;

/// <summary>
/// Fluent mapping class that builds <see cref="TabularRecordDescriptor{T}"/> for reading
/// and <see cref="TabularWriteColumn{T}"/> definitions for writing across CSV and Excel.
/// Provides an alternative to attributes for configuring record mapping when you cannot
/// modify POCOs or prefer fluent configuration.
/// </summary>
/// <typeparam name="T">The record type to map (must have a parameterless constructor).</typeparam>
/// <remarks>
/// <para>
/// Unlike source-generated binders (using <see cref="GenerateBinderAttribute"/>),
/// <see cref="TabularMap{T}"/> uses expression compilation and reflection at configuration time.
/// This incurs one-time compilation cost during map creation, after which reading/writing executes directly.
/// </para>
/// <para>
/// Not AOT-compatible without source generation. For NativeAOT scenarios, prefer attribute-based mapping
/// with <see cref="GenerateBinderAttribute"/>.
/// </para>
/// </remarks>
[RequiresUnreferencedCode("TabularMap uses expression trees and reflection for property binding. Use [GenerateBinder] for AOT/trimming support.")]
[RequiresDynamicCode("TabularMap uses expression trees and reflection. Use [GenerateBinder] for AOT support.")]
public class TabularMap<T> : ITabularReadMapSource<T>, ITabularWriteMapSource<T> where T : class, new()
{
    private readonly List<MappedProperty> mappedProperties = [];

    /// <summary>
    /// Maps a property on <typeparamref name="T"/> to a tabular column with optional configuration.
    /// </summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="property">An expression selecting the property to map (e.g., <c>t =&gt; t.Name</c>).</param>
    /// <param name="configure">Optional column configuration action.</param>
    /// <returns>This map instance for method chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the property has already been mapped.</exception>
    public TabularMap<T> Map<TProperty>(Expression<Func<T, TProperty>> property, Action<TabularColumnBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(property);

        var propertyInfo = ExtractPropertyInfo(property);

        if (mappedProperties.Exists(m => m.PropertyInfo.Name == propertyInfo.Name))
            throw new InvalidOperationException($"Property '{propertyInfo.Name}' has already been mapped.");

        var builder = new TabularColumnBuilder();
        configure?.Invoke(builder);

        mappedProperties.Add(new MappedProperty(propertyInfo, typeof(TProperty), builder, CreateSetterForProperty<TProperty>(propertyInfo)));
        return this;
    }

    /// <summary>
    /// Builds a <see cref="TabularRecordDescriptor{T}"/> for reading tabular data using this mapping.
    /// </summary>
    /// <returns>A record descriptor configured with property setters, column bindings, and validation rules.</returns>
    public TabularRecordDescriptor<T> BuildReadDescriptor()
    {
        var descriptors = new TabularPropertyDescriptor<T>[mappedProperties.Count];

        for (int i = 0; i < mappedProperties.Count; i++)
        {
            var mapped = mappedProperties[i];
            var b = mapped.Builder;
            var name = b.HeaderName ?? mapped.PropertyInfo.Name;
            var columnIndex = b.ColumnIndex ?? -1;
            var validation = b.BuildValidation();

            descriptors[i] = new TabularPropertyDescriptor<T>(
                name,
                columnIndex,
                mapped.Setter,
                b.IsNotNull,
                validation);
        }

        return new TabularRecordDescriptor<T>(descriptors, static () => new T());
    }

    /// <summary>
    /// Builds an array of <see cref="TabularWriteColumn{T}"/> definitions for writing tabular data using this mapping.
    /// Column order follows <see cref="Map{TProperty}"/> call order.
    /// </summary>
    /// <returns>Write column definitions configured with header names, formats, and property getters.</returns>
    public TabularWriteColumn<T>[] BuildWriteColumns()
    {
        var columns = new TabularWriteColumn<T>[mappedProperties.Count];

        for (int i = 0; i < mappedProperties.Count; i++)
        {
            var mapped = mappedProperties[i];
            var b = mapped.Builder;
            var headerName = b.HeaderName ?? mapped.PropertyInfo.Name;
            var getter = CreateGetter(mapped.PropertyInfo);

            columns[i] = new TabularWriteColumn<T>(
                MemberName: mapped.PropertyInfo.Name,
                SourceType: mapped.PropertyType,
                HeaderName: headerName,
                ColumnIndex: b.ColumnIndex,
                Format: b.FormatString,
                Getter: getter);
        }

        return columns;
    }

    private static PropertyInfo ExtractPropertyInfo<TProperty>(Expression<Func<T, TProperty>> expression)
    {
        if (expression.Body is MemberExpression { Member: PropertyInfo propertyInfo })
            return propertyInfo;

        // Handle cases where the compiler inserts a Convert node (e.g., for value types)
        if (expression.Body is UnaryExpression { Operand: MemberExpression { Member: PropertyInfo innerProp } })
            return innerProp;

        throw new ArgumentException("Expression must select a property.", nameof(expression));
    }

    private static TabularPropertySetter<T> CreateSetterForProperty<TProperty>(PropertyInfo propertyInfo)
    {
        var instanceParam = Expression.Parameter(typeof(T), "instance");
        var valueParam = Expression.Parameter(typeof(TProperty), "value");
        var propertyAccess = Expression.Property(instanceParam, propertyInfo);
        var assign = Expression.Assign(propertyAccess, valueParam);
        var compiled = Expression.Lambda<Action<T, TProperty>>(assign, instanceParam, valueParam).Compile();

        var parse = new SpanParserFactory().GetParser<TProperty>();

        void Setter(ref T instance, ReadOnlySpan<char> value, CultureInfo culture)
        {
            var parsed = parse(value, culture);
            compiled(instance, parsed);
        }

        return Setter;
    }

    private static Func<T, object?> CreateGetter(PropertyInfo propertyInfo)
    {
        var instanceParam = Expression.Parameter(typeof(T), "instance");
        var propertyAccess = Expression.Property(instanceParam, propertyInfo);

        Expression body = propertyInfo.PropertyType.IsValueType
            ? Expression.Convert(propertyAccess, typeof(object))
            : Expression.TypeAs(propertyAccess, typeof(object));

        return Expression.Lambda<Func<T, object?>>(body, instanceParam).Compile();
    }

    private sealed class MappedProperty(PropertyInfo propertyInfo, Type propertyType, TabularColumnBuilder builder, TabularPropertySetter<T> setter)
    {
        public PropertyInfo PropertyInfo { get; } = propertyInfo;
        public Type PropertyType { get; } = propertyType;
        public TabularColumnBuilder Builder { get; } = builder;
        public TabularPropertySetter<T> Setter { get; } = setter;
    }
}
