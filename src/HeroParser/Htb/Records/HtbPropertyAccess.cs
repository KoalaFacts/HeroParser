using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HeroParser.Htbs.Reading;
using HeroParser.Htbs.Writing;

namespace HeroParser.Htbs.Records;

/// <summary>
/// Reads and writes one property of a record type without a generated binder. Compiled once per property.
/// </summary>
internal sealed class HtbPropertyAccess<T> where T : new()
{
    private static readonly ConcurrentDictionary<PropertyInfo, HtbPropertyAccess<T>> cache = new();

    private readonly PropertyInfo property;
    private readonly bool canBeNull;
    private readonly Func<T, bool>? isNullableEmpty;
    private readonly Type? typedValueType;
    private Action<T, HtbRecordReader<T>>? typedRead;
    private Action<T, HtbStreamWriter>? typedWrite;
    private Func<object, object?>? getter;
    private Action<object, object?>? setter;
    private Regex? pattern;

    [RequiresUnreferencedCode("Dynamic record binding requires reflection and is not safe for Native AOT.")]
    private HtbPropertyAccess(PropertyInfo property)
    {
        this.property = property;
        Validation = property.GetCustomAttribute<ValidateAttribute>();

        var underlying = Nullable.GetUnderlyingType(property.PropertyType);
        canBeNull = underlying != null || !property.PropertyType.IsValueType;

        // A struct record is passed by value, so it keeps the boxed route it always had.
        if (typeof(T).IsValueType || !RuntimeFeature.IsDynamicCodeSupported)
            return;

        typedValueType = underlying ?? property.PropertyType;
        if (underlying != null)
            isNullableEmpty = TryCompile(CompileIsNullableEmpty);
    }

    public ValidateAttribute? Validation { get; }

    [RequiresUnreferencedCode("Dynamic record binding requires reflection and is not safe for Native AOT.")]
    public static HtbPropertyAccess<T> For(PropertyInfo property)
        => cache.GetOrAdd(property, static key => new HtbPropertyAccess<T>(key));

    public object? GetValue(object instance)
    {
        getter ??= TryCompile(CompileGetter) ?? property.GetValue;
        return getter(instance);
    }

    public void SetValue(object instance, object? value)
    {
        setter ??= TryCompile(CompileSetter) ?? property.SetValue;
        setter(instance, value);
    }

    /// <summary>Checks for null without boxing the value of a compiled property.</summary>
    public bool IsNull(T instance)
    {
        if (!canBeNull)
            return false;
        return isNullableEmpty != null ? isNullableEmpty(instance) : GetValue(instance!) == null;
    }

    /// <summary>
    /// Gets a delegate that moves a value from the reader to the property without boxing, or
    /// <see langword="null"/> when the property does not hold exactly the column's type.
    /// </summary>
    public Action<T, HtbRecordReader<T>>? GetTypedRead(HtbDataType dataType)
    {
        if (typedRead != null || typedValueType == null)
            return typedRead;

        var method = typeof(HtbStreamReader).GetMethod($"Read{dataType}", Type.EmptyTypes);
        return method?.ReturnType == typedValueType
            ? typedRead = TryCompile(() => CompileTypedRead(method))
            : null;
    }

    /// <summary>The counterpart of <see cref="GetTypedRead"/> for a value that is not null.</summary>
    public Action<T, HtbStreamWriter>? GetTypedWrite(HtbDataType dataType)
    {
        if (typedWrite != null || typedValueType == null)
            return typedWrite;

        var method = typeof(HtbStreamWriter).GetMethod($"Write{dataType}", [typedValueType]);
        return method?.GetParameters()[0].ParameterType == typedValueType
            ? typedWrite = TryCompile(() => CompileTypedWrite(method))
            : null;
    }

    public Regex GetPattern(ValidateAttribute validation)
        => pattern ??= validation.PatternTimeoutMs > 0
            ? new Regex(validation.Pattern!, RegexOptions.None, TimeSpan.FromMilliseconds(validation.PatternTimeoutMs))
            : new Regex(validation.Pattern!);

    private static TDelegate? TryCompile<TDelegate>(Func<TDelegate> compile) where TDelegate : Delegate
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return null;

        try
        {
            return compile();
        }
        catch
        {
            return null; // The caller falls back to pure reflection.
        }
    }

    private Func<T, bool> CompileIsNullableEmpty()
    {
        var instance = Expression.Parameter(typeof(T), "instance");
        var hasValue = Expression.Property(Expression.Property(instance, property), nameof(Nullable<>.HasValue));
        return Expression.Lambda<Func<T, bool>>(Expression.Not(hasValue), instance).Compile();
    }

    private Action<T, HtbRecordReader<T>> CompileTypedRead(MethodInfo readMethod)
    {
        var instance = Expression.Parameter(typeof(T), "instance");
        var reader = Expression.Parameter(typeof(HtbRecordReader<T>), "reader");
        var value = Expression.Convert(Expression.Call(reader, readMethod), property.PropertyType);
        var assign = Expression.Assign(Expression.Property(instance, property), value);
        return Expression.Lambda<Action<T, HtbRecordReader<T>>>(assign, instance, reader).Compile();
    }

    private Action<T, HtbStreamWriter> CompileTypedWrite(MethodInfo writeMethod)
    {
        var instance = Expression.Parameter(typeof(T), "instance");
        var writer = Expression.Parameter(typeof(HtbStreamWriter), "writer");
        var value = Expression.Convert(Expression.Property(instance, property), typedValueType!);
        return Expression.Lambda<Action<T, HtbStreamWriter>>(Expression.Call(writer, writeMethod, value), instance, writer).Compile();
    }

    private Func<object, object?> CompileGetter()
    {
        var instance = Expression.Parameter(typeof(object), "instance");
        var value = Expression.Property(Expression.Convert(instance, typeof(T)), property);
        return Expression.Lambda<Func<object, object?>>(Expression.Convert(value, typeof(object)), instance).Compile();
    }

    private Action<object, object?> CompileSetter()
    {
        var instance = Expression.Parameter(typeof(object), "instance");
        var value = Expression.Parameter(typeof(object), "value");

        // Converting a boxed struct copies it; unboxing refers to the struct in the box.
        var record = typeof(T).IsValueType ? Expression.Unbox(instance, typeof(T)) : Expression.Convert(instance, typeof(T));
        var target = Expression.Property(record, property);
        var assign = Expression.Assign(target, Expression.Convert(value, property.PropertyType));
        return Expression.Lambda<Action<object, object?>>(assign, instance, value).Compile();
    }
}
