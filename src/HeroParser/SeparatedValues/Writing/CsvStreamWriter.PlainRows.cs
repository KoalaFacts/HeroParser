using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HeroParser.Internal;

namespace HeroParser.SeparatedValues.Writing;

public sealed partial class CsvStreamWriter
{
    // The most characters of a field that isn't text, with its delimiter. Longer ones take the general way.
    private const int PLAIN_FIELD_RESERVE = PlainNumberText.MAX_LENGTH + 1;

    // True when plain rows give the same output as the general way under the options.
    private readonly bool writesPlainRows;

    /// <summary>Gets the number of rows that ended with <see cref="EndPlainRow"/>.</summary>
    internal long PlainRowsWritten { get; private set; }

    /// <summary>
    /// Reserves room for a row of a source-generated writer. Returns <see langword="false"/> when the options or the
    /// state of this writer need the general way.
    /// </summary>
    /// <param name="fieldCount">The number of fields of the row.</param>
    /// <param name="row">The place for the row.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryBeginPlainRow(int fieldCount, out CsvPlainRow row)
    {
        // Checked here for every field at once: each may take its reserve after the text before it.
        int textLimit = buffer.Length - (fieldCount * PLAIN_FIELD_RESERVE) - newLine.Length;
        if (!writesPlainRows || !isFirstFieldInRow || bufferPosition > textLimit)
        {
            row = default;
            return false;
        }

        row = new CsvPlainRow(this, ref MemoryMarshal.GetArrayDataReference(buffer), bufferPosition, textLimit, delimiter);
        return true;
    }

    /// <summary>Ends a row that <see cref="TryBeginPlainRow"/> started.</summary>
    /// <param name="position">The position after the last field.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EndPlainRow(int position)
    {
        // The line ending replaces the delimiter after the last field.
        ref char end = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), position - 1);
        string line = newLine;
        end = line[0];
        if (line.Length == 2)
            Unsafe.Add(ref end, 1) = line[1];
        else if (line.Length > 2)
            line.CopyTo(MemoryMarshal.CreateSpan(ref end, line.Length));

        bufferPosition = position - 1 + line.Length;
        PlainRowsWritten++;
    }

    /// <summary>
    /// Flushes a buffer without room for another plain row. Not a part of <see cref="EndPlainRow"/>, because failures of
    /// the output must not look like failures of a record.
    /// </summary>
    internal void FlushAfterPlainRows(int fieldCount)
    {
        if (!borrowsBuffer && buffer.Length - bufferPosition < Math.Max(ROW_RESERVE, (fieldCount * PLAIN_FIELD_RESERVE) + newLine.Length))
            FlushBuffer();
    }

    /// <summary>Writes text and returns its length in the output, or -1 when it needs the general way.</summary>
    /// <remarks>Everything unusual is a call at the end, so that the usual path saves no registers.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int WritePlainText(ref char destination, int available, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return WriteEmptyText(ref destination, available, value);

        if (value.Length > available)
            return -1;

        // Letters and digits at the start are dangerous only when the options say so.
        char first = value[0];
        if (first <= lastCheckedCharacter && !char.IsAsciiDigit(first))
            return WriteCheckedText(ref destination, available, value);

        return quoting.TryCopyPlain(value, ref destination) ? value.Length : WriteQuotedText(ref destination, available, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int WriteEmptyText(ref char destination, int available, string? value)
    {
        string text = value ?? nullValue;
        return text.Length == 0 ? 0 : text.Length > available ? -1 : WriteCheckedText(ref destination, available, text);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int WriteCheckedText(ref char destination, int available, string text)
    {
        if (injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(text))
            return -1;

        return quoting.TryCopyPlain(text, ref destination) ? text.Length : WriteQuotedText(ref destination, available, text);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int WriteQuotedText(ref char destination, int available, string value)
    {
        // Every character can be a quote that is doubled.
        ReadOnlySpan<char> text = value;
        int longest = (2 * text.Length) + 2;
        if (longest > available)
            return -1;

        var remaining = MemoryMarshal.CreateSpan(ref destination, longest);
        remaining[0] = quote;
        remaining = remaining[1..];
        while (true)
        {
            int next = text.IndexOf(quote);
            int length = next < 0 ? text.Length : next + 1;
            text[..length].CopyTo(remaining);
            remaining = remaining[length..];
            remaining[0] = quote; // the second one of a pair, or the last one of the field
            remaining = remaining[1..];
            if (next < 0)
                return longest - remaining.Length;
            text = text[length..];
        }
    }

    /// <summary>Formats a value and returns its length, or -1 when it needs the general way.</summary>
    /// <remarks>
    /// The value comes by reference, because a Guid passed as two halves is stored as halves, and reading it as a
    /// whole then waits for both.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int FormatPlainField<T>(ref char start, int available, ref readonly T value, string? format)
        where T : ISpanFormattable
    {
        // A field that isn't text may go past the limit by its reserve.
        var destination = MemoryMarshal.CreateSpan(ref start, Math.Max(PLAIN_FIELD_RESERVE - 1, available));
        if (typeof(T) == typeof(Guid) && writesPlainGuids && format is null)
            return Unsafe.As<T, Guid>(ref Unsafe.AsRef(in value)).TryFormat(destination, out int guidLength) ? guidLength : -1;

        format ??= GetDefaultFormat<T>();
        if (valueFormatter.TryFormatPlain(value, format, destination, out int length))
            return length;

        if (!valueFormatter.TryFormat(value, format, destination, out length))
            return -1;

        ReadOnlySpan<char> field = destination[..length];
        return (injectionProtection != CsvInjectionProtection.None && quoting.IsDangerousField(field)) ||
            quoting.AnalyzeFieldForQuoting(field).needsQuoting
                ? -1
                : length;
    }

    private string? GetDefaultFormat<T>()
    {
        if (typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateTimeOffset))
            return dateTimeFormat;
        if (typeof(T) == typeof(DateOnly))
            return dateOnlyFormat;
        if (typeof(T) == typeof(TimeOnly))
            return timeOnlyFormat;
        return typeof(T) == typeof(TimeSpan) ? timeSpanFormat : null;
    }
}
