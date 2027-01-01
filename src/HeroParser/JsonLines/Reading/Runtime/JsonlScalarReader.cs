using System.Reflection;
using System.Runtime.CompilerServices;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines.Reading.Runtime;

/// <summary>Reads strings.</summary>
internal sealed class JsonlStringReader : JsonlValueReader<string>
{
    /// <inheritdoc/>
    public override MethodInfo Method { get; } = typeof(JsonlStringReader).GetMethod(nameof(TryReadDirectly), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out string? value) => cursor.TryReadString(out value);

    /// <summary>Reads a string without an instance.</summary>
    internal static bool TryReadDirectly(ref JsonlLineCursor cursor, out string? value) => cursor.TryReadString(out value);
}

/// <summary>
/// Reads numbers, booleans, dates, GUIDs and enums that are stored as numbers. The type checks are constant for each
/// <typeparamref name="TValue"/>, so the compiled method only has the matching branch.
/// </summary>
internal sealed class JsonlScalarReader<TValue> : JsonlValueReader<TValue>
    where TValue : struct
{
    /// <inheritdoc/>
    public override MethodInfo Method { get; } = typeof(JsonlScalarReader<TValue>).GetMethod(nameof(TryReadDirectly), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <summary>Gets whether this class can read <typeparamref name="TValue"/>.</summary>
    public static bool IsSupported
        => Type.GetTypeCode(typeof(TValue)) is >= TypeCode.SByte and <= TypeCode.DateTime or TypeCode.Boolean
            || typeof(TValue) == typeof(Guid) || typeof(TValue) == typeof(DateTimeOffset)
            || typeof(TValue) == typeof(DateOnly) || typeof(TValue) == typeof(TimeOnly) || typeof(TValue) == typeof(TimeSpan);

    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TValue value) => TryReadDirectly(ref cursor, out value);

    /// <summary>Reads a value without an instance.</summary>
    internal static bool TryReadDirectly(ref JsonlLineCursor cursor, out TValue value)
    {
        Unsafe.SkipInit(out value);
        if (typeof(TValue) == typeof(int) || (typeof(TValue).IsEnum && typeof(TValue).GetEnumUnderlyingType() == typeof(int)))
            return cursor.TryReadInteger(out Unsafe.As<TValue, int>(ref value));
        if (typeof(TValue) == typeof(long))
            return cursor.TryReadInteger(out Unsafe.As<TValue, long>(ref value));
        if (typeof(TValue) == typeof(bool))
            return cursor.TryReadBoolean(out Unsafe.As<TValue, bool>(ref value));
        if (typeof(TValue) == typeof(decimal))
            return cursor.TryReadDecimal(out Unsafe.As<TValue, decimal>(ref value));
        if (typeof(TValue) == typeof(double))
            return cursor.TryReadDouble(out Unsafe.As<TValue, double>(ref value));
        if (typeof(TValue) == typeof(float))
            return cursor.TryReadSingle(out Unsafe.As<TValue, float>(ref value));
        if (typeof(TValue) == typeof(DateTime))
            return cursor.TryReadDateTime(out Unsafe.As<TValue, DateTime>(ref value));
        if (typeof(TValue) == typeof(DateTimeOffset))
            return cursor.TryReadDateTimeOffset(out Unsafe.As<TValue, DateTimeOffset>(ref value));
        if (typeof(TValue) == typeof(Guid))
            return cursor.TryReadGuid(out Unsafe.As<TValue, Guid>(ref value));
        if (typeof(TValue) == typeof(DateOnly))
            return cursor.TryReadDateOnly(out Unsafe.As<TValue, DateOnly>(ref value));
        if (typeof(TValue) == typeof(TimeOnly))
            return cursor.TryReadTimeOnly(out Unsafe.As<TValue, TimeOnly>(ref value));
        if (typeof(TValue) == typeof(TimeSpan))
            return cursor.TryReadTimeSpan(out Unsafe.As<TValue, TimeSpan>(ref value));
        return TryReadOtherInteger(ref cursor, ref value);
    }

    private static bool TryReadOtherInteger(ref JsonlLineCursor cursor, ref TValue value) => Type.GetTypeCode(typeof(TValue)) switch
    {
        TypeCode.Int64 => cursor.TryReadInteger(out Unsafe.As<TValue, long>(ref value)),
        TypeCode.Int16 => cursor.TryReadInteger(out Unsafe.As<TValue, short>(ref value)),
        TypeCode.Byte => cursor.TryReadInteger(out Unsafe.As<TValue, byte>(ref value)),
        TypeCode.SByte => cursor.TryReadInteger(out Unsafe.As<TValue, sbyte>(ref value)),
        TypeCode.UInt16 => cursor.TryReadInteger(out Unsafe.As<TValue, ushort>(ref value)),
        TypeCode.UInt32 => cursor.TryReadInteger(out Unsafe.As<TValue, uint>(ref value)),
        TypeCode.UInt64 => cursor.TryReadInteger(out Unsafe.As<TValue, ulong>(ref value)),
        _ => false
    };
}

/// <summary>Reads nullable values of the types that <see cref="JsonlScalarReader{TValue}"/> supports.</summary>
internal sealed class JsonlNullableScalarReader<TValue> : JsonlValueReader<TValue?>
    where TValue : struct
{
    /// <inheritdoc/>
    public override MethodInfo Method { get; } = typeof(JsonlNullableScalarReader<TValue>).GetMethod(nameof(TryReadDirectly), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <inheritdoc/>
    public override bool TryRead(ref JsonlLineCursor cursor, out TValue? value) => TryReadDirectly(ref cursor, out value);

    /// <summary>Reads a value without an instance.</summary>
    internal static bool TryReadDirectly(ref JsonlLineCursor cursor, out TValue? value)
    {
        value = null;
        if (cursor.TryReadNull())
            return true;
        if (!JsonlScalarReader<TValue>.TryReadDirectly(ref cursor, out TValue result))
            return false;
        value = result;
        return true;
    }
}
