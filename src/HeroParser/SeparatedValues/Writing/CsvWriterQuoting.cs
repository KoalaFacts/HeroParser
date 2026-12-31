using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace HeroParser.SeparatedValues.Writing;

internal readonly partial struct CsvWriterQuoting(
    char delimiter,
    char quote,
    IReadOnlySet<char>? additionalDangerousChars = null)
{
    // Holds each special character at the place of its low four bits. The other places hold a value that the lookup of a
    // character can't give back. The table is all zero when two special characters would need the same place.
    private readonly Vector128<byte> specialTable = CreateSpecialTable(delimiter, quote);

    /// <summary>Checks that a value needs neither quotes nor injection protection under any setting.</summary>
    internal bool IsPlain(ReadOnlySpan<char> value)
        => !IsDangerousField(value) && !AnalyzeFieldForQuoting(value).needsQuoting;

    /// <summary>Whether text made of digits, points and minus signs in front of digits never needs quotes or protection.</summary>
    internal bool AreNumbersPlain() => AreCharactersPlain("0123456789-.");

    /// <summary>Whether none of the characters needs quotes or, at the start of a field, protection.</summary>
    internal bool AreCharactersPlain(string characters)
    {
        foreach (char character in characters)
        {
            if (!IsPlain([character]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Copies a value and tells whether it can stay without quotes. When it can't, the destination holds a part of it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryCopyPlain(ReadOnlySpan<char> value, ref char destination)
    {
        ref ushort source = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value));
        ref ushort target = ref Unsafe.As<char, ushort>(ref destination);
        int length = value.Length;
        if (length > 2 * Vector128<ushort>.Count)
            return TryCopyLong(ref source, ref target, length);

        if (length >= Vector128<ushort>.Count)
        {
            var start = Vector128.LoadUnsafe(ref source);
            var end = Vector128.LoadUnsafe(ref Unsafe.Add(ref source, length - Vector128<ushort>.Count));
            start.StoreUnsafe(ref target);
            end.StoreUnsafe(ref Unsafe.Add(ref target, length - Vector128<ushort>.Count));
            return Vector256.IsHardwareAccelerated
                ? FindSpecial(Vector256.Create(start, end)) == Vector256<ushort>.Zero
                : (FindSpecial(start) | FindSpecial(end)) == Vector128<ushort>.Zero;
        }

        if (length >= 4)
        {
            ulong first = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref source));
            ulong last = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref source, length - 4)));
            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref target), first);
            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref target, length - 4)), last);
            return FindSpecial(Vector128.Create(first, last).AsUInt16()) == Vector128<ushort>.Zero;
        }

        bool plain = true;
        for (int i = 0; i < length; i++)
        {
            ushort character = Unsafe.Add(ref source, i);
            Unsafe.Add(ref target, i) = character;
            plain &= character != delimiter && character != quote && character != '\r' && character != '\n';
        }

        return plain;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryCopyLong(ref ushort source, ref ushort target, int length)
    {
        if (Avx2.IsSupported && length >= Vector256<byte>.Count && specialTable != Vector128<byte>.Zero)
            return TryCopyLongWide(ref source, ref target, length);

        nuint i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var special = Vector256<ushort>.Zero;
            nuint last = (nuint)(length - Vector256<ushort>.Count);
            while (true)
            {
                var characters = Vector256.LoadUnsafe(ref source, i);
                characters.StoreUnsafe(ref target, i);
                special |= FindSpecial(characters);
                if (i == last)
                    return special == Vector256<ushort>.Zero;
                i = Math.Min(i + (nuint)Vector256<ushort>.Count, last);
            }
        }
        else if (NarrowsWithSaturation && specialTable != Vector128<byte>.Zero)
        {
            return TryCopyLongNarrowed(ref source, ref target, length);
        }
        else
        {
            var special = Vector128<ushort>.Zero;
            nuint last = (nuint)(length - Vector128<ushort>.Count);
            while (true)
            {
                var characters = Vector128.LoadUnsafe(ref source, i);
                characters.StoreUnsafe(ref target, i);
                special |= FindSpecial(characters);
                if (i == last)
                    return special == Vector128<ushort>.Zero;
                i = Math.Min(i + (nuint)Vector128<ushort>.Count, last);
            }
        }
    }

    // The same as TryCopyLongNarrowed for 32 characters. Narrowing changes their order, which doesn't matter here.
    private bool TryCopyLongWide(ref ushort source, ref ushort target, int length)
    {
        var table = Vector256.Create(specialTable, specialTable);
        var special = Vector256<byte>.Zero;
        nuint i = 0;
        nuint last = (nuint)(length - Vector256<byte>.Count);
        while (true)
        {
            var low = Vector256.LoadUnsafe(ref source, i);
            var high = Vector256.LoadUnsafe(ref source, i + (nuint)Vector256<ushort>.Count);
            low.StoreUnsafe(ref target, i);
            high.StoreUnsafe(ref target, i + (nuint)Vector256<ushort>.Count);
            var bytes = Avx2.PackUnsignedSaturate(low.AsInt16(), high.AsInt16());
            special |= Vector256.Equals(bytes, Avx2.Shuffle(table, bytes & Vector256.Create((byte)0x0F)));
            if (i == last)
                return special == Vector256<byte>.Zero;
            i = Math.Min(i + (nuint)Vector256<byte>.Count, last);
        }
    }

    private static bool NarrowsWithSaturation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => AdvSimd.Arm64.IsSupported || Ssse3.IsSupported;
    }

    // Sixteen characters are tested together as bytes, with one table lookup and one comparison.
    private bool TryCopyLongNarrowed(ref ushort source, ref ushort target, int length)
    {
        var table = specialTable;
        var special = Vector128<byte>.Zero;
        nuint i = 0;
        nuint last = (nuint)(length - Vector128<byte>.Count);
        while (true)
        {
            var low = Vector128.LoadUnsafe(ref source, i);
            var high = Vector128.LoadUnsafe(ref source, i + (nuint)Vector128<ushort>.Count);
            low.StoreUnsafe(ref target, i);
            high.StoreUnsafe(ref target, i + (nuint)Vector128<ushort>.Count);

            // Characters above 255 become 255, or 0 for some of them on x86. Neither is a special character.
            var bytes = AdvSimd.Arm64.IsSupported
                ? AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(low), high)
                : Sse2.PackUnsignedSaturate(low.AsInt16(), high.AsInt16());
            var places = bytes & Vector128.Create((byte)0x0F);
            special |= Vector128.Equals(
                bytes, AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(table, places) : Ssse3.Shuffle(table, places));
            if (i == last)
                return special == Vector128<byte>.Zero;
            i = Math.Min(i + (nuint)Vector128<byte>.Count, last);
        }
    }

    private static Vector128<byte> CreateSpecialTable(char delimiter, char quote)
    {
        Span<byte> table = stackalloc byte[Vector128<byte>.Count];
        table.Clear();
        table[0] = 1; // so that the character 0 is not found
        foreach (char character in (ReadOnlySpan<char>)[delimiter, quote, '\r', '\n'])
        {
            int place = character & 0x0F;
            if (character is '\0' or > '\u007F' || (table[place] & 0x0F) == place)
                return default;
            table[place] = (byte)character;
        }

        return Vector128.Create<byte>(table);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector256<ushort> FindSpecial(Vector256<ushort> characters)
        => Vector256.Equals(characters, Vector256.Create((ushort)delimiter)) | Vector256.Equals(characters, Vector256.Create((ushort)quote)) |
            Vector256.Equals(characters, Vector256.Create((ushort)'\r')) | Vector256.Equals(characters, Vector256.Create((ushort)'\n'));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<ushort> FindSpecial(Vector128<ushort> characters)
        => Vector128.Equals(characters, Vector128.Create((ushort)delimiter)) | Vector128.Equals(characters, Vector128.Create((ushort)quote)) |
            Vector128.Equals(characters, Vector128.Create((ushort)'\r')) | Vector128.Equals(characters, Vector128.Create((ushort)'\n'));

    /// <summary>
    /// Checks if a field starts with a dangerous character that could trigger formula execution.
    /// Uses switch statement for O(1) lookup of common dangerous characters.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsDangerousField(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return false;

        char first = value[0];

        switch (first)
        {
            // Always-dangerous characters
            case '=':
            case '@':
            case '\t':
            case '\r':
                return true;

            // Smart detection for '-' and '+':
            // - If followed by digit or '.', it's likely a number/phone number (safe)
            // - If followed by letter or '(', it's likely a formula (dangerous)
            case '-':
            case '+':
                // Single character is safe
                if (value.Length == 1) return false;
                char second = value[1];
                // Safe patterns: -123, +1-555, -.5, +.5
                // Use uint comparison to check digit range in one instruction
                return !((uint)(second - '0') <= 9 || second == '.');

            default:
                // Check additional custom dangerous characters
                return additionalDangerousChars is not null && additionalDangerousChars.Contains(first);
        }
    }

    /// <summary>
    /// Strips dangerous leading characters from a value.
    /// </summary>
    internal ReadOnlySpan<char> StripDangerousPrefix(ReadOnlySpan<char> value)
    {
        int start = 0;
        while (start < value.Length)
        {
            char c = value[start];
            // Strip always-dangerous chars, plus '-' and '+' that aren't followed by digit/decimal
            bool isDangerous = c is '=' or '@' or '\t' or '\r' ||
                               (additionalDangerousChars is not null && additionalDangerousChars.Contains(c));

            // Smart handling for '-' and '+': check if followed by digit or decimal (safe pattern)
            if (!isDangerous && (c == '-' || c == '+') && start + 1 < value.Length)
            {
                char next = value[start + 1];
                isDangerous = !char.IsDigit(next) && next != '.';
            }

            if (!isDangerous)
            {
                break;
            }
            start++;
        }
        return value[start..];
    }
}
