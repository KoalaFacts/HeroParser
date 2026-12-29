using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Rows;
using HeroParser.SeparatedValues.Reading.Shared;
using Xunit;

namespace HeroParser.Tests;

/// <summary>
/// Reads random CSV text with the batch scanner and with the scalar parser and requires the same rows and
/// the same error, for each vector width and with and without carry-less multiplication.
/// </summary>
[Collection("HardwareCaps")]
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvRowBatchScannerRandomTests
{
    private const int DOCUMENTS = 250;

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public void RandomDocuments_MatchTheScalarParser(bool disableAvx512, bool disableAvx2, bool disableClmul)
    {
        using var capabilities = HardwareCapabilities.Override(
            avx2: disableAvx2 ? false : null, avx512BW: disableAvx512 ? false : null, pclmulqdq: disableClmul ? false : null);

        for (int seed = 0; seed < DOCUMENTS; seed++)
        {
            var random = new Random(seed);
            string csv = CreateDocument(random);
            bool quotes = random.Next(4) != 0;
            var options = new CsvReadOptions
            {
                EnableQuotedFields = quotes,
                AllowNewlinesInsideQuotes = quotes && random.Next(4) != 0,
                MaxColumnCount = random.Next(3) == 0 ? 8 : 100,
                MaxRowCount = random.Next(4) == 0 ? 20 : 1_000_000,
                MaxFieldSize = random.Next(6) == 0 ? 60 : null,
                TrackSourceLineNumbers = random.Next(6) == 0
            };

            // MaxFieldSize counts bytes in UTF-8 and chars in UTF-16, so each encoding has its own reference.
            byte[] utf8 = Encoding.UTF8.GetBytes(csv);
            var scalar = options with { UseSimdIfAvailable = false };
            string expectedChars = Read(new CsvRowReader<char>(csv, scalar));
            string expectedBytes = Read(new CsvRowReader<byte>(utf8, scalar));
            foreach (int capacity in new[] { 1, 700, CsvRowBatchScanner.DEFAULT_ENDS_CAPACITY })
            {
                Assert.True(expectedChars == Read(new CsvRowReader<char>(csv, options, capacity)), $"UTF-16, seed {seed}, capacity {capacity}");
                Assert.True(expectedBytes == Read(new CsvRowReader<byte>(utf8, options, capacity)), $"UTF-8, seed {seed}, capacity {capacity}");
            }
        }
    }

    private static string CreateDocument(Random random)
    {
        string[] newLines = random.Next(5) switch { 0 => ["\r\n"], 1 => ["\r"], 2 => ["\n", "\r\n", "\r", "\n\n", "\r\r\n"], _ => ["\n"] };
        int quotedPercent = random.Next(3) * 30;
        int maxLength = random.Next(3) switch { 0 => 3, 1 => 15, _ => 90 };
        int maxColumns = random.Next(2) == 0 ? 7 : 12;
        var text = new StringBuilder();
        int rows = random.Next(1, 80);
        for (int r = 0; r < rows; r++)
        {
            int columns = random.Next(1, maxColumns);
            for (int c = 0; c < columns; c++)
            {
                if (c > 0) text.Append(',');
                string value = new((char)('a' + random.Next(26)), random.Next(maxLength));
                if (random.Next(20) == 0) value += "中😀";
                if (random.Next(100) >= quotedPercent)
                {
                    text.Append(value);
                    continue;
                }

                string inner = random.Next(5) switch { 0 => ",", 1 => "\"\"", 2 => newLines[random.Next(newLines.Length)], 3 => "\"\",\n\"\"", _ => "" };
                text.Append('"').Append(value).Append(inner).Append('"');
            }
            text.Append(newLines[random.Next(newLines.Length)]);
        }

        if (random.Next(3) == 0) text.Append("last,row");
        if (random.Next(12) == 0) text.Append("\"never closed\n");
        return text.ToString();
    }

    private static string Read<T>(CsvRowReader<T> reader) where T : unmanaged, IEquatable<T>
    {
        var result = new StringBuilder();
        try
        {
            while (reader.MoveNext())
            {
                var row = reader.Current;
                result.Append(row.LineNumber).Append('/').Append(row.SourceLineNumber).Append('/').Append(row.ColumnCount);
                for (int c = 0; c < row.ColumnCount; c++)
                    result.Append('|').Append(row[c].ToString());
                result.Append('\0');
            }
        }
        catch (CsvException exception)
        {
            result.Append(exception.ErrorCode).Append(exception.Message);
        }
        finally
        {
            reader.Dispose();
        }

        return result.ToString();
    }
}
