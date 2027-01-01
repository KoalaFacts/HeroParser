using System.Globalization;
using FileHelpers;

namespace HeroParser.Comparisons;

internal interface IFileHelpersFile<T>
{
    void Read(TextReader source, Action<T> consume);

    /// <summary>Converts the records once, so the conversion isn't timed.</summary>
    Action<TextWriter> PrepareWrite(IEnumerable<T> records);
}

/// <summary>FileHelpers reads and writes <typeparamref name="TLine"/>, a class with annotated fields.</summary>
internal sealed class FileHelpersFile<T, TLine>(Func<TLine, T> fromLine, Func<T, TLine> toLine) : IFileHelpersFile<T>
    where TLine : class
{
    public void Read(TextReader source, Action<T> consume)
    {
        using var engine = new FileHelperAsyncEngine<TLine>();
        using var reading = engine.BeginReadStream(source);
        foreach (var line in engine)
            consume(fromLine(line));
    }

    public Action<TextWriter> PrepareWrite(IEnumerable<T> records)
    {
        TLine[] lines = [.. records.Select(toLine)];
        return target => new FileHelperEngine<TLine>().WriteStream(target, lines);
    }
}

/// <summary>FileHelpers' own double converter doesn't write enough digits to read the same value back.</summary>
public sealed class FileHelpersDouble : ConverterBase
{
    public override object StringToField(string from) => double.Parse(from, CultureInfo.InvariantCulture);

    public override string FieldToString(object from) => ((double)from).ToString(CultureInfo.InvariantCulture);
}
