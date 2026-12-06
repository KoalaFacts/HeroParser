using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using HeroParser.SeparatedValues.Reading.Shared;
using Xunit;

namespace HeroParser.Tests;

[Trait("Category", "Unit")]
public class CsvSimdLanesTests
{
    [Fact]
    public void Vector128Lanes_LoadBytesEqualsOrMaskAndNonAsciiSaturation_WorkAsExpected()
    {
        Assert.Equal(16, Vector128Lanes.Count);

        byte[] utf8 = Encoding.UTF8.GetBytes("a,b\r\n\"x\",123456789");
        var chunk = Vector128Lanes.LoadBytes(ref utf8[0]);
        var commaVec = Vector128Lanes.Create((byte)',');
        var crVec = Vector128Lanes.Create((byte)'\r');
        ulong mask = Vector128Lanes.Mask(
            Vector128Lanes.Or(
                Vector128Lanes.Equals(chunk, commaVec),
                Vector128Lanes.Equals(chunk, crVec)));

        Assert.NotEqual(0UL, mask & (1UL << 1));
        Assert.NotEqual(0UL, mask & (1UL << 3));
        Assert.NotEqual(0UL, mask & (1UL << 8));
        Assert.Equal(0UL, mask & (1UL << 0));

        // UTF-16 chars >= 0x0100 (e.g. '\u012C' whose low byte is ',') must never match ASCII ','.
        short[] utf16 = new short[16];
        utf16[0] = (short)',';
        utf16[1] = 0x012C;
        var charChunk = Vector128Lanes.LoadChars(ref utf16[0]);
        ulong charMask = Vector128Lanes.Mask(Vector128Lanes.Equals(charChunk, commaVec));
        Assert.Equal(1UL, charMask);
    }

    [Fact]
    public void Avx2LanesAndPairLanes_WhenSupported_MatchExpectedMasks()
    {
        if (!Avx2.IsSupported)
            return;

        Assert.Equal(32, Avx2Lanes.Count);
        Assert.Equal(64, Avx2PairLanes.Count);

        short[] utf16 = new short[64];
        utf16[0] = (short)',';
        utf16[17] = 0x012C; // low byte is ',', must saturate rather than truncate
        utf16[31] = (short)',';
        utf16[63] = (short)'\n';

        var comma256 = Avx2Lanes.Create((byte)',');
        var vec32 = Avx2Lanes.LoadChars(ref utf16[0]);
        ulong mask32 = Avx2Lanes.Mask(Avx2Lanes.Equals(vec32, comma256));
        Assert.Equal((1UL << 0) | (1UL << 31), mask32);

        var pairVec = Avx2PairLanes.LoadChars(ref utf16[0]);
        var targets = Avx2PairLanes.Or(
            Avx2PairLanes.Equals(pairVec, Avx2PairLanes.Create((byte)',')),
            Avx2PairLanes.Equals(pairVec, Avx2PairLanes.Create((byte)'\n')));
        ulong mask64 = Avx2PairLanes.Mask(targets);
        Assert.Equal((1UL << 0) | (1UL << 31) | (1UL << 63), mask64);
    }

    [Fact]
    public void Avx512Lanes_WhenSupported_MatchesExpectedMasks()
    {
        if (!Avx512BW.IsSupported)
            return;

        Assert.Equal(64, Avx512Lanes.Count);

        short[] utf16 = new short[64];
        utf16[0] = (short)',';
        utf16[25] = 0x012C; // non-ASCII char whose low byte is ','
        utf16[63] = (short)',';

        var vec = Avx512Lanes.LoadChars(ref utf16[0]);
        ulong mask = Avx512Lanes.Mask(Avx512Lanes.Equals(vec, Avx512Lanes.Create((byte)',')));
        Assert.Equal((1UL << 0) | (1UL << 63), mask);
    }
}
