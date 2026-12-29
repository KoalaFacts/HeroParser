using System.Runtime.CompilerServices;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.SeparatedValues.Reading.Shared;

/// <summary>
/// The rows of one batch for readers that need nothing but their fields. It keeps references into the arrays of the
/// <see cref="CsvRowBatchCursor"/>, so that a step to the next row does not go through the cursor.
/// </summary>
internal readonly ref struct CsvPlainRows
{
    private readonly ref byte window;
    private readonly ref int rowStarts;
    private readonly ref int ends;

    internal CsvPlainRows(ref byte window, ref int rowStarts, ref int ends, int quote)
    {
        this.window = ref window;
        this.rowStarts = ref rowStarts;
        this.ends = ref ends;
        Quote = quote;
    }

    /// <summary>The quote character when a row of the batch holds it, otherwise a negative number.</summary>
    internal int Quote { get; }

    /// <summary>Gets the fields of a row. The index is not checked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvPlainFields GetFields(int row, out int columnCount)
    {
        ref int start = ref Unsafe.Add(ref rowStarts, (nint)(uint)row);
        int endsStart = start;
        columnCount = Unsafe.Add(ref start, 1) - endsStart - 1;
        return new CsvPlainFields(ref window, ref Unsafe.Add(ref ends, (nint)(uint)endsStart));
    }
}
