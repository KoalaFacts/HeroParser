using HeroParser.Validation;

namespace HeroParser.FixedWidths.Writing;

/// <summary>The range that the number in the field at <paramref name="Start"/> must lie in.</summary>
internal readonly record struct FixedWidthFieldRange(int Start, NumericRangeCheck Range)
{
    /// <summary>
    /// Whether generated writers pass values of the type to <see cref="FixedWidthStreamWriter"/> as they are.
    /// They format other numbers themselves, so the writer never sees the value.
    /// </summary>
    internal static bool Supports(Type type)
        => type == typeof(int) || type == typeof(long) || type == typeof(double) || type == typeof(decimal);
}
