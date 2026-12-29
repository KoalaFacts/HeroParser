using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class PooledTextWriterTests
{
    [Fact]
    public async Task Text_LargerThanTheBuffer_EqualsStringWriter()
    {
        using var expected = new StringWriter();
        using var actual = new PooledTextWriter();
        foreach (var writer in new TextWriter[] { expected, actual })
        {
            for (int i = 0; i < 100; i++)
            {
                writer.Write('x');
                writer.Write(new string((char)('a' + (i % 26)), i * 37).AsSpan());
                writer.Write("text".ToCharArray(), 1, 2);
                await writer.WriteAsync("async".AsMemory(), TestContext.Current.CancellationToken);
            }

            writer.Write(new string('z', 200_000));
        }

        Assert.Equal(expected.ToString(), actual.ToString());
    }

    [Fact]
    public void Dispose_Twice_ThenWriteThrows()
    {
        var writer = new PooledTextWriter();
        writer.Dispose();
        writer.Dispose();

        Assert.Throws<ObjectDisposedException>(() => writer.Write("a"));
    }
}
