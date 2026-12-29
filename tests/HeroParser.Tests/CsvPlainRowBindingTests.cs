using System.Text;
using HeroParser.SeparatedValues.Reading.Records;
using Xunit;

namespace HeroParser.Tests;

/// <summary>Rows with and without quotes or escapes must bind the same way next to each other.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvPlainRowBindingTests
{
    [GenerateBinder]
    public class PlainRowRecord
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        [Parse(Format = "yyyy-MM-dd")]
        public DateTime Day { get; set; }
        public DateOnly Date { get; set; }
        public string? Note { get; set; }
    }

    private const string QUOTED =
        "Id,Name,Day,Date,Note\n" +
        "1,plain,2024-02-29,2024-03-01,x\n" +
        "\"2\",\"a,b\",\"2024-02-28\",\"2024-03-02\",\"say \"\"hi\"\"\"\n" +
        "3, spaced ,2024-02-27,2024-03-03,\n" +
        "4,naïve €,2024-02-26,2024-03-04,\"\"\n";

    [Fact]
    public void QuotedAndPlainRows_BindTheSameFromTextAndBytes()
    {
        List<PlainRowRecord>[] results =
        [
            Csv.Read<PlainRowRecord>().FromText(QUOTED).ToList(),
            ReadStream(QUOTED, builder => builder)
        ];

        foreach (var records in results)
        {
            Assert.Equal(["plain", "a,b", " spaced ", "naïve €"], records.Select(r => r.Name));
            Assert.Equal([1, 2, 3, 4], records.Select(r => r.Id));
            Assert.Equal(["x", "say \"hi\"", "", ""], records.Select(r => r.Note));
            Assert.Equal([29, 28, 27, 26], records.Select(r => r.Day.Day));
            Assert.Equal([1, 2, 3, 4], records.Select(r => r.Date.Day));
        }
    }

    [Fact]
    public void TrimmedRows_AreTrimmedWithAndWithoutQuotes()
    {
        var records = ReadStream(
            "Id,Name,Day,Date,Note\n 1 , a ,2024-02-29,2024-03-01, n \n 2 ,\" b \",2024-02-29,2024-03-01,\"n\"\n",
            builder => builder.TrimFields());

        Assert.Equal(["a", " b "], records.Select(r => r.Name));
        Assert.Equal([1, 2], records.Select(r => r.Id));
    }

    [Fact]
    public void EscapedRows_AreDecodedBesidePlainRows()
    {
        var records = ReadStream(
            "Id,Name,Day,Date,Note\n1,a,2024-02-29,2024-03-01,n\n2,b\\,c,2024-02-29,2024-03-01,\\\\\n",
            builder => builder.WithEscapeCharacter('\\'));

        Assert.Equal(["a", "b,c"], records.Select(r => r.Name));
        Assert.Equal(["n", "\\"], records.Select(r => r.Note));
    }

    [Fact]
    public void QuoteCharacter_IsKeptWhenQuotedFieldsAreDisabled()
    {
        var records = ReadStream(
            "Id,Name,Day,Date,Note\n1,\"a\",2024-02-29,2024-03-01,n\n",
            builder => builder.DisableQuotedFields());

        Assert.Equal("\"a\"", Assert.Single(records).Name);
    }

    private static List<PlainRowRecord> ReadStream(
        string csv, Func<CsvRecordReaderBuilder<PlainRowRecord>, CsvRecordReaderBuilder<PlainRowRecord>> configure)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        return configure(Csv.Read<PlainRowRecord>()).FromStream(stream).ToList();
    }
}
