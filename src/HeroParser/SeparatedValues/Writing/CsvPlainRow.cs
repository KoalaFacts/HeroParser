using System.ComponentModel;
using System.Runtime.CompilerServices;
using HeroParser.Internal;

namespace HeroParser.SeparatedValues.Writing;

/// <summary>
/// The place in a writer's buffer for one row whose fields need no protection, for source-generated writers. Not meant
/// to be used from other code: the numbers of fields and characters are not checked.
/// </summary>
/// <remarks>
/// Each method takes the position to write to and returns the position after the field and its delimiter. Text and
/// formatted values can return -1 instead: the row then has to be written in the general way. Nothing counts as
/// written before <see cref="CsvStreamWriter.EndPlainRow"/>.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly ref struct CsvPlainRow
{
    private readonly ref char buffer;
    private readonly CsvStreamWriter writer;
    private readonly int textLimit;
    private readonly char delimiter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPlainRow(CsvStreamWriter writer, ref char buffer, int start, int textLimit, char delimiter)
    {
        this.writer = writer;
        this.buffer = ref buffer;
        this.textLimit = textLimit;
        this.delimiter = delimiter;
        Start = start;
    }

    /// <summary>Gets the position of the first field.</summary>
    public int Start { get; }

    /// <summary>Writes an integer.</summary>
    /// <param name="position">The position to write to.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Write(int position, long value)
        => Delimit(position + PlainNumberText.Write(ref Unsafe.Add(ref buffer, position), value));

    /// <summary>Writes a decimal.</summary>
    /// <param name="position">The position to write to.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Write(int position, decimal value)
    {
        int length = PlainNumberText.Write(ref Unsafe.Add(ref buffer, position), value);
        return length != PlainNumberText.NOT_WRITTEN ? Delimit(position + length) : Write(position, value, null);
    }

    /// <summary>Writes a double.</summary>
    /// <param name="position">The position to write to.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Write(int position, double value)
    {
        int length = PlainNumberText.Write(ref Unsafe.Add(ref buffer, position), value);
        return length != PlainNumberText.NOT_WRITTEN ? Delimit(position + length) : Write(position, value, null);
    }

    /// <summary>Writes a boolean.</summary>
    /// <param name="position">The position to write to.</param>
    /// <param name="value">The value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Write(int position, bool value)
    {
        ref char field = ref Unsafe.Add(ref buffer, position);
        (value ? "True " : "False").CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref field, 5));
        return Delimit(position + (value ? 4 : 5));
    }

    /// <summary>Writes text, in quotes when it needs them.</summary>
    /// <param name="position">The position to write to.</param>
    /// <param name="value">The value. A missing one becomes the null text of the options.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Write(int position, string? value)
    {
        int length = writer.WritePlainText(ref Unsafe.Add(ref buffer, position), textLimit - position, value);
        return length >= 0 ? Delimit(position + length) : length;
    }

    /// <summary>Writes a value with its own formatter.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="position">The position to write to.</param>
    /// <param name="value">The value.</param>
    /// <param name="format">The format of the property, if it has one.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Write<T>(int position, T value, string? format)
        where T : ISpanFormattable
    {
        int length = writer.FormatPlainField(ref Unsafe.Add(ref buffer, position), textLimit - position, ref value, format);
        return length >= 0 ? Delimit(position + length) : length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Delimit(int position)
    {
        Unsafe.Add(ref buffer, position) = delimiter;
        return position + 1;
    }
}
