using System.Text;
using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests;

/// <summary>The pooled encoder must produce the bytes that a <see cref="StreamWriter"/> produces.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class CsvStreamTextWriterTests
{
    public static TheoryData<string> EncodingNames => ["utf-8", "utf-8 without BOM", "utf-16", "utf-32", "us-ascii", "iso-8859-1"];

    private static Encoding GetEncoding(string name)
        => name == "utf-8 without BOM" ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) : Encoding.GetEncoding(name);

    [Theory]
    [MemberData(nameof(EncodingNames))]
    public void Output_EqualsStreamWriter(string name)
    {
        var encoding = GetEncoding(name);
        string text = string.Concat(Enumerable.Repeat("plain,é€,😀,", 9000));
        // An odd block size splits surrogate pairs; the last text ends in half a pair.
        foreach (string content in new[] { "", "a", text, text + "\ud83d" })
        {
            foreach (int prefix in new[] { 0, 3 })
            {
                byte[] expected = Write(prefix, content, stream => new StreamWriter(stream, encoding, 16 * 1024, leaveOpen: true));
                Assert.Equal(expected, Write(prefix, content, stream => new CsvStreamTextWriter(stream, encoding, leaveOpen: true)));
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dispose_FollowsLeaveOpen(bool leaveOpen)
    {
        using var stream = new MemoryStream();
        using (var writer = new CsvStreamTextWriter(stream, Encoding.UTF8, leaveOpen))
            writer.Write('x');

        Assert.Equal(leaveOpen, stream.CanWrite);
    }

    [Fact]
    public void DisposedWriter_RejectsWrites()
    {
        using var stream = new MemoryStream();
        using var writer = new CsvStreamTextWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Dispose();

        Assert.Throws<ObjectDisposedException>(() => writer.Write("x"));
        Assert.Throws<ObjectDisposedException>(writer.Flush);
    }

    [Fact]
    public void ReadOnlyStream_IsRejected()
    {
        using var stream = new MemoryStream([1], writable: false);
        Assert.Throws<ArgumentException>(() => new CsvStreamTextWriter(stream, Encoding.UTF8, leaveOpen: true).Dispose());
    }

    private static byte[] Write(int prefix, string content, Func<Stream, TextWriter> create)
    {
        using var stream = new MemoryStream();
        stream.Write(new byte[prefix]);
        using (var writer = create(stream))
        {
            for (int start = 0; start < content.Length; start += 1001)
                writer.Write(content.AsSpan(start, Math.Min(1001, content.Length - start)));
        }

        return stream.ToArray();
    }
}
