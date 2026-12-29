namespace HeroParser.SeparatedValues.Writing;

/// <summary>Where a row starts in a writer's output, so that a row that fails can be discarded.</summary>
internal readonly record struct CsvRowMark(long FlushedChars, int BufferPosition);
