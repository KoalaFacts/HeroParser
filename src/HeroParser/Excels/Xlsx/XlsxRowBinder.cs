using HeroParser.SeparatedValues.Reading.Binders;
using HeroParser.SeparatedValues.Reading.Records;
using HeroParser.Validation;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Binds worksheet rows to records. Binders that work on UTF-8 get the row's bytes as they are; others get strings.
/// </summary>
internal sealed class XlsxRowBinder<T> where T : new()
{
    private readonly XlsxSheetReader sheetReader;
    private readonly ICsvSourceBinder<byte, T>? byteBinder;
    private readonly ICsvSourceBinder<char, T>? charBinder;
    private readonly XlsxRowAdapter rowAdapter = new();
    private string[]? cells;

    /// <summary>Binds with the registered binder of <typeparamref name="T"/>, preferring UTF-8 as CSV reading does.</summary>
    public XlsxRowBinder(XlsxSheetReader sheetReader, CsvRecordOptions options)
    {
        this.sheetReader = sheetReader;
        if (!CsvRecordBinderFactory.TryGetByteBinder(options, out byteBinder))
            charBinder = CsvRecordBinderFactory.GetCharBinder<T>(options, delimiter: '\x01');
    }

    /// <summary>Binds with the given binder.</summary>
    public XlsxRowBinder(XlsxSheetReader sheetReader, ICsvSourceBinder<char, T> binder)
    {
        this.sheetReader = sheetReader;
        charBinder = binder;
    }

    /// <summary>Reads the header row and resolves its columns. Returns false when there are no rows.</summary>
    public bool ReadHeader()
    {
        if (!ReadRow())
            return false;

        if (byteBinder is { NeedsHeaderResolution: true })
            byteBinder.BindHeader(sheetReader.CurrentRow(rowNumber: 0), 0);
        else if (charBinder is { NeedsHeaderResolution: true })
            charBinder.BindHeader(rowAdapter.CreateRow(cells!, 0), 0);

        return true;
    }

    /// <summary>Reads the next row. Returns false when there are no more rows.</summary>
    public bool ReadRow()
    {
        if (byteBinder is not null)
            return sheetReader.MoveToNextRow(forBinding: true);

        cells = sheetReader.ReadNextRow();
        return cells is not null;
    }

    /// <summary>Binds the row that <see cref="ReadRow"/> read.</summary>
    public bool TryBind(out T record, List<ValidationError> errors)
    {
        int rowNumber = sheetReader.CurrentRowNumber;
        return byteBinder is not null
            ? byteBinder.TryBind(sheetReader.CurrentRow(rowNumber), rowNumber, out record, errors)
            : charBinder!.TryBind(rowAdapter.CreateRow(cells!, rowNumber), rowNumber, out record, errors);
    }
}
