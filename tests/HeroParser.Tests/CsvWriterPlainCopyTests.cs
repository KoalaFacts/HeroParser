using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

/// <summary>Text is copied and searched for special characters in one step, in a different way for each length and processor.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvWriterPlainCopyTests
{
    [Theory]
    [InlineData(',', '"')]
    [InlineData(';', '\'')]
    [InlineData('\t', '"')]
    [InlineData('|', '"')]
    [InlineData(' ', '"')]
    [InlineData('\u0001', '"')]
    [InlineData('\0', '"')]
    [InlineData(':', '"')]  // shares its low four bits with LF
    [InlineData('\u007F', '/')] // share them with each other
    public void EveryCharacter_IsJudgedTheSameAtEveryPosition(char delimiter, char quote)
    {
        var quoting = new CsvWriterQuoting(delimiter, quote);
        var random = new Random(1);
        foreach (int character in Enumerable.Range(0, 0x300).Concat(Enumerable.Range(0, 0x10000 / 13).Select(i => i * 13))
                     .Concat([0x2C2C, 0x222C, 0x802C, 0x8022, 0xFF0A, 0xFF0D, 0xFFFF]))
        {
            bool special = character == delimiter || character == quote || character is '\r' or '\n';
            foreach (int length in new[] { 1, 3, 5, 9, 16, random.Next(17, 32), random.Next(32, 49), random.Next(49, 200) })
            {
                char[] value = new char[length];
                Array.Fill(value, 'x');
                value[random.Next(length)] = (char)character;
                char[] destination = new char[length + 1];
                destination[length] = '#';

                bool plain = quoting.TryCopyPlain(value, ref destination[0]);

                Assert.True(plain != special, $"U+{character:X4}, length {length}");
                Assert.Equal('#', destination[length]);
                if (plain)
                    Assert.Equal(value, destination[..length]);
            }
        }
    }
}
