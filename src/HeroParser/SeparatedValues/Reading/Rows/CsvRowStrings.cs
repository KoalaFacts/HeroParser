namespace HeroParser.SeparatedValues.Reading.Rows;

/// <summary>
/// Strings that already exist for fields of a <see cref="CsvRow{T}"/>, so that reading them creates no new ones.
/// </summary>
internal abstract class CsvRowStrings
{
    /// <summary>Gets the string of a field, or <see langword="null"/> when there is none yet.</summary>
    public abstract string? Get(int index);
}
