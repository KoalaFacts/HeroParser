using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HeroParser.JsonLines;

/// <summary>
/// The texts that the serializer uses for the values of an enum, taken from the serializer itself.
/// </summary>
internal sealed class JsonlEnumNames<TEnum>
    where TEnum : struct, Enum
{
    private readonly Dictionary<TEnum, byte[]> tokens = [];
    private readonly List<(byte[] Name, TEnum Value)> names = [];

    /// <summary>Asks the serializer for the text of each value. Values without a plain text are left out.</summary>
    public JsonlEnumNames(JsonTypeInfo<TEnum> typeInfo)
    {
        foreach (TEnum value in Enum.GetValues<TEnum>())
        {
            byte[] token = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
            if (tokens.ContainsKey(value) || !IsPlainText(token) || !JsonSerializer.Deserialize(token, typeInfo).Equals(value))
                continue;
            tokens.Add(value, token);
            names.Add((token[1..^1], value));
        }
    }

    /// <summary>Gets the value with this name.</summary>
    public bool TryGetValue(ReadOnlySpan<byte> name, out TEnum value)
    {
        foreach ((byte[] candidate, TEnum candidateValue) in names)
        {
            if (name.SequenceEqual(candidate))
            {
                value = candidateValue;
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>Gets the quoted name of a value.</summary>
    public bool TryGetToken(TEnum value, [NotNullWhen(true)] out byte[]? token) => tokens.TryGetValue(value, out token);

    /// <summary>Whether the token is a name that looks the same with every usual encoder.</summary>
    private static bool IsPlainText(ReadOnlySpan<byte> token)
    {
        if (token.Length < 3 || token[0] != (byte)'"')
            return false;
        foreach (byte b in token[1..^1])
        {
            if (!char.IsAsciiLetterOrDigit((char)b) && b is not ((byte)'_' or (byte)'-'))
                return false;
        }
        return true;
    }
}
