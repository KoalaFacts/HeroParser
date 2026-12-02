using System.Globalization;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.Mapping;

/// <summary>
/// Delegate for setting a parsed value on a tabular record instance.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
/// <param name="instance">The record instance to modify.</param>
/// <param name="value">The parsed character span value.</param>
/// <param name="culture">The culture for parsing.</param>
public delegate void TabularPropertySetter<T>(ref T instance, ReadOnlySpan<char> value, CultureInfo culture);

/// <summary>
/// Describes a single property for tabular (CSV or Excel) record binding.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
public readonly struct TabularPropertyDescriptor<T>(
    string name,
    int columnIndex,
    TabularPropertySetter<T> setter,
    bool isNotNull = false,
    TabularPropertyValidation? validation = null)
{
    /// <summary>Gets the property/column name.</summary>
    public string Name { get; } = name;

    /// <summary>Gets the column index (for index-based binding) or -1 for header-based.</summary>
    public int ColumnIndex { get; } = columnIndex;

    /// <summary>Gets the setter delegate for this property.</summary>
    public TabularPropertySetter<T> Setter { get; } = setter;

    /// <summary>Gets whether this property must have a non-null value.</summary>
    public bool IsNotNull { get; } = isNotNull;

    /// <summary>Gets the validation rules for this property, or null if none configured.</summary>
    public TabularPropertyValidation? Validation { get; } = validation;

    /// <summary>
    /// Creates a new property descriptor for header-based binding.
    /// </summary>
    public TabularPropertyDescriptor(
        string name,
        TabularPropertySetter<T> setter,
        bool isNotNull = false)
        : this(name, -1, setter, isNotNull, validation: null)
    {
    }
}

/// <summary>
/// Describes a record type for tabular (CSV or Excel) binding with all its mapped properties.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
/// <param name="properties">The property descriptors.</param>
/// <param name="factory">Optional custom factory; defaults to parameterless constructor.</param>
public sealed class TabularRecordDescriptor<T>(TabularPropertyDescriptor<T>[] properties, Func<T>? factory = null) where T : new()
{
    /// <summary>Gets the property descriptors.</summary>
    public TabularPropertyDescriptor<T>[] Properties { get; } = properties;

    /// <summary>Gets whether header-based binding is used.</summary>
    public bool UsesHeaderBinding { get; } = properties.Length > 0 && properties[0].ColumnIndex < 0;

    /// <summary>Gets the factory function to create instances.</summary>
    public Func<T> Factory { get; } = factory ?? (() => new T());

    internal CsvRecordDescriptor<T> ToCsvRecordDescriptor()
    {
        var csvProperties = new CsvPropertyDescriptor<T>[Properties.Length];
        for (int i = 0; i < Properties.Length; i++)
        {
            var prop = Properties[i];
            TabularPropertySetter<T> setter = prop.Setter;
            csvProperties[i] = new CsvPropertyDescriptor<T>(
                prop.Name,
                prop.ColumnIndex,
                setter.Invoke,
                prop.IsNotNull,
                prop.Validation?.ToCsvPropertyValidation());
        }

        return new CsvRecordDescriptor<T>(csvProperties, Factory);
    }
}
