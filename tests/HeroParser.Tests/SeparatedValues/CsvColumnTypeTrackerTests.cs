using HeroParser.SeparatedValues.Detection;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class CsvColumnTypeTrackerTests
{
    [Fact]
    public void Observe_EmptyAndAllNullValues_ReturnsStringAndSetsHasNulls()
    {
        var tracker = new CsvColumnTypeTracker(distinguishTemporalTypes: false, requireLosslessNumericFormatting: false);
        tracker.Observe("");
        tracker.Observe("");

        Assert.True(tracker.HasNulls);
        Assert.Equal(0, tracker.MaxLength);
        Assert.Equal(CsvInferredType.String, tracker.GetInferredType());
    }

    [Fact]
    public void Observe_NumericPromotions_WidenFromIntToLongToDecimal()
    {
        var tracker = new CsvColumnTypeTracker(distinguishTemporalTypes: false, requireLosslessNumericFormatting: false);
        tracker.Observe("42");
        Assert.Equal(CsvInferredType.Integer, tracker.GetInferredType());

        tracker.Observe("3000000000");
        Assert.Equal(CsvInferredType.Long, tracker.GetInferredType());

        tracker.Observe("12.34");
        Assert.Equal(CsvInferredType.Decimal, tracker.GetInferredType());

        Assert.Equal(10, tracker.MaxLength);
    }

    [Fact]
    public void Observe_LosslessNumericCheck_RejectsLeadingZeroAndTrailingZeroWhenEnabled()
    {
        var strictTracker = new CsvColumnTypeTracker(distinguishTemporalTypes: false, requireLosslessNumericFormatting: true);
        strictTracker.Observe("00123");
        Assert.Equal(CsvInferredType.String, strictTracker.GetInferredType());

        var decimalStrict = new CsvColumnTypeTracker(distinguishTemporalTypes: false, requireLosslessNumericFormatting: true);
        decimalStrict.Observe("01.50");
        Assert.Equal(CsvInferredType.String, decimalStrict.GetInferredType());

        var scalePreserved = new CsvColumnTypeTracker(distinguishTemporalTypes: false, requireLosslessNumericFormatting: true);
        scalePreserved.Observe("1.50");
        Assert.Equal(CsvInferredType.Decimal, scalePreserved.GetInferredType());

        var lenientTracker = new CsvColumnTypeTracker(distinguishTemporalTypes: false, requireLosslessNumericFormatting: false);
        lenientTracker.Observe("00123");
        Assert.Equal(CsvInferredType.Integer, lenientTracker.GetInferredType());
    }

    [Fact]
    public void Observe_TemporalDisambiguation_DistinguishesDateTimeDateOnlyTimeOnlyOffsetAndTimeSpan()
    {
        var dateOnlyTracker = new CsvColumnTypeTracker(distinguishTemporalTypes: true, requireLosslessNumericFormatting: false);
        dateOnlyTracker.Observe("2026-05-01");
        Assert.Equal(CsvInferredType.DateOnly, dateOnlyTracker.GetInferredType());

        dateOnlyTracker.Observe("2026-05-01 10:30:00");
        Assert.Equal(CsvInferredType.DateTime, dateOnlyTracker.GetInferredType());

        var timeOnlyTracker = new CsvColumnTypeTracker(distinguishTemporalTypes: true, requireLosslessNumericFormatting: false);
        timeOnlyTracker.Observe("14:30:00 PM");
        Assert.Equal(CsvInferredType.TimeOnly, timeOnlyTracker.GetInferredType());

        var timeSpanTracker = new CsvColumnTypeTracker(distinguishTemporalTypes: true, requireLosslessNumericFormatting: false);
        timeSpanTracker.Observe("1.02:03:04");
        Assert.Equal(CsvInferredType.TimeSpan, timeSpanTracker.GetInferredType());

        var offsetTracker = new CsvColumnTypeTracker(distinguishTemporalTypes: true, requireLosslessNumericFormatting: false);
        offsetTracker.Observe("2026-05-01T10:30:00+10:00");
        Assert.Equal(CsvInferredType.DateTimeOffset, offsetTracker.GetInferredType());
    }

    [Theory]
    [InlineData("2026-05-01", true)]
    [InlineData("2026-05-01T10:30:00", true)]
    [InlineData("10:30:00", false)]
    [InlineData("May 2026", false)]
    public void HasCompleteDate_DetectsExplicitFullDates(string value, bool expected)
    {
        Assert.Equal(expected, CsvColumnTypeTracker.HasCompleteDate(value));
    }

    [Theory]
    [InlineData("2026-05-01T10:30:00Z", true)]
    [InlineData("2026-05-01T10:30:00+10:00", true)]
    [InlineData("10:30:00+10:00", false)]
    [InlineData("2026-05-01", false)]
    public void HasExplicitDateBeforeOffset_RequiresDateBeforeZoneOffset(string value, bool expected)
    {
        Assert.Equal(expected, CsvColumnTypeTracker.HasExplicitDateBeforeOffset(value));
    }
}
