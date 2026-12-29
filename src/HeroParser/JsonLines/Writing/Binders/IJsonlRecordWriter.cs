using System.ComponentModel;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines.Writing.Binders;

/// <summary>
/// A generated writer that produces the same bytes as <see cref="System.Text.Json.JsonSerializer"/> when the serializer's
/// contract is the plain one the writer was generated for. Supports generated code.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IJsonlRecordWriter<in T>
{
    /// <summary>Gets the members the writer writes, in order.</summary>
    IReadOnlyList<JsonlMemberContract> Members { get; }

    /// <summary>
    /// Gets how many members have <see cref="ValidateAttribute"/> rules that generated code checks, or -1 when it cannot check all rules.
    /// </summary>
    int CheckedRuleCount { get; }

    /// <summary>Checks the rules counted by <see cref="CheckedRuleCount"/>.</summary>
    /// <param name="record">The record.</param>
    /// <returns><see langword="false"/> when the record may break a rule, which the full validation then decides.</returns>
    bool PassesRules(T record);

    /// <summary>Writes a record, or declines so that the caller uses the serializer.</summary>
    /// <param name="record">The record.</param>
    /// <param name="camelCase">Whether to write camel-case names.</param>
    /// <param name="writer">The destination. Its content is discarded when this method declines.</param>
    /// <returns><see langword="true"/> when the record was written.</returns>
    bool TryWrite(T record, bool camelCase, ref JsonlLineWriter writer);
}
