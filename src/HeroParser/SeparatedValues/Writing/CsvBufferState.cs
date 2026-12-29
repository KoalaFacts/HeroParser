namespace HeroParser.SeparatedValues.Writing;

/// <summary>What a CSV writer needs to continue the output of another one.</summary>
internal readonly record struct CsvBufferState(
    char[] Buffer, int Position, long FlushedChars, bool IsFirstFieldInRow, int ColumnCount);
