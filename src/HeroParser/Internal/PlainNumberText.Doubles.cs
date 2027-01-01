using System.Runtime.CompilerServices;

namespace HeroParser.Internal;

/// <content>Writes doubles.</content>
internal readonly partial struct PlainNumberText
{
    private const double LEAST_DOUBLE = 1e-4;
    private const double DOUBLE_LIMIT = 1e15;
    private const int DOUBLE_DIGITS = 17;
    private const int MANTISSA_BITS = 52;
    private const int EXPONENT_BIAS = 1075;
    private const int LEAST_EXPONENT = 1023 - 14;

    private static readonly ulong[] powersOfFive =
    [
        1, 5, 25, 125, 625, 3_125, 15_625, 78_125, 390_625, 1_953_125, 9_765_625, 48_828_125, 244_140_625,
        1_220_703_125, 6_103_515_625, 30_517_578_125, 152_587_890_625, 762_939_453_125, 3_814_697_265_625,
        19_073_486_328_125, 95_367_431_640_625
    ];

    // For each power of two from 2^-14: how many digits after the point make seventeen digits in all, and the value from
    // which it is one less.
    private static ReadOnlySpan<byte> LargestScales =>
    [
        21, 20, 20, 20, 20, 19, 19, 19, 18, 18, 18, 17, 17, 17, 16, 16,
        16, 16, 15, 15, 15, 14, 14, 14, 13, 13, 13, 13, 12, 12, 12, 11,
        11, 11, 10, 10, 10, 10, 9, 9, 9, 8, 8, 8, 7, 7, 7, 7,
        6, 6, 6, 5, 5, 5, 4, 4, 4, 4, 3, 3, 3, 2, 2, 2
    ];

    private static readonly double[] nextPowersOfTen =
    [
        1e-4, 1e-3, 1e-3, 1e-3, 1e-3, 1e-2, 1e-2, 1e-2, 1e-1, 1e-1, 1e-1, 1, 1, 1, 1e1, 1e1,
        1e1, 1e1, 1e2, 1e2, 1e2, 1e3, 1e3, 1e3, 1e4, 1e4, 1e4, 1e4, 1e5, 1e5, 1e5, 1e6,
        1e6, 1e6, 1e7, 1e7, 1e7, 1e7, 1e8, 1e8, 1e8, 1e9, 1e9, 1e9, 1e10, 1e10, 1e10, 1e10,
        1e11, 1e11, 1e11, 1e12, 1e12, 1e12, 1e13, 1e13, 1e13, 1e13, 1e14, 1e14, 1e14, 1e15, 1e15, 1e15
    ];

    /// <summary>Writes the shortest text that reads as this double and returns its length, or <see cref="NOT_WRITTEN"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Write(ref char destination, double value)
    {
        double magnitude = Math.Abs(value);
        if (!(magnitude >= LEAST_DOUBLE && magnitude < DOUBLE_LIMIT))
        {
            if (BitConverter.DoubleToInt64Bits(value) != 0)
                return NOT_WRITTEN;
            destination = '0';
            return 1;
        }

        destination = '-';
        int start = value < 0 ? 1 : 0;
        destination = ref Unsafe.Add(ref destination, start);
        long truncated = (long)magnitude;
        ulong whole = (ulong)truncated;
        if (truncated == magnitude)
            return start + WriteDigits(ref destination, whole);

        // Seventeen digits are enough for every double. Zeros before the first other digit don't count.
        long bits = BitConverter.DoubleToInt64Bits(magnitude);
        int range = (int)(bits >> MANTISSA_BITS) - LEAST_EXPONENT;
        int scale = LargestScales[range] - (magnitude >= nextPowersOfTen[range] ? 1 : 0);
        ulong digits = GetShortestDigits(bits, scale);
        if (digits == 0)
            return NOT_WRITTEN;

        if (whole != 0 && HasVectors)
            return start + WriteSeventeenDigits(ref destination, digits, DOUBLE_DIGITS - scale);

        int length = WriteDigits(ref destination, whole);
        Unsafe.Add(ref destination, length) = '.';
        if (whole != 0)
            digits -= whole * powersOfTen[scale];
        return start + length + 1 + WriteFractionWithoutZeros(ref Unsafe.Add(ref destination, length + 1), digits, scale);
    }

    /// <summary>
    /// The value times ten to the power of the scale, with zeros at the end when fewer digits are enough. Returns 0 when
    /// two texts are equally close, because the framework decides which of them it writes.
    /// </summary>
    /// <remarks>
    /// A text reads as the double when it is less than half the distance between two doubles away from it. The digits
    /// and that distance are exact here, so one multiplication is enough to round to 15, 16 and 17 digits.
    /// All three are calculated: which one fits differs from number to number, and the processor cannot predict that.
    /// No two numbers of 15 digits are the same double, so the first one that fits is the shortest.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong GetShortestDigits(long bits, int scale)
    {
        ulong mantissa = ((ulong)bits & ((1ul << MANTISSA_BITS) - 1)) | (1ul << MANTISSA_BITS);
        int shift = EXPONENT_BIAS - (int)(bits >> MANTISSA_BITS);

        // The twos of the tens only make the shift smaller.
        ulong distance = powersOfFive[scale];
        shift -= scale;
        ulong high = PlainDigits.MultiplyHigh(mantissa, distance);
        ulong low = mantissa * distance;
        ulong digits = (high << (64 - shift)) | (low >> shift);
        ulong rest = low & ((1ul << shift) - 1);

        ulong hundreds = digits / 100;
        ulong afterHundreds = digits - (hundreds * 100);
        ulong down = (afterHundreds << shift) + rest;
        ulong up = (100ul << shift) - down;
        ulong roundedToHundreds = (hundreds + (up < down ? 1ul : 0)) * 100;
        bool hundredsFit = 2 * Math.Min(up, down) < distance;

        ulong tens = digits / 10;
        down = ((digits - (tens * 10)) << shift) + rest;
        up = (10ul << shift) - down;
        ulong roundedToTens = (tens + (up < down ? 1ul : 0)) * 10;
        roundedToTens = up == down ? 0 : roundedToTens;
        bool tensFit = 2 * Math.Min(up, down) < distance;

        up = (1ul << shift) - rest;
        ulong rounded = digits + (up < rest ? 1ul : 0);
        rounded = up == rest ? 0 : rounded;
        rounded = tensFit ? roundedToTens : rounded;
        return hundredsFit ? roundedToHundreds : rounded;
    }
}
