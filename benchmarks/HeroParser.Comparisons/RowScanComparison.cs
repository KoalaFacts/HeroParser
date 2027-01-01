using System.Globalization;
using System.Text;
using HeroParser.SeparatedValues.Core;
using nietras.SeparatedValues;
using CsvHelperOptions = CsvHelper.CsvReaderOptions;
using CsvHelperReader = CsvHelper.CsvReader;
using SylvanCsv = Sylvan.Data.Csv;

namespace HeroParser.Comparisons;

/// <summary>Splits CSV into rows and columns without reading the values: the part that depends most on SIMD instructions.</summary>
internal sealed class RowScanComparison(bool quoted) : Comparison
{
    private const int COLUMNS = 25;

    private static readonly CsvReadOptions options = new() { MaxColumnCount = 1_000, MaxRowCount = 1_000_000, EnableQuotedFields = true, AllowNewlinesInsideQuotes = true };
    private static readonly SylvanCsv.CsvDataReaderOptions sylvan = new() { HasHeaders = false, Delimiter = ',' };
    private static readonly CsvHelperOptions csvHelper = new() { HasHeader = false, Separator = ',', FormatProvider = CultureInfo.InvariantCulture };

    private string text = "";
    private byte[] utf8 = [];
    private long columns;

    public override IReadOnlyList<Contender> Prepare(int rows)
    {
        text = Generate(rows);
        utf8 = Encoding.UTF8.GetBytes(text);
        Contender[] contenders =
        [
            new("scan", "HeroParser", ScanUtf8),
            new("scan", "HeroParser (UTF-16)", ScanUtf16),
            new("scan", "Sep", ScanSep),
            new("scan", "Sylvan", ScanSylvan),
            new("scan", "CsvHelper", ScanCsvHelper),
        ];
        foreach (var contender in contenders)
        {
            contender.Run();
            if (columns != rows * COLUMNS)
                throw new InvalidOperationException($"{contender.Library}: {columns} columns instead of {rows * COLUMNS}.");
        }
        return contenders;
    }

    private string Generate(int rows)
    {
        var csv = new StringBuilder();
        for (int i = 0; i < rows * COLUMNS; i++)
        {
            string value = $"value_{i / COLUMNS}_{i % COLUMNS}";
            if (quoted && i % 2 == 0)
            {
                value = (i / 2 % 5) switch
                {
                    0 => value + ",comma",
                    1 => value + "\"\"quote\"\"",
                    2 => value + "\nnext line",
                    3 => "",
                    _ => value + "_中文_😀"
                };
                value = $"\"{value}\"";
            }
            csv.Append(value).Append(i % COLUMNS == COLUMNS - 1 ? '\n' : ',');
        }
        return csv.ToString();
    }

    private void ScanUtf8()
    {
        long n = 0;
        using var reader = Csv.ReadFromByteSpan(utf8, options);
        foreach (var row in reader)
            n += row.ColumnCount;
        columns = n;
    }

    private void ScanUtf16()
    {
        long n = 0;
        using var reader = Csv.ReadFromText(text, options);
        foreach (var row in reader)
            n += row.ColumnCount;
        columns = n;
    }

    private void ScanSep()
    {
        long n = 0;
        using var reader = Sep.New(',').Reader(o => o with { HasHeader = false }).FromText(text);
        foreach (var row in reader)
            n += row.ColCount;
        columns = n;
    }

    private void ScanSylvan()
    {
        long n = 0;
        using var source = new StringReader(text);
        using var reader = SylvanCsv.CsvDataReader.Create(source, sylvan);
        while (reader.Read())
            n += reader.FieldCount;
        columns = n;
    }

    private void ScanCsvHelper()
    {
        long n = 0;
        using var reader = CsvHelperReader.Create(new StringReader(text), csvHelper);
        while (reader.Read())
            n += reader.FieldCount;
        columns = n;
    }
}
