namespace HeroParser.JsonLines;

/// <summary>
/// Up to eight bytes of a constant token, such as <c>,"Name":</c>, as compiled methods compare and write it.
/// </summary>
/// <param name="Bytes">The bytes in the order of the machine.</param>
/// <param name="Mask">The bytes that belong to the token.</param>
/// <param name="Offset">Where the part starts in the token.</param>
internal readonly record struct JsonlTokenPart(long Bytes, long Mask, int Offset)
{
    /// <summary>Splits a token. The last part of a long token overlaps the one before it.</summary>
    public static IEnumerable<JsonlTokenPart> Split(byte[] token)
    {
        if (token.Length < sizeof(long))
        {
            byte[] padded = new byte[sizeof(long)];
            token.CopyTo(padded, 0);
            byte[] mask = new byte[sizeof(long)];
            mask.AsSpan(0, token.Length).Fill(0xFF);
            yield return new(BitConverter.ToInt64(padded), BitConverter.ToInt64(mask), 0);
            yield break;
        }

        for (int offset = 0; offset < token.Length; offset += sizeof(long))
        {
            int start = Math.Min(offset, token.Length - sizeof(long));
            yield return new(BitConverter.ToInt64(token, start), -1, start);
        }
    }
}
