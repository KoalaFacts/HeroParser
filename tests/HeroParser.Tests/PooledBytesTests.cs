using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class PooledBytesTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(16_384, true)]
    [InlineData(100_000, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(16_384, false)]
    [InlineData(100_000, false)]
    public void FromStream_ReadsEverything(int length, bool canSeek)
    {
        byte[] data = new byte[length];
        new Random(1).NextBytes(data);
        using Stream stream = canSeek ? new MemoryStream(data) : new ForwardOnlyStream(data);

        using var bytes = PooledBytes.FromStream(stream, length, () => new InvalidOperationException("too long"));

        Assert.Equal(data, bytes.Span.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FromStream_OverTheLimit_Throws(bool canSeek)
    {
        using Stream stream = canSeek ? new MemoryStream(new byte[101]) : new ForwardOnlyStream(new byte[101]);

        Assert.Throws<InvalidOperationException>(() =>
            PooledBytes.FromStream(stream, 100, () => new InvalidOperationException("too long")));
    }

    [Fact]
    public void Dispose_Twice_ThenSpanThrows()
    {
        var bytes = PooledBytes.FromText("é");
        Assert.Equal("é"u8.ToArray(), bytes.Span.ToArray());

        bytes.Dispose();
        bytes.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _ = bytes.Span.Length);
    }

    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1000));
    }
}
