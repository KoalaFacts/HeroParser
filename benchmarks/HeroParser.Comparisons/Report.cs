using System.Globalization;
using System.Text;

namespace HeroParser.Comparisons;

/// <summary>Median and quartiles in microseconds, and allocated bytes, for one call. Rounds holds every round in order, to show whether a library was still speeding up.</summary>
internal sealed record Result(string Format, string Record, int Rows, string Operation, string Library, double Median, double LowerQuartile, double UpperQuartile, long Allocated, string Rounds)
{
    public const string HEADER = "format\trecord\trows\toperation\tlibrary\tmedian_us\tq1_us\tq3_us\tallocated_bytes\trounds_us";

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Format}\t{Record}\t{Rows}\t{Operation}\t{Library}\t{Median:F2}\t{LowerQuartile:F2}\t{UpperQuartile:F2}\t{Allocated}\t{Rounds}");

    public static bool TryParse(string line, out Result result)
    {
        result = null!;
        if (line.Split('\t') is not [var format, var record, var rows, var operation, var library, var median, var q1, var q3, var allocated, var rounds])
            return false;
        var invariant = CultureInfo.InvariantCulture;
        result = new(format, record, int.Parse(rows, invariant), operation, library, double.Parse(median, invariant), double.Parse(q1, invariant), double.Parse(q3, invariant), long.Parse(allocated, invariant), rounds);
        return true;
    }
}

internal static class Report
{
    // Smaller differences than this change from run to run.
    private const double LEVEL = 0.05;

    public static string Create(string machine, IReadOnlyList<Result> results, IReadOnlyList<string> failures)
    {
        var text = new StringBuilder();
        text.AppendLine("# HeroParser against the fastest other library").AppendLine().AppendLine(machine).AppendLine();
        text.AppendLine("Time is the median in µs, followed by the KB allocated. Ratio is HeroParser's time divided by the rival's; below 1 HeroParser is faster.").AppendLine();
        foreach (string failure in failures)
            text.AppendLine($"**Failed: {failure}**").AppendLine();

        foreach (var format in results.GroupBy(r => r.Format))
        {
            text.AppendLine($"## {format.Key}").AppendLine();
            text.AppendLine("| Record | Rows | Operation | HeroParser | Fastest rival | Ratio | |").AppendLine("|---|---:|---|---:|---|---:|---|");
            foreach (var group in format.GroupBy(r => (r.Operation, r.Record, r.Rows)).OrderBy(g => g.Key.Operation, StringComparer.Ordinal))
            {
                var hero = group.First(r => r.Library == "HeroParser");
                var rival = group.Where(r => !r.Library.StartsWith("HeroParser", StringComparison.Ordinal)).MinBy(r => r.Median)!;
                double ratio = hero.Median / rival.Median;
                string verdict = ratio > 1 + LEVEL ? "**behind**" : ratio < 1 - LEVEL ? "first" : "level";
                text.AppendLine(CultureInfo.InvariantCulture, $"| {group.Key.Record} | {group.Key.Rows} | {group.Key.Operation} | {Cell(hero)} | {rival.Library} {Cell(rival)} | {ratio:F2} | {verdict} |");
            }
            text.AppendLine();
        }
        return text.ToString();
    }

    private static string Cell(Result r) => string.Create(CultureInfo.InvariantCulture, $"{r.Median:F1} ({r.Allocated / 1024.0:F0})");
}
