using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class CsvEmptyColumnScannerTests
{
    private sealed record SampleRow(string? ColA, string? ColB, int ColC);

    private sealed class EmptyToStringObject
    {
        public override string? ToString() => "";
    }

    [Fact]
    public void NeedsScan_ReflectsGlobalOrPerColumnFlags()
    {
        Assert.False(new CsvEmptyColumnScanner(false, [false, false]).NeedsScan);
        Assert.True(new CsvEmptyColumnScanner(true, [false, false]).NeedsScan);
        Assert.True(new CsvEmptyColumnScanner(false, [false, true]).NeedsScan);
    }

    [Fact]
    public void IsValueEmpty_HandlesNullStringBoxedValueTypeAndCustomToString()
    {
        Assert.True(CsvEmptyColumnScanner.IsValueEmpty(null));
        Assert.True(CsvEmptyColumnScanner.IsValueEmpty(""));
        Assert.False(CsvEmptyColumnScanner.IsValueEmpty(" "));
        Assert.False(CsvEmptyColumnScanner.IsValueEmpty(0));
        Assert.True(CsvEmptyColumnScanner.IsValueEmpty(new EmptyToStringObject()));
    }

    [Fact]
    public void ScanForNonEmptyColumns_HandlesPartialAllEmptyEmptyBatchAndGetterExceptions()
    {
        SampleRow[] rows =
        [
            new("a", "", 1),
            new("b", null, 2)
        ];

        // Global exclude: ColB (index 1) is all empty -> kept indices [0, 2]
        var globalScanner = new CsvEmptyColumnScanner(true, [false, false, false]);
        var kept = globalScanner.ScanForNonEmptyColumns<SampleRow>(rows, static (r, i) => i switch
        {
            0 => r.ColA,
            1 => r.ColB,
            _ => r.ColC
        });
        Assert.Equal([0, 2], kept);

        // Per-column exclude only on ColA (non-empty) -> early-exit [] (write all columns)
        var nonEmptyCandidateScanner = new CsvEmptyColumnScanner(false, [true, false, false]);
        Assert.Empty(nonEmptyCandidateScanner.ScanForNonEmptyColumns<SampleRow>(rows, static (r, i) => i == 0 ? r.ColA : r.ColB));

        // All columns excluded -> sentinel [-1]
        var allEmptyScanner = new CsvEmptyColumnScanner(true, [false]);
        Assert.Equal([-1], allEmptyScanner.ScanForNonEmptyColumns<SampleRow>(rows, static (_, _) => throw new InvalidOperationException("boom")));

        // Empty record list -> no filtering []
        Assert.Empty(globalScanner.ScanForNonEmptyColumns<SampleRow>([], static (_, _) => null));
    }
}
