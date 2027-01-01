using System.Reflection;
using System.Runtime.CompilerServices;
using HeroParser.JsonLines.Writing.Binders;

namespace HeroParser.JsonLines.Writing.Runtime;

/// <summary>Writes strings.</summary>
internal sealed class JsonlStringWriter : JsonlValueWriter<string?>
{
    /// <inheritdoc/>
    public override MethodInfo Method { get; } = typeof(JsonlStringWriter).GetMethod(nameof(TryWriteDirectly), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <inheritdoc/>
    public override bool TryWrite(string? value, ref JsonlLineWriter writer) => TryWriteDirectly(value, ref writer);

    /// <summary>Writes a string without an instance.</summary>
    internal static bool TryWriteDirectly(string? value, ref JsonlLineWriter writer)
    {
        writer.WriteString(value);
        return true;
    }
}

/// <summary>
/// Writes numbers, booleans, dates, GUIDs and enums that are stored as numbers. The type checks are constant for each
/// <typeparamref name="TValue"/>, so the compiled method only has the matching branch.
/// </summary>
internal sealed class JsonlScalarWriter<TValue> : JsonlValueWriter<TValue>
    where TValue : struct
{
    /// <inheritdoc/>
    public override MethodInfo Method { get; } = typeof(JsonlScalarWriter<TValue>).GetMethod(nameof(TryWriteDirectly), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <summary>Gets whether this class can write <typeparamref name="TValue"/>.</summary>
    public static bool IsSupported
        => Type.GetTypeCode(typeof(TValue)) is >= TypeCode.SByte and <= TypeCode.DateTime or TypeCode.Boolean
            || typeof(TValue) == typeof(Guid) || typeof(TValue) == typeof(DateTimeOffset)
            || typeof(TValue) == typeof(DateOnly) || typeof(TValue) == typeof(TimeOnly) || typeof(TValue) == typeof(TimeSpan);

    /// <inheritdoc/>
    public override bool TryWrite(TValue value, ref JsonlLineWriter writer) => TryWriteDirectly(value, ref writer);

    /// <summary>Writes a value without an instance.</summary>
    internal static bool TryWriteDirectly(TValue value, ref JsonlLineWriter writer)
    {
        if (typeof(TValue) == typeof(int))
            writer.WriteInteger(Unsafe.As<TValue, int>(ref value));
        else if (typeof(TValue) == typeof(long))
            writer.WriteInteger(Unsafe.As<TValue, long>(ref value));
        else if (typeof(TValue) == typeof(bool))
            writer.WriteBoolean(Unsafe.As<TValue, bool>(ref value));
        else if (typeof(TValue) == typeof(decimal))
            writer.WriteDecimal(Unsafe.As<TValue, decimal>(ref value));
        else if (typeof(TValue) == typeof(double))
            return writer.TryWriteDouble(Unsafe.As<TValue, double>(ref value));
        else if (typeof(TValue) == typeof(float))
            return writer.TryWriteSingle(Unsafe.As<TValue, float>(ref value));
        else if (typeof(TValue) == typeof(DateTime))
            writer.WriteDateTime(Unsafe.As<TValue, DateTime>(ref value));
        else if (typeof(TValue) == typeof(DateTimeOffset))
            writer.WriteDateTimeOffset(Unsafe.As<TValue, DateTimeOffset>(ref value));
        else if (typeof(TValue) == typeof(Guid))
            writer.WriteGuid(Unsafe.As<TValue, Guid>(ref value));
        else if (typeof(TValue) == typeof(DateOnly))
            writer.WriteDateOnly(Unsafe.As<TValue, DateOnly>(ref value));
        else if (typeof(TValue) == typeof(TimeOnly))
            writer.WriteTimeOnly(Unsafe.As<TValue, TimeOnly>(ref value));
        else if (typeof(TValue) == typeof(TimeSpan))
            writer.WriteTimeSpan(Unsafe.As<TValue, TimeSpan>(ref value));
        else
            WriteOtherInteger(value, ref writer);
        return true;
    }

    /// <summary>Writes the other integer types and enums. <see cref="IsSupported"/> rules out everything else.</summary>
    private static void WriteOtherInteger(TValue value, ref JsonlLineWriter writer)
    {
        TypeCode code = Type.GetTypeCode(typeof(TValue));
        if (code is TypeCode.Byte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64)
        {
            writer.WriteInteger(code switch
            {
                TypeCode.Byte => Unsafe.As<TValue, byte>(ref value),
                TypeCode.UInt16 => Unsafe.As<TValue, ushort>(ref value),
                TypeCode.UInt32 => Unsafe.As<TValue, uint>(ref value),
                _ => Unsafe.As<TValue, ulong>(ref value)
            });
            return;
        }
        writer.WriteInteger(code switch
        {
            TypeCode.SByte => Unsafe.As<TValue, sbyte>(ref value),
            TypeCode.Int16 => Unsafe.As<TValue, short>(ref value),
            TypeCode.Int32 => Unsafe.As<TValue, int>(ref value),
            _ => Unsafe.As<TValue, long>(ref value)
        });
    }
}

/// <summary>Writes nullable values of the types that <see cref="JsonlScalarWriter{TValue}"/> supports.</summary>
internal sealed class JsonlNullableScalarWriter<TValue> : JsonlValueWriter<TValue?>
    where TValue : struct
{
    /// <inheritdoc/>
    public override MethodInfo Method { get; } = typeof(JsonlNullableScalarWriter<TValue>).GetMethod(nameof(TryWriteDirectly), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <inheritdoc/>
    public override bool TryWrite(TValue? value, ref JsonlLineWriter writer) => TryWriteDirectly(value, ref writer);

    /// <summary>Writes a value without an instance.</summary>
    internal static bool TryWriteDirectly(TValue? value, ref JsonlLineWriter writer)
    {
        if (value.HasValue)
            return JsonlScalarWriter<TValue>.TryWriteDirectly(value.GetValueOrDefault(), ref writer);
        writer.WriteNull();
        return true;
    }
}
