namespace HeroParser.Comparisons;

/// <summary>Every pair of format and record that is compared.</summary>
internal static class Catalog
{
    private static readonly string[] formats = ["csv", "fixed-width", "htb", "jsonl", "excel"];
    private static readonly string[] records = ["mixed", "int", "decimal", "double", "date", "bool", "text", "long-text", "very-long-text"];

    public static IEnumerable<(string Format, string Record)> All =>
        formats.SelectMany(format => records.Select(record => (format, record)))
            .Append(("csv-rows", "plain"))
            .Append(("csv-rows", "quoted"));

    public static Comparison Create(string format, string record) => (format, record) switch
    {
        ("csv-rows", "plain") => new RowScanComparison(quoted: false),
        ("csv-rows", "quoted") => new RowScanComparison(quoted: true),
        (_, "mixed") => Create<MixedRecord, MixedShape>(format),
        (_, "int") => Create<IntRecord, IntShape>(format),
        (_, "decimal") => Create<DecimalRecord, DecimalShape>(format),
        (_, "double") => Create<DoubleRecord, DoubleShape>(format),
        (_, "date") => Create<DateRecord, DateShape>(format),
        (_, "bool") => Create<BoolRecord, BoolShape>(format),
        (_, "text") => Create<TextRecord, TextShape>(format),
        (_, "long-text") => Create<LongTextRecord, LongTextShape>(format),
        (_, "very-long-text") => Create<VeryLongTextRecord, VeryLongTextShape>(format),
        _ => throw new ArgumentException($"Unknown comparison {format}/{record}.", nameof(record))
    };

    private static Comparison Create<T, TShape>(string format)
        where T : class, new()
        where TShape : struct, IRecordShape<T> => format switch
        {
            "csv" => new CsvComparison<T, TShape>(),
            "fixed-width" => new FixedWidthComparison<T, TShape>(),
            "htb" => new HtbComparison<T, TShape>(),
            "jsonl" => new JsonlComparison<T, TShape>(),
            "excel" => new ExcelComparison<T, TShape>(),
            _ => throw new ArgumentException($"Unknown format {format}.", nameof(format))
        };
}
