using HeroParser.Conversion;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.SeparatedValues.Reading.Rows;
using Xunit;

namespace HeroParser.Tests.Conversion;

[Trait("Category", "Unit")]
public class CsvToHtbCellConverterTests
{
    [Fact]
    public void HasTemporalHelpers_DistinguishDatesAndTimeZoneOffsets_Utf16AndUtf8()
    {
        Assert.True(CsvToHtbCellConverter.HasCompleteDate(new CsvColumn<char>("2026-01-15".AsSpan())));
        Assert.False(CsvToHtbCellConverter.HasCompleteDate(new CsvColumn<char>("10:20:30".AsSpan())));
        Assert.True(CsvToHtbCellConverter.HasCompleteDate(new CsvColumn<byte>("2026-01-15"u8)));

        Assert.True(CsvToHtbCellConverter.HasExplicitDateBeforeOffset(new CsvColumn<char>("2026-01-15T10:20:30Z".AsSpan())));
        Assert.False(CsvToHtbCellConverter.HasExplicitDateBeforeOffset(new CsvColumn<char>("10:20:30+02:00".AsSpan())));
        Assert.True(CsvToHtbCellConverter.HasExplicitDateBeforeOffset(new CsvColumn<byte>("2026-01-15T10:20:30Z"u8)));

        Assert.True(CsvToHtbCellConverter.HasExplicitTimeZoneOffset(new CsvColumn<char>("2026-01-15T10:20:30Z".AsSpan())));
        Assert.True(CsvToHtbCellConverter.HasExplicitTimeZoneOffset(new CsvColumn<char>("2026-01-15T10:20:30+02:00".AsSpan())));
        Assert.True(CsvToHtbCellConverter.HasExplicitTimeZoneOffset(new CsvColumn<char>("2026-01-15T10:20:30-05:00".AsSpan())));
        Assert.False(CsvToHtbCellConverter.HasExplicitTimeZoneOffset(new CsvColumn<char>("2026-01-15".AsSpan())));
        Assert.True(CsvToHtbCellConverter.HasExplicitTimeZoneOffset(new CsvColumn<byte>("2026-01-15T10:20:30Z"u8)));
        Assert.False(CsvToHtbCellConverter.HasExplicitTimeZoneOffset(new CsvColumn<byte>("2026-01-15"u8)));
    }

    [Fact]
    public void UnquoteToString_And_EnsureLosslessNumeric_BehaveAsConfigured()
    {
        var converter = new CsvToHtbCellConverter(new CsvToHtbOptions { RejectLossyNumericValues = true });
        Assert.Equal("hello \"world\"", converter.UnquoteToString(new CsvColumn<char>("\"hello \"\"world\"\"\"".AsSpan())));
        Assert.Equal("hello", converter.UnquoteToString(new CsvColumn<byte>("\"hello\""u8)));

        var col = new HtbColumn("Amount", HtbDataType.Decimal, isNullable: false);
        converter.EnsureLosslessNumeric(new CsvColumn<char>("123.45".AsSpan()), 123.45m, rowNumber: 1, col);
        Assert.Throws<HtbException>(() =>
            converter.EnsureLosslessNumeric(new CsvColumn<char>("123.4500".AsSpan()), 123.45m, rowNumber: 1, col));

        var lenient = new CsvToHtbCellConverter(new CsvToHtbOptions { RejectLossyNumericValues = false });
        lenient.EnsureLosslessNumeric(new CsvColumn<char>("123.4500".AsSpan()), 123.45m, rowNumber: 1, col);
    }

    [Fact]
    public void EndToEnd_CsvToHtbConverter_ReadsViaExtractedCellConverter()
    {
        string csv = "Id,Name,Uri,Tags\n1,Ada,https://example.com,\"[0.5,1.5]\"\n2,Bob,,\n";
        var schema = new HtbSchema(
        [
            new HtbColumn("Id", HtbDataType.Int32, isNullable: false),
            new HtbColumn("Name", HtbDataType.String, isNullable: false),
            new HtbColumn("Uri", HtbDataType.Uri, isNullable: true),
            new HtbColumn("Tags", HtbDataType.FloatArray, isNullable: true)
        ]);

        using var ms = new MemoryStream();
        CsvToHtbConverter.Convert(csv, ms, schema);
        ms.Position = 0;

        using var reader = HeroParser.Htb.CreateDataReader(ms);
        Assert.True(reader.Read());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal("Ada", reader.GetString(1));
        Assert.Equal("https://example.com", reader.GetString(2));
        Assert.Equal(new float[] { 0.5f, 1.5f }, Assert.IsType<float[]>(reader.GetValue(3)));

        Assert.True(reader.Read());
        Assert.Equal(2, reader.GetInt32(0));
        Assert.Equal("Bob", reader.GetString(1));
        Assert.True(reader.IsDBNull(2));
        Assert.True(reader.IsDBNull(3));
        Assert.False(reader.Read());
    }
}
