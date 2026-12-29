using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace HeroParser.JsonLines.Reading.Binders;

/// <summary>
/// Says which spellings of a member name a generated binder accepts. Supports generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum JsonlNameMatching
{
    /// <summary>The declared name and the aliases HeroParser accepts, such as camel case.</summary>
    Any,

    /// <summary>Only the declared name or its <see cref="System.Text.Json.Serialization.JsonPropertyNameAttribute"/>.</summary>
    Declared,

    /// <summary>Only the camel-case name or its <see cref="System.Text.Json.Serialization.JsonPropertyNameAttribute"/>.</summary>
    CamelCase
}

/// <summary>
/// Describes a member that generated code reads or writes, for comparison with a
/// <see cref="System.Text.Json.Serialization.Metadata.JsonPropertyInfo"/>. Supports generated code.
/// </summary>
/// <param name="DeclaredName">The JSON name without a naming policy.</param>
/// <param name="CamelCaseName">The JSON name under the camel-case naming policy.</param>
/// <param name="MemberType">The declared type of the member.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct JsonlMemberContract(string DeclaredName, string CamelCaseName, Type MemberType);

/// <summary>
/// A generated binder that can take the place of <see cref="System.Text.Json.JsonSerializer"/> when the serializer's
/// contract is the plain one the binder was generated for. Supports generated code.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IJsonlSerializerStandIn<T>
{
    /// <summary>Gets the members the binder sets.</summary>
    IReadOnlyList<JsonlMemberContract> Members { get; }

    /// <summary>
    /// Gets how many members have <see cref="ValidateAttribute"/> rules that generated code checks, or -1 when it cannot check all rules.
    /// </summary>
    int CheckedRuleCount { get; }

    /// <summary>
    /// Binds a line, or declines so that the caller uses the serializer. Declines records that break a checked rule.
    /// </summary>
    /// <param name="line">The UTF-8 encoded JSON line.</param>
    /// <param name="names">The accepted member names.</param>
    /// <param name="declineUnknown">Whether to decline lines with properties that match no member.</param>
    /// <param name="result">The bound record.</param>
    /// <returns><see langword="true"/> when the line was bound.</returns>
    bool TryBindLikeSerializer(
        ReadOnlySpan<byte> line, JsonlNameMatching names, bool declineUnknown, [MaybeNullWhen(false)] out T result);
}
