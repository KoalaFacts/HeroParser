# Library comparisons

Times HeroParser and the other .NET libraries doing the same work, to show where HeroParser is first and where it isn't.
It is not part of CI or of a release: run it when you want to know the current standing.

## Run it

On five kinds of hardware (Linux, Windows and macOS, x64 and ARM64): start the **Library Comparison** workflow by hand. Each job's summary holds its report.

On your own computer, with nothing else running:

```bash
dotnet run -c Release --project benchmarks/HeroParser.Comparisons            # everything
dotnet run -c Release --project benchmarks/HeroParser.Comparisons -- csv/    # one format
dotnet run -c Release --project benchmarks/HeroParser.Comparisons -- /double # one record type
dotnet run -c Release --project benchmarks/HeroParser.Comparisons -- --check # correctness only, no timing
```

`comparison-results/report.md` compares HeroParser with the fastest rival; `results.tsv` has every library.

## What it compares

| Format | Libraries |
|---|---|
| CSV records, sync and async | CsvHelper, Sylvan.Data.Csv, Sep |
| CSV rows without reading values | CsvHelper, Sylvan.Data.Csv, Sep |
| Fixed-width | RecordParser (one core and all cores), FileHelpers |
| JSONL, sync and async | SpanJson, System.Text.Json |
| HTB | MemoryPack, MessagePack, Parquet.Net |
| Excel | Sylvan.Data.Excel, ExcelDataReader, MiniExcel, ClosedXML |

Each format is measured with a mixed record of six columns (100, 1,000 and 10,000 rows) and with records whose columns all have one type (1,000 rows). The mixed record alone hides weak spots.

## How it measures

- Each pair of format and record runs in its own process, so the JIT's profile of one record type doesn't affect another.
- A library is timed once the JIT has compiled nothing new for a while. On a single core that isn't reliable, so use at least two; `results.tsv` has the time of every round.
- The libraries take turns, 15 rounds each, so a change in the machine's speed affects all of them alike. The result is the median.
- In its turn a library first runs untimed for as long as it is timed, because what ran before it affects the garbage collector. Reads and writes are measured separately for the same reason.
- Before timing, every library's output is read back and compared with the source records.
- Hosted runners get different CPUs from run to run. Compare the ratios within one report, not times between reports.
- Differences under 5% count as level.

## Limits

- Sep, Sylvan, ExcelDataReader and ClosedXML use hand-written column mappings here; HeroParser, CsvHelper and MiniExcel map by themselves.
- HTB is read record by record, while MemoryPack, MessagePack and Parquet.Net return the whole collection. Parquet also compresses.
- ClosedXML writes the Excel file that all libraries read. It stores doubles with 15 digits.
- SpanJson has no JSONL support, so the program splits and joins the lines for it.
- Results are comparable only when every package is at its latest release. Check NuGet before quoting them.
