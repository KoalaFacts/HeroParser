# Changelog

All notable changes to HeroParser are documented in this file. This project follows [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [3.1.0] - 2026-12-27

HeroParser 3.1.0 speeds up reading and writing CSV, fixed-width, HTB, Excel, and JSONL records and async CSV, JSONL, and fixed-width reading, adds a local MCP server for AI clients to the CLI, lets the CLI convert fixed-width files, and fixes several problems in CLI conversions and in CSV files with comments. It has no breaking API changes from 3.0.0.

### Added
- `heroparser mcp [directory ...]` runs a local MCP (Model Context Protocol) server, so AI clients such as Claude Code or VS Code can inspect, validate, profile, read, and convert tabular files in the directories you list. It writes files only when converting, and never overwrites one. The native binaries include it; the .NET tool needs the .NET 10 runtime or later for it. It supports protocol versions 2026-07-28 and 2025-11-25. See [the CLI guide](docs/cli.md#310-mcp-ai).
- `heroparser convert` now reads fixed-width `.txt` files when you pass the column widths, for example `heroparser convert fixed.txt output.csv --widths 6,12,4`. The first row supplies the column names. Output can be CSV/TSV, JSONL, or Excel, and compressed input works too.
- `Htb.Read<T>().ToList(stream)` reads all records into a list. It sizes the list from the length of the stream, so it is faster and allocates less than `FromStream(stream).ToList()`.
- `HtbStreamReader.TryReadFixedBytes` and `HtbStreamWriter.GetFixedBytes`, which source-generated binders use to read and write neighboring numbers, booleans, and dates together. Application code does not need to call them.
- `IHtbBinder<T>.ReadFixedSizeRecords`, which source-generated binders use to create many records in one call when all their values are numbers, booleans, dates, or GUIDs. It has a default implementation, so existing binders keep working. Application code does not need to call it.
- `IHtbBinder<T>.TryReadRecord`, which source-generated binders use to read a whole HTB record in one call. It has a default implementation, so existing binders keep working. Application code does not need to call it.

### Performance

The largest gains are in async reads of files and in reads from a `Pipe` or network body. This table shows the effect of one change in this release, in milliseconds before and after it:

| Read | 1,000 rows | 10,000 rows | 200,000 rows |
|---|---:|---:|---:|
| CSV file into records: `Csv.Read<T>().FromFileAsync` | 1.43 → 1.20 | 5.6 → 4.2 | 129 → 101 |
| JSONL file into records: `FromFileAsync` | 3.2 → 1.9 | 25 → 14 | 513 → 269 |
| CSV rows from a `Pipe`: `Csv.ReadFromPipeReaderAsync` | 0.46 → 0.08 | 4.7 → 0.78 | 102 → 18 |
| CSV records from a `Pipe`: `Csv.Read<T>().FromPipeReaderAsync` | 0.73 → 0.43 | 8.1 → 4.6 | 178 → 96 |

These are medians on one Windows 11 computer with .NET 10 and four-column rows. The `Pipe` was already filled, in 4 KB segments. "Before" is the code just before that change, not 3.0.0, and the times were taken before its last small fixes. Do not add them to the percentages below, which measure other changes. Your results depend on your data and hardware.

- **CSV files and streams into records**: `FromFileAsync` and `FromStreamAsync` now read through a 128 KB buffer instead of 4 KB at a time, and no longer do async work for each record that is already in memory. Records from a live stream still arrive as soon as they are available. The first read in a process allocates about 120 KB more; later reads reuse the buffer.
- **CSV from a `Pipe` or network body**: the fast SIMD scanner now also runs when the data arrives in several segments. This does not speed up `PipeReader.Create(stream)` over your own file. There, a 64 KB buffer helps; see the performance tip in [PipeReader integration](docs/csv.md#63-pipereader-integration).
- **JSONL files and streams**: async reads now ask for up to 64 KB at a time instead of 4 KB.
- **JSONL records with `[GenerateBinder]`**: generated code now reads and writes common lines itself, also when you pass a `JsonTypeInfo<T>` or plain `JsonSerializerOptions`. Unusual input and custom serializer settings still go through `System.Text.Json`, and the results are the same. Rebuild your project to get the new generated code.
- **JSONL text**: long text, and text with characters that JSON or the default encoder escapes, is now written with vector code. The output is the same. Reading whole numbers and short records asynchronously also takes less work per record.
- **JSONL records without `[GenerateBinder]`**: once a type has been used for 10,000 records in a process, HeroParser compiles code for it in the background and uses that instead of `System.Text.Json`, with the same results. It covers nested objects, lists, dictionaries with text keys, enums, records with constructor parameters (.NET 9 and later), and the common serializer options. Programs that read one small file, and Native AOT, work as before.
- **JSONL memory use**: reading or writing records with `[GenerateBinder]` now allocates only the records and their strings, plus a fixed 200 to 1,600 bytes per call. Before, `FromText`, `DeserializeRecords`, and `WriteToText` made a second copy of the whole text, and checking `[Validate]` rules allocated for every record.
- **JSONL output**: records written to a file or text, or from an in-memory collection, are now combined into larger writes instead of one write per record. Records from a lazy source to your own stream are still written one by one.

Reading and writing CSV records with `[GenerateBinder]` is also faster, most of all for records with dates and for writes with the default options:

- **Dates**: fixed-width numeric formats such as `yyyy-MM-dd`, `dd/MM/yyyy`, or `yyyy-MM-dd HH:mm:ss` are now read and written without the general .NET date parser. This is the largest part of the read gain.
- **Reading**: a row without quotes is now searched for them once, not once for each field. Short integers, decimals, and ASCII text take shorter paths, and synchronous reads of files and streams load the data into a reused buffer instead of a new array for each read.
- **Writing**: the generated writer now also runs with the default options. Before, it ran only with `ValidationMode.Lenient`, and the default boxed every value. It also runs with `[Validate]` rules, `OnError`, `WithNullValue`, `WithNumberFormat`, and `AlwaysQuote`; only records with a format on an enum still use the slower way. Plain numbers and ISO dates are searched for characters that need quotes only if the delimiter or other options make that necessary. Async writes build each row without async calls and only write the full buffer asynchronously.

- **Whole rows**: generated code now reads and writes a whole row in one step when its values allow it, and writes arrays and lists many records at a time. `FromFileAsync` and `FromStreamAsync` read rows this way too. This helps most with text columns, quoted text, text outside ASCII such as Chinese, and records with few columns. Recompile your project to get it.
- **Numbers**: integers, decimals, and floating-point numbers of any usual length are read with vector instructions, on ARM64 too, and decimals and doubles are written without the general .NET formatter. Generated code reads dates such as `2026-12-31` from two registers, with or without a format. The values and the text stay the same.
- **Memory**: reading records allocates nothing for each row except the records and their strings. Writing them allocates nothing for each row, to files, streams, and text, sync or async. Exceptions are enums with a format, custom types that can only be formatted as strings, byte arrays, and writes that leave out empty columns.

Reading CSV rows and columns directly is faster too, from UTF-8 and UTF-16: the scanner now handles most rows, with or without quotes, in one loop without calls, and CPUs without AVX and ARM64 look at 64 characters at a time as well. This also corrects a slowdown that came after 2.9.1, when the JIT compiler no longer inlined the code that steps to the next row.

Reading and writing fixed-width records with `[GenerateBinder]` is faster too, with the default options most of all:

- **Decimals and dates**: plain decimals such as `-1234.50` and fixed-width numeric date formats are read and written without the general .NET parsers and formatters.
- **Writing**: the generated writer now also runs with the default options, as for CSV, and with `[Validate]` rules and `OnError`.
- **Memory**: reading and writing records now allocates only the records, their strings, the list or text that is returned, and a small amount for each call that does not grow with the number of rows. `ToFileAsync` allocates a little more for larger files. With `[Validate]`, rules on dates, nullable numbers, and number types other than `int`, `long`, `double`, and `decimal` still allocate once per value.
- **Async writes**: `ToStreamAsync`, `ToFileAsync`, and `FixedWidth.WriteTo...Async` no longer block on the output while they write, so they also work with streams that refuse synchronous writes, such as ASP.NET Core response bodies.
- **Large and long-text files**: `FromFile`, `FromStream`, and `ForEachFromFile` decode a small block at a time instead of the whole text, so large files need less memory. `ForEachFromFile` therefore keeps the file open while it calls your code.
- **Async reads**: `FromFileAsync` and `FromStreamAsync` ask for up to 64 KB at a time instead of 16 KB.
- **Rows from UTF-8**: line ends are now found with SIMD.
- **Numbers**: with the invariant culture, doubles are read and written without the general .NET parser and formatter, with the same results. Whole numbers in right-aligned columns are written straight into place.

HTB is faster too. The file format is unchanged. Rebuild your app so the source generator runs again:

- **HTB records**: reading types with `[GenerateBinder]` takes less time when the file has the same columns as the record, and so does writing them, to a stream or with `Htb.WriteToBytes`. Text longer than 32 bytes and text with accented or Chinese characters is decoded faster too, for every record type. Long text takes less time still, and `Htb.WriteToBytes` no longer copies its output while it grows.
- **HTB memory**: reads and writes now allocate the records, their strings, and the result, plus a small amount for each call that barely depends on the number of rows. Before, output to a byte array or `MemoryStream` was copied several times while it grew, types without `[GenerateBinder]` boxed every value, and converting between CSV and HTB created a string for every text field.

Reading and writing Excel records with `[GenerateBinder]` is faster too, and allocates far less:

- **Reading**: worksheets are read directly from UTF-8, without creating a string for each cell. Beyond the records, their list, and one string for each distinct text, a read allocates only a small fixed amount. Repeated texts share one string instance.
- **Writing**: a write allocates a small fixed amount for any number of rows, apart from your own stream. Files are written with a compressor made for worksheets, which knows where one row repeats the previous one. The file size depends on the data: in three tests, files became 16% and 7% smaller and 4% larger.

Earlier changes in this release, as less time than the code before each change, from the project's CI benchmarks on .NET 10:

- `Csv.CreateAsyncStreamReader`: about 14% to 37% from cheaper per-row work. When reading files, a larger default buffer saved a further 2% to 11%.
- `Csv.ReadFromPipeReaderAsync`: about 9% to 15% from avoiding a copy of each row, plus smaller improvements that varied between runs.
- `FixedWidth.ReadFromPipeReaderAsync`: about 19% to 28%.

### Changed
- `Csv.CreateAsyncStreamReader` now starts with a 128 KiB buffer instead of 16 KiB. Pass `bufferSize` to choose another size, for example if you keep many readers open. The default is compiled into your code, so rebuild your app to get the new one.
- `Csv.Read<T>().FromFileAsync` and `FromStreamAsync` with `WithMaxRowSize(null)` now limit a single row to 128 MB, like the other CSV streaming readers. Before, there was no limit.
- `heroparser schema` now accepts up to 16,384 columns instead of 100.
- Excel files: text that looks like a number, such as a formatted `decimal`, is now stored in its cell as inline text instead of in the shared string table. It is still a text cell.
- Reading Excel records throws an `ExcelException` for a row with more than 256 MB of text. A small file can otherwise fill the memory by pointing thousands of cells at one long shared string.

### Fixed
- HTB reads with `OnError` no longer keep retrying when the stream itself keeps failing, for example after a lost connection. They now throw the exception of the stream. Before, they could return the last records again and retried up to the row limit, or forever without one.
- HTB now fills records that are structs in every case. Before, all their properties silently kept their default values.
- Reading HTB with `OnError` or lenient validation now continues with the next record after skipping one with an invalid value, or one whose constructor or property setter throws. Before, it continued in the middle of the skipped record, so later records could fail or contain wrong values.
- `[Validate]` with `MinLength` or `MaxLength` on a `float[]` property of a `[GenerateBinder]` type now compiles, and HTB reads check the array length. Before, the generated HTB binder failed with CS8121.
- `Jsonl.Read<T>().FromFile(path)` now closes the file after the last record, even if you never dispose the reader. The same goes for a stream opened with `leaveOpen: false`.
- JSONL stream reads now accept a line of exactly the maximum size when it ends with a carriage return and line feed.
- `heroparser convert` from CSV/TSV to JSONL now accepts line breaks inside quoted fields and up to 16,384 columns instead of 100, and no longer stops at 100,000 rows. A single row can be at most 512 KiB. The library's `CsvToJsonlOptions` defaults are unchanged.
- `heroparser convert` now keeps an existing output file if the conversion fails, instead of leaving it damaged. This fixes CSV/TSV to JSONL, JSONL to CSV/TSV, and Excel to CSV or JSONL; the other conversions already did this.
- `Csv.CreateAsyncStreamReader` no longer returns extra rows when a comment character is set and a read ends inside a comment line.
- Multi-schema CSV streaming reads (`Csv.Read().WithMultiSchema()` with a file or stream) no longer return part of a comment line as a record, or fail on it, when a read ends inside that comment.
- `Csv.Write<T>()` with `ValidationMode.Lenient` and `[GenerateBinder]` no longer ignores `WithMap`, `WithNullValue`, `WithNumberFormat`, `OnError`, and enum formats.
- `FixedWidth.Write<T>()` with `ValidationMode.Lenient` and `[GenerateBinder]` no longer ignores `WithMap`, `OnError`, and enum formats. A record that fails there no longer leaves its first fields in the output.
- Excel rows written with an outline level (`XlsxWriter.SheetWriter.StartRow(row, outlineLevel)`) no longer produce a file that Excel cannot open.
- Excel reading no longer drops cell text stored in XML CDATA sections.
- `decimal` properties of `[GenerateBinder]` types now accept Excel numbers in scientific notation, which is how Excel stores small ones such as `1E-05`.
- `SourceLineNumber` is no longer one too low after a quoted field with two carriage returns in a row. This happened only at some positions in the data.

### Upgrade notes
- **`[GenerateBinder]` needs C# compiler 5.9 or later**, as in 3.0.0. .NET SDK 10.0.403 and 11.0.100 work. Older SDKs such as 10.0.116 skip the source generator with warning `CS9057`, and reading then fails with `No byte binder found`. This applies to the SDK you build with, not the .NET version you target.
- **.NET 8 and .NET 9 apps should stay on `System.Text.Json` 10.0.x** if they reference it directly. Version 11 has no build for these targets, and the fallback build does not support `DateOnly` and `TimeOnly`. In JSONL, such values can be written in the wrong format without an error, and reading them without `[GenerateBinder]` fails.
- **On Linux and macOS, new files from `heroparser convert` are readable and writable only by their owner.** This is new for CSV/TSV to JSONL, JSONL to CSV/TSV, and Excel to CSV or JSONL; the other conversions already worked this way. An existing file keeps its permissions. Run `chmod` if other users need access.
- **The native CLI download is larger** because it includes the MCP server: the linux-x64 binary grows from 10.4 MB to 17.1 MB.

### Dependencies
- The NuGet packages have the same dependencies as in 3.0.0, except that `System.IO.Pipelines` moves to 10.0.16 on .NET 8 and .NET 9.
- The CLI now includes `ModelContextProtocol.Core` on .NET 10 and later, for the MCP server. The HeroParser library does not use it.
- Updated build, test, benchmark, and browser demo dependencies, including fixes for known vulnerabilities in development-only packages.

### Build and CI
- Agent guidance now lives in `AGENTS.md`, reorganized by topic; `CLAUDE.md` is a short pointer that imports it, and `check-docs.ts` enforces the new direction. API examples that duplicated `docs/` were replaced by an API map. The skills, the performance review agent and the workflow README point at `AGENTS.md`; `check-ci-ready` also runs the console tests and the docs example compile; the Claude Code session hook installs the .NET 11 SDK.
- Pull requests now test the npm package and run a browser smoke test of the demo.
- CI now runs the MCP server in the native CLI on Linux and macOS.

## [3.0.0] - 2026-12-07

### Breaking Changes
- **Unified `leaveOpen = true` stream ownership defaults**: Changed `FromStream` / `FromStreamAsync` / `ToStream` / `ToStreamAsync` / `CreateDataReader(Stream)` defaults from `false` to `true` across `HtbRecordReaderBuilder<T>`, `HtbRecordWriterBuilder<T>`, and `CsvMultiSchemaReaderBuilder`, and added `bool leaveOpen = true` to `Excel.CreateDataReader(Stream, ...)`, `ExcelRecordReaderBuilder<T>.FromStream*`, `ExcelRowReaderBuilder.FromStream`, `ExcelAllSheetsBuilder<T>.FromStream`, and `ExcelMultiSheetBuilder.FromStream`.
- **Unified row-limit fluent method name (`WithMaxRows`)**: Renamed `WithMaxRecords` (`FixedWidthReaderBuilder`) and `WithMaxRowCount` (`CsvMultiSchemaReaderBuilder`, `CsvWriterBuilder`, `FixedWidthWriterBuilder`, `ExcelWriterBuilder`, `JsonlRecordReaderBuilder`, `JsonlWriterBuilder`, `HtbRecordReaderBuilder`, `HtbRecordWriterBuilder`) to `WithMaxRows`.
- **Unified async writer return types, cancellation naming, and overloads**: Standardized `Excel` and `Htb` async writers onto `ValueTask` / `ValueTask<byte[]>` and renamed `CancellationToken ct` parameters on `Excel.Write*` / `ExcelWriterBuilder<T>` to `cancellationToken`; routed `CsvWriterBuilder<T>.ToFileAsync` / `ToStreamAsync` through `CsvAsyncStreamWriter`; and removed redundant `ToStreamAsyncStreaming`, `ToFileFromEnumerableAsync`, `ToStreamFromEnumerableAsync`, `WriteEnumerableToFileAsync`, and `WriteEnumerableToStreamAsync` methods in favor of overloaded `ToFileAsync` / `ToStreamAsync` / `WriteToFileAsync` / `WriteToStreamAsync`.
- **Unified static serialization names**: Removed duplicate `SerializeRecords<T>` aliases on `Csv`, `FixedWidth`, and `Jsonl` (keep `WriteToText<T>`); renamed `Excel.SerializeRecords<T>` / `SerializeRecordsAsync<T>` to `Excel.WriteToBytes<T>` / `WriteToBytesAsync<T>`; and added symmetric `Htb.WriteToBytes*`, `Htb.WriteToFile*`, `Htb.WriteToStream*`, and `HtbRecordWriterBuilder<T>.ToBytes*` helpers.
- **Destination-first `WriteFromDataReader*` argument order & header option cleanup**: Reordered `WriteFromDataReader` / `WriteFromDataReaderAsync` parameters across `Csv`, `FixedWidth`, `Excel`, `Jsonl`, and `Htb` so destination (`Stream` / `TextWriter`) always precedes `IDataReader` / `DbDataReader`; removed redundant `bool writeHeader` parameters on `Csv.WriteFromDataReader*` and `FixedWidth.WriteFromDataReader*` in favor of `CsvWriteOptions.WriteHeader` (default `true`) and `FixedWidthWriteOptions.WriteHeader` (default `false`); converted `Excel.WriteFromDataReaderAsync` / `WriteFromDataReaderToFileAsync` to return `ValueTask`; and added `Excel.WriteFromDataReaderToBytesAsync` and `Htb.WriteFromDataReaderToBytesAsync`.
- **Format-agnostic `HeroParser.Mapping` (`TabularMap`) abstraction**: Replaced `ICsvReadMapSource<T>`, `ICsvWriteMapSource<T>`, `CsvColumnBuilder`, and `InlineCsvMapWrapper<T>` with `ITabularReadMapSource<T>`, `ITabularWriteMapSource<T>`, `TabularColumnBuilder`, `TabularRecordDescriptor<T>`, `TabularWriteColumn<T>`, `TabularPropertyValidation`, and `TabularMap<T>` shared cleanly by CSV and Excel (`CsvMap<T>` inherits `TabularMap<T>`).
- **AOT-safe JSONL fluent builders (`JsonlAotRecordReaderBuilder<T>` / `JsonlAotWriterBuilder<T>`)**: Changed `WithTypeInfo(JsonTypeInfo<T>)` on `JsonlRecordReaderBuilder<T>` and `JsonlWriterBuilder<T>` to return dedicated `JsonlAotRecordReaderBuilder<T>` / `JsonlAotWriterBuilder<T>` builders with zero `[RequiresUnreferencedCode]` / `[RequiresDynamicCode]` attributes, and added direct `Jsonl.Read(JsonTypeInfo<T>)` and `Jsonl.Write(JsonTypeInfo<T>)` entry points.
- **Removed CSV `out byte[]` parameters**: Removed `out byte[] textBytes` / `out byte[] fileBytes` / `out byte[] streamBytes` parameters from `Csv.ReadFromText`, `Csv.ReadFromFile`, `Csv.ReadFromStream`, `Csv.DeserializeRecords<T>`, `CsvRowReaderBuilder`, and `CsvRecordReaderBuilder<T>`; unified `CsvRecordReaderBuilder<T>.FromFile` and `FromStream` across `[GenerateBinder]` and fluent `TabularMap<T>` configurations; and added `FromUtf8Span(ReadOnlySpan<byte>)` on both CSV builders for direct UTF-8 span SIMD parsing.
- **Converter symmetry & `ValueTask` async converters**: Standardized `CsvToHtbConverter.ConvertAsync`, `HtbToCsvConverter.ConvertAsync`, `Htb.ConvertFromCsvAsync`, and `Htb.ConvertToCsvAsync` onto `ValueTask`; and added `ConvertFile`, `ConvertAsync` (`ValueTask`, `leaveOpen: true`), and `ConvertFileAsync` (`ValueTask`) with transparent `.gz`/`.br`/`.zst` compression to `CsvToFixedWidthConverter` and `FixedWidthToCsvConverter`.
- **`heroparser@3.0.0` npm options-object API**: Updated `readExcel`, `writeExcel`, `writeExcelMultiSheet`, and `writeJsonl` in the `heroparser` npm package (`index.js` / `index.d.ts`) from positional arguments to structured options objects (`ExcelReadOptions`, `ExcelWriteOptions`, `ExcelMultiSheetWriteOptions`, `JsonlWriteOptions`).

### Added
- **Non-generic AOT-safe fluent `Format.Write()` DataReader builders**: Added `ToStream`/`ToFile`/`ToText`/`ToBytes` and async `ValueTask` terminals for `IDataReader` / `DbDataReader` on `Csv.Write()`, `FixedWidth.Write()`, `Excel.Write()`, `Jsonl.Write()`, and `Htb.Write()`, plus `WithHeader()` / `WithoutHeader()` on `FixedWidthWriterBuilder<T>` and `FixedWidthWriterBuilder`.
- **Automatic schema-inferred CSV-to-HTB conversion overloads**: Added schema-less `CsvToHtbConverter.Convert`, `ConvertFile`, `ConvertAsync`, and `Htb.ConvertFromCsv` / `Htb.ConvertFromCsvAsync` overloads that infer types automatically for headered CSV inputs and use positional `String` columns when `HasHeaderRow = false`.
- **Migration documentation**: Added the [v3.0 Migration Guide](docs/migrating-to-v3.md) and streamlined `README.md`.

### Changed
- **Modular architecture decomposition across generators, core readers/writers, CLI, and WASM**: Decomposed oversized source files (no `src/**/*.cs` file exceeds 1,000 lines; LF endings enforced via `.gitattributes`) and extracted independently unit-tested domain components including `PrimitiveParseDescriptor`, `SpanValidationCodeEmitter`, `CsvColumnTypeTracker`, `FixedWidthFieldConverterFactory`, `CsvEmptyColumnScanner`, `XlsxJsonCellWriter`, `XlsxStylesheetWriter`, `EncodingBomSniffer`, `CliFileFormat`, `AtomicFileWriter`, `NonEmptyGZipWriteStream`, and `WasmFixedWidthSpecResolver`.

### Fixed
- **`CsvAsyncStreamWriter` encoding preamble**: Emits `encoding.Preamble` (e.g., UTF-16 BOM) once on the first async flush without heap allocations, matching synchronous `StreamWriter` behavior when using `.WithEncoding(...)`.
- **CSV dialect propagation in HTB schema inference & delimiter detection**: Propagated `Quote`, `EscapeCharacter`, and `AllowNewlinesInsideQuotes` from `CsvToHtbOptions` into `CsvSchemaInferenceOptions` and `CsvDelimiterDetector` so schema-less CSV-to-HTB conversion and delimiter auto-detection honor non-default CSV dialects (#245).
- **Exact-width fixed-width header/field writing**: Fixed `FixedWidthRecordWriter` overflow check (`value.Length > width`) so headers and fields whose length equals the configured column width are no longer rejected when `OverflowBehavior.Throw` is set (#245).

## [2.10.0] - 2026-12-02

### Added
- **ARM64 & Portable `Vector128` SIMD Scanner**: Added ARM64 `AdvSimd` (NEON) and portable 128-bit `Vector128` support to `CsvRowBatchScanner`, paired with a branchless 6-step software prefix-XOR quote mask fallback when `PCLMULQDQ` is unavailable.
- **NativeAOT-Safe `IDataReader` / `DbDataReader` Support Across Formats**: Added reflection-free `Csv.WriteFromDataReader*`, `Excel.WriteFromDataReader*`, `FixedWidth.WriteFromDataReader*`, `Jsonl.WriteFromDataReader*`, `Htb.CreateDataReader`, and `Htb.WriteFromDataReader*` sync and async streaming APIs.
- **Transparent `.gz`, `.br`, and `.zst`/`.zstd` File Compression**: Added automatic GZip (`.gz`), Brotli (`.br`), and Zstandard (`.zst`/`.zstd` on .NET 11+ using built-in `ZstandardStream`, with zero external dependencies) compression and decompression across CSV (including row & multi-schema readers), Fixed-Width, JSONL, HTB, schema inference, file validation, converters, and the CLI by file extension. The buffered file readers (`Csv.ReadFromFile`, Fixed-Width file reads) enforce `MaxInputSize` against the decompressed size; `CsvToHtbConverter.ConvertFile` reads the whole decompressed file into memory, as it already did for an uncompressed file.
- **JSONL Writer Overload Parity**: Added `IEnumerable<T>` async (`ToFileAsync` / `ToStreamAsync`) and AOT-safe `JsonTypeInfo<T>` static facade overloads (`SerializeRecords`, `WriteToFile*`, `WriteToStream*`) to match the CSV and Fixed-Width writer surfaces.
- **Expanded CLI `convert` Matrix**: Added streaming conversions for CSV/TSV ↔ `.htb`, CSV/TSV → `.xlsx`, JSONL → `.xlsx`, and transparent `.gz`/`.br`/`.zst` inputs/outputs in `heroparser convert`.
- **Excel Worksheet Discovery**: Added `Excel.GetSheetNames(string)` and `Excel.GetSheetNames(Stream)` returning worksheet names in workbook order.
- **Expanded WebAssembly / npm Capabilities & 6-Tab Browser Demo**: Exposed `validateCsv`, `inferCsvSchema` (with `distinguishTemporalTypes`), `repairLlmCsv`, `convertCsvToJsonl`, `readJsonl`, `writeJsonl`, `convertJsonlToCsv`, `convertCsvToFixedWidth`, `convertFixedWidthToCsv` (plus alignment and `padChar` support in `readFixedWidth`/`writeFixedWidth`), `getExcelSheetNames`, `writeExcelMultiSheet`, and `convertCsvToHtb`/`inspectHtb`/`convertHtbToCsv` in `HeroParser.Wasm` and the `heroparser` npm package, and upgraded `browser-demo` to cover CSV, Fixed-Width, Excel (.xlsx), JSONL, HTB Binary, and AI Copilot (WebGPU).
- **Comprehensive Extended .NET Type Support Across All Formats**: Filled missing runtime/fluent-map/generator/writer gaps for `DateTimeOffset`, `uint`, `ulong`, `ushort`, and `sbyte`; added built-in support for `TimeSpan` (including `TimeSpanFormat` / `.WithTimeSpanFormat(...)`), `char`, `Half`, `Int128`, `UInt128`, `BigInteger`, `Uri`, and `byte[]` (Base64 in CSV, Fixed-Width, Excel, and JSONL; raw binary in HTB with `HtbDataReader.GetBytes` and new `HtbDataType` tags `11..27`) across source generators, fluent maps, reflection binders, column APIs, DataReaders, and `Range` validation; added generic `ISpanParsable<T>`/`IUtf8SpanParsable<T>` parsing and `ISpanFormattable`/`IFormattable` formatting across CSV, Fixed-Width, and JSONL; and added opt-in `CsvSchemaInferenceOptions.DistinguishTemporalTypes` to differentiate `DateOnly`, `TimeOnly`, `DateTimeOffset`, and `TimeSpan`.
- **Low/Zero-Allocation Memory Regression Suite**: Added allocation-budget regression tests across span parsing, record binders, async streaming, compression, and `DataReader` export (`tests/HeroParser.Tests/Memory/`), plus source-code hygiene tests (`CodeHygieneTests`) enforcing zero `#region` directives.

### Changed
- **Architecture Consolidation & Zero-Allocation Hardening**: Eliminated all internal static utility classes (`GeneratorHelpers`, `ConsoleUtils`, `Terminal`, `WriteValidationRunner`, `CultureNumberParser`, etc.) across `HeroParser`, `HeroParser.Generators`, `HeroParser.Cli`, and `HeroParser.Console` in favor of cohesive domain structs/classes (`TypeMetadata`, `RecordTypeTarget`, `SymbolAttributes`, `ParsedPropertyAttributes`, `ParsedValidationRules`, `CSharpLiterals`, `SourceBuilder`, `WritePropertyValidation`, `CliConsole`, etc.); removed all `#region`/`#endregion` directives; upgraded `JsonlRecordBinderGenerator` with `float[]` (`ArrayPool<float>` staging), `[Parse(Format)]`, `[Validate]`, extended CLR types, and stackalloc UTF-8 span decoding via `Utf8JsonReader`; eliminated per-row `object?[]` boxing allocations in `HtbDataReader`; and eliminated temporary byte/string allocations across `HtbStreamReader.ReadBigInteger`, `CsvStreamWriter`/`CsvAsyncStreamWriter`, `ExcelRecordWriter`, generated Excel cell formatters, and non-boxing `DataReaderColumnPlan` exports across all five formats.
- **Direct Span Formatting in `CsvAsyncStreamWriter`**: Eliminated intermediate `stackalloc` and buffer copies for `ISpanFormattable` fields by formatting directly into the async writer buffer while preserving `MaxFieldSize`, culture-aware quoting, and injection protection.
- **Zero-Copy O(1) Low-Allocation `PipeReader` Streaming Across CSV, Fixed-Width, and JSONL**: `Csv.ReadFromPipeReaderAsync`, `FixedWidth.ReadFromPipeReaderAsync` (and `FixedWidth.Read().FromPipeReaderAsync`), and `Jsonl.ReadLinesAsync` / async JSONL `PipeReader` readers now borrow the active pipe segment directly for single-segment rows/lines (falling back to a reusable pooled buffer only when a row or line straddles pipe segments) instead of allocating and copying a new `byte[]` per row/line. Yielded `CsvPipeRow`, `FixedWidthPipeRow`, and `JsonlLine` values borrow the underlying buffer and remain valid only until the next `MoveNextAsync()` call or enumerator disposal; call `CsvPipeRow.Clone()`, `FixedWidthPipeRow.Clone()`, or `JsonlLine.Clone()` when retaining rows/lines across iterations.
- **Incremental Fixed-Width Typed Async Streaming**: `FixedWidth.DeserializeRecordsAsync<T>(string|Stream)` and `FixedWidth.Read<T>().FromFileAsync` / `FromStreamAsync` now stream incrementally via `FixedWidthAsyncStreamReader` instead of buffering the full file or stream into memory.
- **File writers choose compression by extension**: a path-based writer whose path ends in `.gz` or `.br` now writes compressed bytes instead of plain text. On net8.0–net10.0, a `.zst`/`.zstd` path now throws `PlatformNotSupportedException`, because Zstandard needs .NET 11.
- **`HtbToCsvConverter` writes round-trip date and time text**: `DateTime` columns are written in ISO 8601 (`O`, e.g. `2024-01-15T10:30:00.0000000`) instead of the invariant short form (`01/15/2024 10:30:00`), so fractional seconds survive. `TimeOnly`, `DateOnly` and `TimeSpan` use `O` / `O` / `c`.
- **HTB writes more property types**: `short`, `byte`, `uint`, `ulong`, `DateTimeOffset`, `TimeSpan`, `char`, `Uri`, `byte[]` and other properties that 2.9.x silently left out of an HTB file are now written as columns. 2.10.0 reads files written by 2.9.x, but HeroParser 2.9.x and earlier cannot open a 2.10.0 file that contains these columns ("Invalid or unsupported column data type").
- **Excel: `long`/`ulong` beyond ±2^53 are written as text cells** instead of numbers, so they keep every digit.

### Fixed
- **Async & Pre-Read `JsonlDataReader` Behavior**: Added lazy first-row peeking so `HasRows` and `FieldCount`/schema metadata are accurate before calling `Read()`, implemented true async line reading in `JsonlLineReader`, ensured peeked JSON documents are disposed, and enforced `EnsureNotClosed` / `ValidateOrdinal` guards.
- **Non-Seekable `.csv.gz` Preamble Skipping**: Updated `CsvValidator.ValidateFileAsync` to skip `SkipRows` without accessing `Stream.Position` on non-seekable streams such as gzip inputs.
- **WASM JSON Writer Type Handling**: Updated `writeCsv`, `writeFixedWidth`, and `writeExcel` in `HeroParser.Wasm` to serialize mixed JSON numbers, booleans, arrays, and nulls directly via `JsonDocument`.
- **Parse-error messages repeated the field value.** A value that failed to convert in a `[GenerateBinder]` CSV or Excel record read produced `Row 3, Column 2: Failed to parse 'Amount' at row 3, column 2. Value: 'twelve' Value: 'twelve'`; with a fluent `CsvMap` the value was also put into the message untruncated (a 5,000-character field gave a 5,170-character message). The message is now `Row 3, Column 2: Failed to parse column 'Amount'. Value: 'twelve'` (fluent maps: `Failed to parse property 'Amount'.`), with the value stated once and truncated to 100 characters as `CsvException.FieldValue` already was. `Row`, `Column` and `FieldValue` are unchanged.
- **Negative decimals failed under fa-IR, ar-SA and he-IL.** These cultures write the negative sign as a minus with bidirectional marks, so `decimal`, `double` and `float` columns read with `WithCulture("he-IL")` rejected `-1.5` while `int` columns accepted `-1`, and `Excel.Read<T>().WithCulture(...)` could not read negative non-integer numeric cells. CSV (generated binders, fluent `CsvMap`) and Excel reads now also accept the ASCII `-` for these cultures; the culture's own sign still parses, and the fallback runs only after a parse fails.
- **Fixed-Width: negative numbers failed under fa-IR, ar-SA and he-IL.** With `FixedWidth.Read<T>().WithCulture(...)` for these cultures, `[GenerateBinder]` and attribute-only records rejected the ASCII `-` in every numeric column (`-2` as `int`, `-1.5` as `decimal`), from text and from UTF-8 streams. Fixed-Width reads now accept it the same way as CSV and Excel; the culture's own sign still parses.
- **Range validation skipped negative values under fa-IR, ar-SA and he-IL.** After the fixes above, a fluent `CsvMap` / `FixedWidthMap` column with `.Range(0, 100)` bound `-5` but never range-checked it, because the check parsed only the culture's own sign; the row was accepted. The read-side range check and the writers' check on string properties now read the ASCII `-` the same way the binders do.
- **HTB: an empty or non-numeric text value failed a range-validated read.** `Htb.Read<T>()` threw a raw `FormatException` (not `HtbException`, so Lenient mode did not skip the record either) when a `string` property with `[Validate(RangeMin/RangeMax)]` held `""`, whitespace or text such as `n/a`. Such a value is now not range-checked, as in the CSV, Fixed-Width and write-side validation; numeric text is still checked in invariant notation.

### Dependencies
- Browser demo: `vue` `3.6.0-rc.14` → `3.6.0-rc.16`, `vite-plus` `1.5.0` → `1.7.0`, `@vitejs/plugin-vue` `6.0.10` → `6.0.11`, `playwright` `1.64.1` → `1.65.1`; `onnxruntime-web` stays pinned at `1.20.1` and `typescript` stays on `~6.0.3`.
- Benchmarks: `CsvHelper` 34.0.0 → 34.1.0 (comparison benchmarks only; not a dependency of any shipped package).

## [2.9.1] - 2026-11-16

Patch release introducing `TabularDataReader`, zero-allocation UTF-8 column/generator parsing, CSV SIMD and streaming throughput improvements, internal structural consolidation, and culture-aware numeric Excel cell binding.

### Added
- **`TabularDataReader` base class:** added `public abstract class TabularDataReader : DbDataReader` with a `private protected` constructor as the common base for `CsvDataReader`, `FixedWidthDataReader`, and `ExcelDataReader`, preserving all existing public APIs and format-specific exception behavior.

### Fixed
- **Excel typed reading with a non-invariant culture read numeric cells wrongly.** `.xlsx` stores numeric cells in invariant notation, but `Excel.Read<T>().WithCulture(...)` (including `AllSheets()` and `FromStreamAsync`) parsed them with that culture: under de-DE `1234.5` bound as `12345`, under fr-FR and sv-SE the cell failed to parse. Numeric data cells now have their decimal point replaced by the culture's separator before binding (textual, so stored digits are kept); header names and text cells are unchanged.

### Performance
- **CSV SIMD & streaming throughput:** removed redundant scalar quote fallbacks in `CsvRowBatchScanner` (relying on CLMUL `PrefixXor`), avoided unnecessary mask extractions on quote-free chunks, switched AVX-512 UTF-16 packing to `vpmovuswb` (`Avx512BW.ConvertToVector256ByteWithSaturation`), eliminated redundant `PooledColumnEnds` allocations across `CsvRowReader`/`CsvAsyncStreamReader`/`CsvPipeSequenceReader`, added synchronous fast paths to `CsvAsyncStreamReader.MoveNextAsync`, unified `CsvColumn.UnquoteToString` on `CsvPipeColumnText`, and vectorized short/tail quoting analysis and pooled buffer handling in `CsvWriterQuoting`/`CsvStreamWriter`/`CsvAsyncStreamWriter`. Enabled `<Features>runtime-async=on</Features>` on `net11.0`.
- **Zero-allocation UTF-8 parsing:** unified UTF-8 span parsing across `CsvColumn<T>` (`TryParseDecimal`, `TryParseDouble`, `TryParseSingle`, `Parse<T>`, `TryParse<T>`, `DateTime`/`DateOnly`/`TimeOnly`/`Enum`), `FixedWidthByteSpanColumn`, and CSV source-generated byte binders via internal `Utf8SpanParser`.

### Changed
- **Internal structural consolidation:** consolidated source-generator attribute/validation/accessor helpers, `CsvStreamWriter`/`CsvAsyncStreamWriter` span-formattable writing and `CsvWriterQuoting` injection checks, and record writer validation/accessor compilation (`WritePropertyValidation.FromAttribute` and internal `PropertyAccessorCompiler`), while quarantining `FixedWidthUtf8BindingHelper` (`EditorBrowsableState.Never`) for generated-code compatibility only.

### Build and CI
- Declared the `github-pages` environment on the benchmark deployment workflow (#203).

### Dependencies
- `System.IO.Pipelines`: `11.0.0` on `net11.0` (`10.0.15` remains on `net8.0`–`net10.0`); `Sep` `0.17.1` → `0.18.0` in benchmarks; `Microsoft.Diagnostics.Tracing.TraceEvent` `3.2.8` → `4.0.0` in `CsvPipeDiagnostics`.

## [2.9.0] - 2026-11-15

.NET 11 (`net11.0`) support on the .NET 11.0.100 GA SDK, culture-invariant formatting and validation across readers, writers, AI helpers, and source generators, and unquoted CSV header/value handling across schema inference, converters, DataReader, CLI, and WebAssembly.

### Added
- **`net11.0` target** for HeroParser, HeroParser.Console and HeroParser.Cli, alongside the existing `net8.0`, `net9.0` and `net10.0` targets. No target is removed.

### Fixed
- **Negative integer discriminators under some cultures:** `MapRecord<T>(int)` and the `[CsvGenerateDispatcher]` source generator (for `[CsvSchemaMapping(int, …)]`, under the culture the compiler runs under) formatted integer discriminators with the current culture. Cultures whose negative sign is U+2212 MINUS SIGN (for example sv-SE on ICU) turned `-1` into `−1`, so rows with `-1` in the data were never matched. They now format with the invariant culture, and `CsvSchemaMappingAttribute.Discriminator` reports `-1` as well; positive values were never affected. Under the same cultures, a `[CsvGenerateDispatcher(DiscriminatorColumn = …)]` dispatcher no longer emits `_discriminatorIndex = −1;`, which did not compile.
- Documentation examples that did not compile: the README's JSON chunker example; the Console guide's status (`ctx.Message`, `StartAsync` returns a value) and progress (`Value`/`MaxValue`) examples; HTB write `OnError` handlers (two parameters, `HtbSerializeErrorAction.SkipRow`) and the schema example; JSONL write `OnError` handlers (`RecordIndex`), the vector example (`row[3].Span`) and its usings; Excel's custom converter, multi-sheet and merge examples; Fixed-Width progress (`RecordsProcessed`), DataReader (`readerOptions:`) and streaming examples.
- CSV guide examples that documented APIs that do not exist or behave differently: `Csv.ParseRecords` (now `Csv.DeserializeRecords`), `RequireHeaders`/`DetectDuplicateHeaders`/`ValidateHeaders` (header checks are `Csv.Validate` with `RequiredHeaders`), `Csv.ReadFromFileAsync`, `ThrowIfAnyError` (strict mode throws from `ToList()`), `CsvReadOptions.Validate()`, `Csv.Read().WithOptions(...)`, `OnError` with one parameter and `DeserializeErrorAction.UseDefault`, the two-parameter converter, `WithProgress(..., intervalRows:)` on the writer, storing cloned rows in a `List`, and the generated dispatcher's `DispatchBytes`. `Csv.ReadFromFile`/`ReadFromStream` are now described as buffering the whole input (they did not stream), and an unmeasured "16-43% faster" claim was removed. The README's field-validation line no longer names `ThrowIfAnyError`.
- Each guide now lists the `using` directives its examples assume.
- README, the CSV guide, CLAUDE.md and the release-notes footer generated by `create-release.yml` claimed ARM NEON SIMD paths. The parser's SIMD paths are x86-only (AVX-512/AVX2 row scanning with PCLMULQDQ, AVX-512/AVX2/SSE2 writer quote analysis); ARM64 and WebAssembly use the scalar paths. The docs and the footer template now say so (published releases are unchanged).
- CLI: .NET error messages printed as resource keys (`Inspection failed: IO_FileExists_Name, <path>` when `--save-plan` named an existing file) in both the `dotnet tool` and the native binary, because the Release build set `UseSystemResourceKeys`. The switch is removed, so the CLI prints `The file '<path>' already exists.`; the native linux-x64 binary grows by about 37 KB (0.5%).
- `SchemaMetadata.MapFromToolCall<T>` converted string arguments with the current culture, so under de-DE `"1.5"` bound as `15` (and `[Validate]` range checks saw `175` for `"1.75"`), and under fr-FR it threw. Tool-call arguments are machine-formatted, so string-to-number, enum and date conversions and the range checks now use the invariant culture.
- **AI context cards and LLM repair are culture-independent:** `GenerateContextCard`/`GenerateContextCardAsync` format row counts, ranges, averages and percentages with the invariant culture (under de-DE a range read `[1.500,25 to 2.500,75]`, and fr-FR inserted narrow no-break spaces); `LlmRepair.RepairText` finds the ```` ``` ```` fence ordinally, so an ignorable character such as a soft hyphen between backticks is no longer taken for a fence that drops the first line.
- **`[Validate]` range checks on write and HTB read ignore the current culture:** the CSV, Fixed-Width and Excel writers' Strict validation converted values with the current culture (under de-DE a string `"2.75"` read as 275 and failed `RangeMax = 100`; under fr-FR it was not checked at all) and rendered numbers for length and pattern rules the same way; they now use the writer's `Culture` (invariant by default), as the read side already did. HTB read validation uses the invariant culture.
- Fixed-width streaming: `FixedWidth.CreateAsyncStreamReader`, `FixedWidth.CreateDataReader` and the builder's `FromFileAsync`/`FromStreamAsync` threw `ArgumentOutOfRangeException` for `bufferSize: 0` or a value below -1, while the CSV streaming reader treats a non-positive size as its minimum buffer (4096); they now do the same. `FixedWidth.CreateAsyncStreamReader(path)` also closes the file it opened when reader construction fails, instead of leaving it open until finalization.
- **npm package (`heroparser`) write and Excel read:** `writeCsv` and `writeFixedWidth` returned the output before the writer was flushed, so small inputs came back as `""` and larger ones were truncated; they now return every row. `readExcel(bytes)` with `hasHeader` (the default) used the second row as the header and dropped the first data row; it now keys the records by the sheet's first row.
- **Validation messages use invariant numbers:** range messages from CSV/Fixed-Width read validation, `[Validate]` on write, HTB Strict read and `SchemaMetadata.MapFromToolCall` formatted numbers with the current culture, so under de-DE a message read "value 1234,5 exceeds maximum 100,5". Messages are fixed English text and now always use the invariant culture ("1234.5", "100.5"), as do the length messages for consistency; `ValidationError.RawValue` still carries the input as written.
- **Size and limit messages use invariant numbers:** errors for `MaxColumnCount`, `MaxInputSize`, `MaxRowSize`, the buffered-stream limit, JSONL `MaxLineSizeBytes`/`MaxRowCount`/`MaxOutputSize` and the Fixed-Width record limit grouped their numbers with the current culture (de-DE "1.048.576", fr-FR "1 048 576"); they now always read "1,048,576".
- **File handles on failed configuration:** `Csv.Read().WithMultiSchema()…FromFile(path)` / `FromFileAsync(path)`, `Htb.Read<T>().FromFile(path)` / `FromFileAsync(path)` and `Jsonl.Read<T>().FromFile(path)` (with or without a `JsonTypeInfo<T>`) left the file open until finalization when configuration validation failed after the file was opened (for example a missing `WithDiscriminator`, or `WithMaxRowCount(0)`); they now close it before the exception propagates. `Htb.Read<T>().FromStream(stream)` / `FromStreamAsync(stream)` with `leaveOpen: false` likewise dispose the stream they own when options are invalid. Valid configurations behave as before.
- **Source generators and the build machine's culture:** `[Validate(RangeMin/RangeMax)]` bounds were written into generated CSV, Fixed-Width and HTB binders, and into the generated LLM JSON schema, with the culture the compiler ran under. On a machine with a decimal comma (for example de-DE) a fractional bound such as `999.99` became `999,99m` and the project failed to compile; a culture whose negative sign is U+2212 broke negative bounds the same way, and the LLM schema stopped being valid JSON. The generators now format bounds and range messages with the invariant culture, and generated HTB binders convert values for range checks with the invariant culture.
- **Source-generated JSONL binders read `DateOnly`/`TimeOnly` with the invariant culture.** The generated code parsed these JSON strings with the current culture, so under a non-Gregorian culture such as th-TH (Thai Buddhist calendar) `"2024-01-15"` became 15 January 1481. They now read the same in every culture; for ISO values (what the JSONL writer emits) the result matches System.Text.Json and the non-generated path, which, unlike the generated binder, rejects non-ISO strings.
- **A `[GenerateBinder]` record with a `TimeZoneInfo` or `ReadOnlyMemory<char>` property no longer breaks the build.** The generators' shared support list accepted both types, but none of the CSV, Fixed-Width or JSONL generators emits a conversion for them: they fell through to string assignment (`new string(span)`, `reader.GetString()!`), so the generated files failed with CS0029/CS0023. Each generator now reports its existing unsupported-type warning (`HERO001` CSV, `HERO002` Fixed-Width, `HERO101` JSONL) and leaves the property out of the generated binder, like any other type it cannot convert. The CSV warning no longer lists `TimeZoneInfo` as supported.
- **`[GenerateBinder]` records with a nullable enum property (`MyEnum?`) now build.** The CSV, Fixed-Width and JSONL binder generators passed `MyEnum?` to `TryParseEnum<TEnum>` / `Enum.TryParse<TEnum>`, which needs a non-nullable enum, so the generated binders failed with CS0453. They now pass the underlying enum. Read behaviour follows each format's existing nullable rule: an empty field is `null`; an unparseable value is `null` in CSV and an error in Fixed-Width and JSONL.
- **`Csv.Validate` / `Csv.ValidateFileAsync` with quoted headers:** header names were taken from the raw CSV text, so a file whose header row is `"Name",Age` failed `RequiredHeaders = ["Name"]` with "Required header 'Name' is missing", and `CsvValidationResult.Headers` reported `"Name"` with its quotes. Headers are now read the way the readers read them, honouring `ParseOptions.Quote`, `EscapeCharacter` and `EnableQuotedFields`, on the string, span and file paths.
- **Quoted CSV fields in schema inference, CSV → Fixed-Width conversion and the CLI:** `Csv.InferSchema`, `Csv.InferSchemaFileAsync`, `Csv.InferSchemaAsync`, `CsvToFixedWidthConverter` and the CLI `profile` command (plus the rows the AI commands send) used a field's raw CSV text, so `"Gadget, large"` kept its quotes and `""` was not collapsed. They now use the unquoted value, as the readers, binders and the CSV → JSONL converter already did. Visible effects: inferred column names no longer carry quotes (the CLI `schema` command used to emit `[TabularMap(Name = "\"Product Name\"")]`, which never matched the header), a quoted number such as `"30"` now infers as an integer, `MaxLength` no longer counts the quotes, and a quoted empty field (`""`) counts as empty.
- `Csv.CreateDataReader` unquotes header names with the configured quote and escape characters, as it already did for field values. A quoted header such as `"Name"` was reported by `GetName`, `GetOrdinal` and `GetSchemaTable` with its quotes, so lookups by the plain name failed and bulk-copy column mappings did not match.
- **CSV → HTB conversion with quoted CSV:** `CsvToHtbConverter` (and `Htb.ConvertFromCsv`/`ConvertFromCsvAsync`) matched header names with their quotes, so a header row such as `"Id","Name"` mapped no column and every value was silently written as null; typed values in quotes (`"42"`) failed to parse; and string and vector values ignored `CsvToHtbOptions.Quote` and `EscapeCharacter`. Header names and string/vector values are now unquoted with the configured quote and escape characters, and typed values are parsed without their surrounding quotes.
- **CSV → HTB conversion, quoted empty typed values:** a quoted empty field (`""`) in a nullable typed column (number, boolean, date, GUID) failed with "Failed to parse column ... as Int32" instead of being written as null like an unquoted empty field, and in a non-nullable typed column it reported a parse failure rather than the empty value. It is now treated as empty on both the sync and async paths; a quoted empty `String` or `FloatArray` value is still an empty value, not null.
- **npm package `readCsv` with quoted CSV:** header names and values kept their quotes, so a header row `"Id","Name"` produced object keys that included the quote characters and a value `"Smith, ""J"""` came back verbatim. Header names and values (with or without `hasHeader`) are now unquoted, with doubled quotes collapsed to one.

### Build and CI
- Build, test and AOT-check every target with the .NET 11 SDK. `global.json` sets the floor to the .NET 11 GA SDK (`11.0.100`, released 2026-11-10) with `rollForward: latestFeature` and `allowPrerelease: false`, so builds can no longer fall back to a release candidate; CI installs the newest 11.0 SDK through setup-dotnet's `11.0.x` channel resolution. GitHub's automatic NuGet dependency submission installs the `global.json` version. The CI matrix gains net11.0 on Ubuntu, Windows and macOS, and native AOT publish now also runs for net11.0. The C# language version stays pinned at 14.0.
- Building from source now requires the .NET 11 SDK.
- The CSV Pipe correctness report accepts net11.0.
- New **Docs Check** CI job (`.github/scripts/check-docs.ts`, Node 24, no dependencies): fails on broken relative links and anchors, `docs/` pages the README does not reach, repository paths in inline code that do not exist, and agent instructions that drift (`AGENTS.md` is now a pointer to `CLAUDE.md`; `.agents/skills` must match `.claude/skills`).
- New **Docs Snippets Compile** CI job (`.github/scripts/check-doc-snippets.ts`): compiles the C# examples of README.md and every guide in `docs/` against the library, reporting errors at the Markdown line.

### Dependencies
- `System.IO.Pipelines` 10.0.12 → 10.0.15 (the only runtime dependency of the core package).
- Build and tests: `Microsoft.SourceLink.GitHub` 10.0.403 → 10.0.404, `Microsoft.Testing.Extensions.TrxReport` 2.5.2 → 2.5.3.
- Benchmarks: `BenchmarkDotNet` 0.15.8 → 0.16.0-preview.2, the first release that recognizes the .NET 11 runtime (0.15.8 aborts with `GetRuntimeVersion not implemented for NotRecognized`); no stable 0.16.x exists yet at .NET 11 GA, so the benchmarks stay on the preview (benchmark projects are not packaged); `CsvHelper` 33.1.0 → 34.0.0, with the comparison benchmarks ported to its new `CsvReaderOptions`/`CsvWriterOptions` API (output and field values validated as before).
- Browser demo: `@huggingface/transformers` 4.3.2, `vue` 3.6.0-rc.14, `vite-plus` 1.5.0, `@vitejs/plugin-vue` 6.0.10, `vue-tsc` 3.3.14, `playwright` 1.64.1, `@types/node` 26.6.6. `onnxruntime-web` stays at 1.20.1 (the version `@huggingface/transformers` is overridden to, and the one the postinstall patches target) and TypeScript stays on 6.0 (7.0 is a new major).

### Notes
- .NET 8 and .NET 9 reach end of support on 2026-11-10. HeroParser keeps their targets in 2.9.0; dropping any target would be a separate, major-version decision.

## [2.8.2] - 2026-11-05

The patch contains correctness and benchmark-validity repairs; no unverified throughput improvement is claimed.

### Fixed
- **CSV streaming and PipeReader lifetime:** `Current` is valid only after a successful read and is invalidated before the first row, after EOF, after disposal, and on a canceled advance; pending buffered records remain available for retry. The borrowed-row ownership rules now agree across streaming and PipeReader paths.
- **Segmented CSV input:** comments stop at their physical line endings even when quote/escape characters appear in a comment. Preserve configured whitespace comment markers, quoted data, UTF-8 BOM handling, and accurate physical source-line numbers across segment boundaries, empty segments, and split CRLF.
- **Fixed-Width correctness:** align Unicode pad trimming between UTF-16, UTF-8, PipeReader, and immutable rows without truncating multibyte pad characters or accidentally removing valid NULs. Handle center alignment, UTF-8 BOM in decoded byte-span input, and incomplete UTF-8 prefixes consistently.
- **Fixed-Width record limits and line tracking:** count actual retained records rather than trailing ignored comments/blank lines for `MaxRecordCount`; correct physical line numbers for split CRLF and for disabled line tracking. Enforce stream and PipeReader `Current` lifetimes and cancellation behavior without consuming unread data.
- **Generated Fixed-Width records under NativeAOT (#156):** preserve property metadata and typed values when `OnError` callbacks or custom converters select the reflection fallback; add managed, native-AOT and packaged-consumer regressions.
- **JSONL split-CRLF boundaries (#156):** handle CRLF split across PipeReader writes at the configured maximum line length, without phantom records or lost data.
- **Concurrent Console warnings (#146):** synchronize redirected output so progress rendering and parse warnings do not lose or corrupt messages; retain the 1,000-warning concurrent regression.

### Build and dependencies
- Update the GitHub Actions `actions/upload-artifact` pin to 7.0.2 (#145).
- Update `Microsoft.SourceLink.GitHub` to 10.0.403 (#158) while preserving the .NET 8/9/10 targets.
- Move the pinned CI/release SDKs to the 8.0.427, 9.0.320 and 10.0.403 servicing releases, which include the patched NativeAOT toolchains (#161).
- Update `actions/setup-dotnet` to 6.1.0 (#164, #165) and `Microsoft.Testing.Extensions.TrxReport` to 2.5.2 (#163).

### Release
- The release workflow rejects incomplete native CLI assets, including missing or zero-byte executables inside an archive, before creating the GitHub Release (#161).
- Fail closed on incomplete SBOMs (#160).

### Benchmarks and documentation
- Correct CSV, Fixed-Width, JSONL, typed-binder, header and writer benchmark workloads so all compared implementations perform equivalent data parsing/writing, with full-field and row-count validation and overflow-safe checksums.
- Clarify AOT-safe JSONL and Excel documentation, and the streaming `Current` lifetime in the CSV guide. Keep .NET 8/9/10 support, existing security gates, standard BenchmarkDotNet tests and NativeAOT coverage unchanged.
- Fix README quick starts that did not compile as written: the CSV `ToList()` and HTB `HtbSchema` namespaces, and the `JsonTypeInfo<T>` argument of `ToJsonLlmChunksAsync`.
- Browser demo: load ONNX Runtime assets relative to the page so the AI tab works under the GitHub Pages sub-path, make "click to browse" open the Excel file picker, show the package version, and drop the unqualified "zero-allocation, native speed" tagline.
- Retire only the maintainer-decommissioned historical CSV Pipe timing experiment, preserving its recorded evidence. No performance speedup is claimed by these correctness-only changes.

## [2.8.1] - 2026-10-08

### Improved
- Reduce allocations when decoding quoted, escaped, and segmented columns in the buffered `PipeReader` row path. In a microbenchmark a doubled-quote column went from 312 B to 88 B (368 B to 88 B when split across segments) and a long escaped column from about 23.7 KB to 7.2 KB. Throughput differences were within measurement noise and are not claimed.

### Fixed
- Decode CSV quoting and escapes before generated record binding, header matching, null-value checks, and validation. Respect custom quotes and disabled quote parsing without changing raw column access or Excel cell values. Generated binders previously kept the CSV quoting of quoted fields in string values; they now bind the decoded value.

## [2.8.0] - 2026-09-29

### Added
- Streaming CSV inspection and a bounded `inspect` CLI command with a wizard entry, reusable import plans, and validation reports.
- Sample-limited CSV schema inference for files and streams, including UTF-16 input.
- A reproducible memory probe for CLI streaming workflows.

### Improved
- Stream CSV reads in CLI schema, query, and translation commands; reduce allocations in CSV profiling and JSON translation, including caching repeated UTF-8 values during profiling.
- Stream Excel rows in CLI profile, query, and translation commands, and support larger streamed XLSX worksheets with bounded XML limits.
- Fast-path buffered CSV `PipeReader` rows.

### Fixed
- Upgrade the unpublished browser demo to Vite+ 1.0.0 with patched Vitest 5.0.1, removing vulnerable `vitest` and `@vitest/mocker` development dependencies. npm CI now fails on moderate or higher advisories.
- Align schema inference results across input sources and handle nullability correctly at terminal line endings.
- Bound schema inference row size and total scanning for untrusted input; the default total scan budget is 128 MiB, measured in characters for string input and original bytes for file and stream input.
- Address CSV CLI and parser review findings, including reliable CLI exit codes.
- Fail Snap publishing explicitly when the store token is missing instead of reporting a misleading success.

## [2.7.0] - 2026-09-25

Read-path performance release. On the AMD EPYC 9V74 benchmark below, the UTF-8 and UTF-16 quoted and unquoted reading cases outperform Sep 0.17.0 on the same runner, with fixed allocations roughly 26x below Sep's. Results on other CPUs may differ. UTF-16 (`string`) input is no longer a second-class path.

### Optimized
- **Scan-ahead row batches** (`CsvRowBatchScanner`, `CsvRowBatchCursor`): one SIMD pass records the column ends of a batch of rows (pooled 4096-int buffer, ends-only encoding in absolute offsets) and advancing to the next row is index arithmetic. Previously every row re-entered the parser: re-slice, re-broadcast vectors, re-check options, re-load the chunk holding the previous newline. Per-row fixed cost drops from about 58 ns to Sep's range. Applies to the span readers (`ReadFromByteSpan`, `ReadFromCharSpan`, `ReadFromText`, `FromFile`, `FromStream` into memory), everything built on them including the typed record readers, and the streaming readers `CsvAsyncStreamReader` and `CsvMultiSchemaStreamingRecordReader`, which scan their buffered window in batches and never emit a partial row mid-stream.
- **Streaming readers**: async stream reading of 10,000 x 4 to 100,000 x 8 CSV is 32-46% faster from a `MemoryStream` and 35-50% faster from a file (same runner, EPYC 7763), from 2.2-2.8x the span reader's time down to 1.2-1.7x.
- **Inline quoted-chunk fast path**: chunks with quotes but no line ending (most chunks in a row of quoted fields) are handled in the dispatch with the CLMUL in-quotes mask, filtered delimiters and a bare append, instead of the full state machine. This is where the quoted-case gains come from.
- **UTF-16 pack-and-saturate front end**: each 64- or 32-char chunk is packed to one byte vector (`PackUnsignedSaturate` plus a lane permute) and reuses the byte dispatch, halving compares per element. Chars above 0xFF saturate to 0xFF or 0x00 and can never alias an ASCII delimiter, quote or line ending.
- **Unquoted block loop**: the 4-vector block exited whenever vector 0 held any delimiter, discarding the whole block's loads and compares on dense CSV; it now exits only on a real line ending and consumes the delimiters before it.
- **Same-runner benchmark A/B in CI**: the PR benchmark job builds the base commit in a worktree and runs the Sep comparison for base and head back to back on the same runner, posting both in the PR comment. Cross-run numbers were not comparable because GitHub-hosted runners land on different CPUs.
- **PipeReader scan-ahead**: `CsvPipeSequenceReader`, and `Csv.ReadFromPipeReaderAsync` which wraps it, now batch rows through `CsvRowBatchCursor` over the buffered pipe segment, the same scan-ahead the span and streaming readers use. The per-row path remains only for rows that straddle pipe segments and for configurations the scanner declines. Same runner, 10,000 to 100,000 rows of 4 to 8 columns: `CsvPipeSequenceReader` and `ReadFromPipeReaderAsync` 22-25% faster on EPYC 7763, 13-22% on Xeon 6973P-C, about 20% on EPYC 9V74.
- **AVX2 quoted path in 64-element chunks**: on AVX2-only hardware the quoted scanner processes two 256-bit vectors per chunk, halving per-chunk dispatch and CLMUL cost. Same runner, 10,000 x 25 quoted: UTF-16 -13% and UTF-8 -10% on EPYC 7763 (native AVX2); UTF-16 -12% and UTF-8 -13% on EPYC 9V74 with AVX-512 disabled. Unquoted unchanged: its block loop keeps single vectors, where pairs spilled registers.
- **Register-only delimiter loop**: the scanner's column-end count travelled by `ref` into the inlined append loop, so the JIT kept it in memory and every delimiter paid a stack reload, store and bounds check. A Zen 3 instruction profile showed that dependency as about half of the scanner's time on that microarchitecture. The count now travels by value; on the same EPYC 7763 instance, unquoted 10,000 x 25 reads are 18% faster for UTF-8 and 12% for UTF-16, moving from 1.10-1.16x Sep's time to 0.90-1.01x. A CPU-targeted profiling workflow (`profile-zen3.yml`) with an on-demand same-instance A/B was added to find this.
- **Scanner tail**: the final elements that do not fill a chunk are scanned with the same vector compares as a full chunk via a zero-padded stack buffer, instead of a byte-by-byte mask build. Applies to every batch end and to every single-row scan.

Same-runner results, 10,000 rows x 25 columns, .NET 10, AMD EPYC 9V74 (AVX-512), Sep 0.17.0 as baseline:

| Case | Sep | HeroParser | Ratio |
|---|---|---|---|
| UTF-8, unquoted | 663.5 us | 491.4 us | 0.74x |
| UTF-8, quoted | 1,343.2 us | 898.8 us | 0.67x |
| UTF-16, unquoted | 663.5 us | 534.4 us | 0.81x |
| UTF-16, quoted | 1,343.2 us | 984.1 us | 0.73x |

For reference, the v2.6.0 report on the same CPU model had UTF-8 at 1.24x / 1.01x and UTF-16 at 1.61x / 1.89x.

### Fixed
- **`MaxFieldSize` not enforced inside the unquoted SIMD block path**: fields in unquoted rows longer than one block (256 bytes on AVX-512, 128 on AVX2) passed the size check. Now validated once per block on a cold path.
- **`SourceLineNumber` off by one before multi-line quoted fields**: with `TrackSourceLineNumbers`, the SIMD parser credited every in-quote newline in the current chunk to the row being parsed, including newlines belonging to later rows in the same chunk, on both the UTF-8 and UTF-16 paths. Newlines are now attributed to the row that contains them.
- PipeReader readers: a CRLF terminator split across two reads was counted as two source lines because the LF became a phantom blank line; the reader now waits for the LF like the streaming reader does. A disallowed newline inside quotes reached through a multi-segment buffer was reported before the rows preceding it were yielded. Both paths now match the span reader, pinned by differential tests over trickling reads and small pipe segments.

### Changed
- Span readers allocate 152 B per read instead of 112 B (one pooled batch cursor), still fixed regardless of row or column count.
- Scan-ahead applies when the delimiter and quote are ASCII and no comment or escape character is configured; other configurations keep the per-row parser with unchanged behavior. The PipeReader readers batch through the same cursor over a single-segment buffer and keep the per-row path only for rows that straddle segments.
- Two pre-existing streaming-fallback quirks fixed while adding scan-ahead there: a row closing on a CR that ended the read buffer turned the LF from the next read into a phantom blank line (and, with line tracking, an extra `SourceLineNumber`); and a `MaxFieldSize` or `MaxColumnCount` violation in a row split by a buffer refill reported the truncated part rather than the complete row.
- Benchmark documentation now reports same-runner CI numbers against Sep 0.17.0 and no longer recommends UTF-8 over UTF-16 for performance.
- **One SIMD front end**: `CsvRowParser.ParseRow` now delegates its SIMD work to `CsvRowBatchScanner` in a new single-row mode, and the four per-row SIMD state machines (UTF-8 and UTF-16, AVX2 and AVX-512) are deleted. Results, exceptions, messages and positions are unchanged; the scalar loop remains the oracle for diagnostics. One deliberate speed-only change: UTF-16 input with a non-ASCII delimiter or quote parsed row by row (the PipeReader path, or a flagged or final row) now takes the scalar loop.
- The PR benchmark job's same-runner A/B now also runs the PipeReader comparison, the one path that parses every row through `ParseRow`.

## [2.6.0] - 2026-09-04

### Optimized
- **Unquoted CSV SIMD Throughput (AVX-512 & AVX2)**:
  - Added 4× vector unrolled processing (256 bytes per iteration on AVX-512, 128 bytes on AVX2) for unquoted CSV parsing in `CsvRowParser.cs`.
  - Streamlined batch delimiter extraction directly to column ends buffers without restarting vector loops or executing per-delimiter branch calls.
  - Gated `AsyncLocal` capability checks behind `activeOverrideCount > 0` in `HardwareCapabilities.cs`, eliminating execution context lookups on SIMD capability checks in production and benchmark paths.
  - Upgraded benchmark reference `Sep` from `0.12.1` to `0.17.0`. HeroParser matches or exceeds Sep 0.17.0 in both quoted and unquoted reading with ~35× lower allocations (112 B vs ~4 KB).

### Added
- **WebAssembly Engine Support**: Compiled the high-performance HeroParser core engine to WebAssembly (via the `heroparser` NPM package) targeting Node.js and browser-based runtime sandboxes.
- **Interactive Playground**: Built a responsive, modern playground demo using VoidZero Vite+ and Vue 3.6 (Vapor Mode) to parse, profile, and repair tabular data at native speeds in-browser.
- **Vite+ / Rolldown Build**: Migrated browser-demo packaging toolchains to VoidZero Vite+ and Rolldown compilers.

## [2.5.2] - 2026-07-07

### Added
- **CodeQL Security Hardening**: Upgraded CodeQL advanced scanning to analyze C# and GitHub Actions, using `build-mode: none` for faster runs, and ignoring tests, benchmarks, and examples.
- **Repository Rename Integration**: Updated automated release pipelines to publish formulas and manifests to renamed public repositories (`homebrew-heroparser` and `scoop-heroparser`).

### Fixed
- **CLI Console Markup Parsing**: Fixed `Rule`, `Panel`, and `Table` console widgets in `HeroParser.Console` to correctly parse formatting markup (e.g., `[blue bold]`) and layout alignment based on visual string length rather than raw length.
- **Base Style Inheritance**: Added support for passing and inheriting `baseStyle` inside `AnsiConsole.Markup`.

### Changed
- **Dependency Upgrades**: Merged Dependabot security and package updates across `Sep`, `System.IO.Pipelines`, `Spectre.Console`, `Microsoft.NET.Test.Sdk`, and various GitHub Actions dependencies.

## [2.5.1] - 2026-06-10

This release introduces two major packages to the HeroParser ecosystem: `HeroParser.Console`, a zero-allocation, reflection-free, and Native AOT-compatible terminal widget library replacing `Spectre.Console`, and `heroparser` CLI, a global command-line utility for tabular and AI-native data processing.

### Added
- **`HeroParser.Console` (Zero-allocation terminal library)**:
  - Built-in BBCode-like styled ANSI parser running on stack-allocated character spans.
  - Zero-allocation interactive selection prompts (`SelectionPrompt<T>`) and text inputs (`TextPrompt<T>`).
  - Standard terminal widgets: `Table`, `Panel`, `Rule`, `FigletText`, `Text`, and `Markup`.
  - Live console panels: `Status` (loading spinners) and `Progress` (multi-task progress bars).
  - Built-in compatibility layer/stubs for seamless migrations from `Spectre.Console`.
- **`HeroParser.Cli` (AI-native CLI Tool)**:
  - Globally installable dotnet tool (`heroparser`).
  - Interactive wizard mode for browsing, validating, and converting files.
  - Built-in subcommands for delimiter detection (`detect`), structural verification (`validate`), statistical profiling (`profile`), and file conversion (`convert`).
  - Advanced AI-native commands for cleaning/fixing LLM output streams (`repair`), schema model generation (`schema --ai`), prompt-driven dataset queries (`query`), and batch row-level transformations (`translate`).
- **Release Automation**:
  - Configured multi-runner GitHub Release workflows compiling Native AOT binaries for Windows, Linux, and macOS.
  - Configured automated WinGet Community Repository pull request submissions for the CLI tool.

## [2.4.1] - 2026-06-06

Security hardening, streaming robustness, agentic validation, and HTB documentation release. Delivers global Excel XML Zip-bomb/XXE mitigations, ReDoS timeout guards, buffer-boundary split streaming safety, endianness corrections for HTB binary files, memory-optimized zero-allocation JSONL parsers, and dedicated HTB documentation.

### Added
- **Security Hardening & XXE Mitigations**:
  - Centralized ZIP entry-size checks and secure `XmlReaderSettings` (DtdProcessing.Prohibit, XmlResolver disabled) in `XlsxXml.cs` to prevent XML External Entity (XXE) and Billion Laughs XML bombs.
  - Thread-safe compiled `Regex` caching with a default 1000ms matching timeout in `SchemaMetadata.cs` to prevent Regular Expression Denial of Service (ReDoS) during tool call validation.
  - Safe stack allocation sizing guards with `ArrayPool<byte>` fallback checks on all dynamic buffer `stackalloc` occurrences, eliminating stack exhaustion vectors.
- **PipeReader Split-Boundary Protection**:
  - Hardened PipeReader row parsing in `Csv.PipeReader.cs` and `Csv.PipeSequenceReader.cs` to prevent row truncation or corrupted splits when delimiter, escape, double-quote, or CRLF sequences land exactly on segment boundaries.
  - Integrated identical CRLF segment split guards in `FixedWidth.PipeReader.cs`.
- **JSONL Memory Optimizations**:
  - Upgraded `JsonlLineReader.cs` to return zero-copy `ReadOnlyMemory<byte>` slices directly from the rented buffer pool.
  - Eliminated `.ToArray()` heap allocations per record in `JsonlDataReader.cs` by parsing memory slices directly.
  - Added transaction-safe buffered JSONL writing in `JsonlStreamWriter.cs` using a recycled `ArrayBufferWriter<byte>` to prevent output stream corruption on mid-record serialization failures.
- **HTB Endianness & Schema Syncing**:
  - Ensured correct big-endian byte-order reversal for floats and doubles in `HtbStreamReader.cs` and `HtbStreamWriter.cs`.
  - Synchronized ordinal properties sorting in both source generator and reflection-based schema builders to prevent dynamic schema desyncs.
- **Agent parameter binding**:
  - Expanded type mapping support for `Guid`, `DateTime`, `DateTimeOffset`, and `TimeSpan` parameters in `SchemaMetadata.MapFromToolCall`.

### Documentation
- **HTB Format Promotion & References**:
  - Created a comprehensive API reference at `docs/htb.md` covering fluent reader/writer builders, direct CSV ↔ HTB conversions, option specs, and AOT compiler integration guidelines.
  - Integrated HTB quick starts, features, and layout definitions directly into `README.md`.

## [2.4.0] - 2026-05-29

High-performance write-path pre-allocated capacity release. Applies structural backing buffer capacity pre-allocation optimizations across all sync, string-generating text pipelines (CSV, Fixed-Width, and JSONL) when record collection counts are known, yielding substantial throughput improvements and eliminating multiple transient array allocation and copy resizing cycles.

### Added
- **JSONL Pre-allocated Capacity Optimization**: Implemented dynamic record count inspection (`ICollection`/`IReadOnlyCollection<T>`) inside `Jsonl.WriteToText<T>` and `JsonlWriterBuilder<T>.ToText` sync facade methods to pre-allocate backing `MemoryStream` capacities with an estimated average record size (`count * 128`).
- **CSV Pre-allocated Capacity Optimization**: Implemented backing `StringBuilder` pre-allocation (`count * 64`) inside `Csv.WriteToText<T>` and `CsvWriterBuilder<T>.ToText` to bypass default builder resizing overhead.
- **Fixed-Width Pre-allocated Capacity Optimization**: Implemented precise compile-time backing `StringBuilder` pre-allocation (`count * (RecordLength + NewLine.Length)`) inside `FixedWidth.WriteToText<T>` and `FixedWidthWriterBuilder<T>.ToText` for perfect capacity budgeting.

### Performance
- **1.9x Faster JSONL Serialization**: Pre-allocation combined with source-generated `JsonTypeInfo<T>` serialization of 100k records completes in just **17.01 ms** (a **1.9x throughput speedup** compared to standard reflection-based serializing).
- **Up to 64% Speedup on CSV/Fixed-Width String Generation**: Pre-allocating the string builder capacity improves CSV and Fixed-Width facade throughput by **35% to 64%** depending on column count and record volume.
- **Resizing GC Overhead Eliminated**: Completely avoids dynamic backing buffer doubling and allocation copying, ensuring highly stable, deterministic heap memory footprints during large in-memory text serialization.

### Integrity & Safety
- **100% Native AOT & Trim-Safe**: Backing capacity pre-allocation logic is fully trim-safe and compiles cleanly with zero AOT warnings across .NET 8.0, 9.0, and 10.0. All Native AOT compilation validation tests pass perfectly.
- **Zero Public API Breakages**: Keep all public facades and builders completely unchanged, delivering seamless performance upgrades automatically.

## [2.3.0] - 2026-05-27

AI-Native tabular capabilities release. Introduces five high-performance, Native AOT-compliant features linking C# tabular streams to LLM and vector embedding pipelines, along with 100% unit test coverage and high-impact micro-optimizations.

### Added
- **LLM Structured Output Repair Binder (`LlmRepair`)**: Strips markdown formatting block wraps and repairs unbalanced quotes or truncation on final rows for stream cutoff recovery. Streams directly into strongly-typed records.
- **Tabular Vector Embedding Batching Pipeline (`ToLlmEmbeddingsAsync`)**: Semantic chunking batched vector generator pipeline pairing record chunks with vectors with a zero-allocation, token-budgeted streaming pipeline.
- **AI-Driven Tabular Context Profiler (`TabularContextProfiler`)**: Zero-allocation, reflection-safe statistics profiling generating rich markdown card summaries for system prompt injection.
- **Agent Tool Argument Mapper (`SchemaMetadata.MapFromToolCall`)**: Reflection-free, case-insensitive parameter binder mapping tool arguments to records and enforcing all `[Validate]` constraints with detailed error reports.
- **Token-Bounded JSON Chunker (`JsonLlmChunker`)**: Streams records into token-bounded JSON arrays. Includes a Native AOT-safe overload accepting `JsonTypeInfo<T>` to eliminate reflection trim warnings entirely.

### Performance & Optimizations
- **O(1) Dictionary Mapping**: Shifted the key-value matching logic in `MapFromToolCall` to use O(1) case-insensitive dictionary lookups, eliminating nested search loops completely.
- **Explicit NaN Boundaries**: Replaced implicit double comparative checks with explicit `double.IsNaN` checks to protect constraint validation against missing default bounds.
- **100% Test Coverage**: Expanded testing to ensure 100% test coverage across all five features.

## [2.2.1] - 2026-05-26

Performance, zero-allocation, and multi-schema modernization release. Introduces zero-allocation Excel alternate lookups, modernized reflection-free multi-schema generated dispatching with dynamic header resolution, and AVX-512 write-path character scanning. Fully backward compatible and Native AOT compliant.

### Added
- **JSONL source-generated binders — high-performance reflection-free parsing**: Implemented `IJsonlBinder<T>` and `JsonlRecordBinderFactory` registries to support ultra-high performance JSONL deserialization via modern incremental source generation (`JsonlRecordBinderGenerator`). Emits sequential `Utf8JsonReader` parsing blocks that map keys via `SequenceEqual` against static `ReadOnlySpan<byte>` property name UTF-8 spans with case-insensitive, camelCase, lowercase, and custom `TabularMap`/`JsonPropertyName` override support. Prioritizes the generated binder automatically inside both synchronous and asynchronous `Jsonl` reading loops.
- **Span-based Excel Writing API**: Added a new public `WriteCellString(int columnIndex, ReadOnlySpan<char> value)` cell writer API to `SheetWriter` in `XlsxWriter.cs` to write text from character spans with zero heap overhead and automatic Excel injection protection checks.
- **Modernized Multi-Schema Generated Dispatcher**: Enhanced `CsvMultiSchemaDispatcherGenerator.cs` to dynamically resolve discriminator column indices from the header row via allocation-free byte-span comparison (`SpanEqualsBYTE`). Emits header-binding propagation (`BindHeaderBytes`) to all underlying record binders, eliminating all potential reflection or dynamic resolution overheads.

### Performance
- **Zero-Allocation Excel alternate lookup**: Added a `GetOrAdd(ReadOnlySpan<char> value)` overload to `XlsxSharedStringTable.cs` leveraging .NET 9+'s `.GetAlternateLookup<ReadOnlySpan<char>>()` to map spans directly to existing shared string indices with **zero managed string allocations** during cell writing.
- **AVX-512 Write-Path SIMD Quoting**: Implemented `AnalyzeFieldSimd512` in `CsvWriterQuoting.cs` using a 512-bit vector (`Vector512<ushort>`) to scan 32 characters (64 bytes) in a single CPU instruction, matching the performance of the read-path SIMD scanner.
- **2.3x Faster JSONL Reading & 70%+ Heap Allocation Reductions**: Integrating the generated `IJsonlBinder<T>` into the core `Jsonl` reading loops yields a massive **2.3x throughput speedup** and up to **72% fewer managed heap allocations** (saving 12 MB of allocations on 100,000 rows) compared to `System.Text.Json`'s baseline reflection pipeline. Fully trim-safe and Native AOT compatible.
- **100% Allocation-Free automatic delimiter detection**: Refactored `CsvDelimiterDetector.cs` to utilize stack-allocated spans (`stackalloc int[]`) for default sample rows (<=128) and rented buffers for larger samples, replacing the heap-allocated dictionaries and lists. The main `DetectDelimiter` APIs are now completely allocation-free (0 bytes allocated on both UTF-16 spans and UTF-8 byte spans).
- **Zero-Allocation Excel worksheet XML parser**: Completely refactored `XlsxSheetReader.cs` to iterate rows and cells sequentially using node depth checks (`reader.Depth`), entirely eliminating the millions of garbage-collected `XmlReader.ReadSubtree()` wrapper allocations created per spreadsheet read.
- **Zero-Allocation Excel shared string parser**: Bypassed all remaining `XmlReader.ReadSubtree()` wrappers in `XlsxSharedStrings.cs` by passing the main reader directly to `ReadStringItem` and utilizing depth-based matching to stop sequentially.

## [2.2.0] - 2026-05-23

AI/ML data-pipeline release: JSONL becomes a first-class format alongside CSV, Fixed-Width, and Excel, with CSV-to-JSONL fine-tuning converters, embedding-API batching, and an inline vector parser. The UTF-8 read path gains a dedicated AVX-512 SIMD implementation that now outpaces Sep, and native-AOT publish is validated end-to-end in CI. Backward compatible with 2.1.x.

### Added
- **JSONL (JSON Lines) read / write — new format.** `Jsonl.Read<T>()` and `Jsonl.Write<T>()` mirror the existing `Csv` / `Excel` fluent builder pattern: `WithJsonOptions`, `WithTypeInfo` (AOT), `SkipEmptyLines`, `WithMaxLineSize` (1 MiB default DoS cap), `WithMaxRowCount`, `SkipRows`, `WithProgress`, `WithValidationMode`, `OnError`, with terminals `FromText` / `FromFile` / `FromStream` / `FromFileAsync` / `FromStreamAsync` / `FromPipeReaderAsync` and the corresponding write-side `ToText` / `ToFile` / `ToStream` / `ToFileAsync` / `ToStreamAsync`. Async streaming uses `System.IO.Pipelines` for line splitting on `\n` (transparently handles `\r\n`, strips UTF-8 BOM). Reflection paths carry `[RequiresUnreferencedCode]` + `[RequiresDynamicCode]`; `WithTypeInfo(JsonTypeInfo<T>)` provides a fully trim/AOT-safe path. Sync helpers `Jsonl.DeserializeRecords<T>` / `WriteToText<T>` / `WriteToFile<T>` / `WriteToStream<T>` and async `DeserializeRecordsAsync<T>` / `WriteToFileAsync<T>` / `WriteToStreamAsync<T>` round out the static surface. New `JsonlException` + `JsonlErrorCode` (`LineTooLong`, `TooManyRows`, `InvalidOptions`, `DeserializeError`, `SerializeError`). New `docs/jsonl.md` API reference.
- **`Jsonl.CreateDataReader`** — `DbDataReader` adapter for `SqlBulkCopy.WriteToServer` and any tool that consumes `IDataReader`. Schema inferred from the first non-empty line, or explicit via `JsonlDataReaderOptions.Columns` carrying `JsonlColumnDefinition(Name, JsonPath, DataType)`. JSONPath syntax supports dotted keys and bracket-indexed arrays (`key.key[idx].key`); missing keys produce `DBNull`. Hand-rolled JSONPath evaluator over `JsonElement` — no reflection, no annotations needed.
- **`CsvToJsonlConverter` — CSV → JSONL in one call.** `Convert(string|path|stream, CsvToJsonlShape, options?)` + `ConvertAsync`. Three shape descriptors ship: `CsvToJsonlShape.FlatObject()` (one JSON property per column), `CsvToJsonlShape.OpenAiChat(systemColumn, userColumn, assistantColumn)` (OpenAI fine-tuning chat shape), `CsvToJsonlShape.AnthropicMessages(userColumn, assistantColumn)`. Shape descriptors carry no provider SDK and make no network calls — they only describe the JSON layout. Reuses the existing CSV row reader so conversion is allocation-light on the parsing side. New `CsvToJsonlOptions` (delimiter, header row, newline, encoder).
- **`JsonlToCsvConverter` — reverse direction.** `Convert(string|path, options?)`. Infers the CSV column union from the first `SchemaInferencePeekRows` JSONL records (default 100); nested objects/arrays are emitted as JSON-encoded strings in their cell.
- **`BatchAsync(int size)` async extension.** `HeroParser.Streaming.AsyncEnumerableExtensions.BatchAsync<T>(this IAsyncEnumerable<T>, int, CancellationToken)` groups any async sequence into fixed-size `IReadOnlyList<T>` batches. Built for embedding-API pipelines (OpenAI / Voyage / Cohere / Anthropic typically want 100–2048-row requests). Final partial batch yielded if the source ends mid-batch; `size <= 0` throws `ArgumentOutOfRangeException`. Works against `Csv.Read<T>().FromFileAsync`, `Excel.Read<T>().FromFileAsync`, and `Jsonl.Read<T>().FromFileAsync` alike.
- **`VectorParser` — inline embedding columns.** `HeroParser.Vectors.VectorParser.ParseFloats(span)` / `ParseDoubles(span)` plus `TryParseFloats` / `TryParseDoubles` (with optional `CultureInfo`). Accepts `[0.1,0.2,0.3]`, `0.1,0.2,0.3`, `0.1 0.2 0.3`, and `[]` (empty). Culture-aware: when the supplied culture uses comma as the decimal separator, comma is treated as the decimal mark and `;` / whitespace become the value separators. Pre-computed embedding vectors are the common AI/ML dataset shape this targets.
- **`examples/HeroParser.Examples.AiPipeline`** — runnable end-to-end demo: load Q/A CSV → emit OpenAI fine-tuning JSONL via `CsvToJsonlConverter` → stream it back via `Jsonl.Read<ChatExample>().FromFileAsync(...).BatchAsync(2)` → print batched record counts. Added to `HeroParser.slnx`.
- **JSONL benchmark.** `benchmarks/HeroParser.Benchmarks/JsonlBenchmark.cs` — round-trip read / write of flat-object JSONL records under `MemoryDiagnoser` for 10k and 100k rows, sync and async variants.
- **Coverage push to 90.31%.** Whole-library line coverage went from 84.84% to 90.31% (1058 net new covered lines). Added 35 waves of targeted test files under `tests/HeroParser.Tests/CoveragePushTests*.cs` (~750 new tests) exercising previously uncovered paths in CSV parsing, fixed-width binders, Excel writers, multi-schema dispatch, delimiter detection, validation pipelines, and the new JSONL surface. Several "untestable" SIMD branches turned out to be testable via the internal `HardwareCapabilities.Override` test seam (AsyncLocal overrides for AVX-2 / AVX-512BW / PCLMULQDQ); waves 16–17 force the scalar / AVX-2-only / non-PCLMULQDQ fallbacks under a `[Collection("HardwareCaps")]` xUnit collection so the global overrides are serialized.
- **Excel AOT compatibility tests.** `tests/HeroParser.AotTests/Tests/ExcelAotTests.cs` exercises `Excel.Write<T>()` and `Excel.Read<T>()` under `PublishAot=true` for the first time: generated writer output, generated reader parsing, round-trip integrity, `[TabularMap]` index/name handling, multiple generated types in the same binary, and nullable value columns. Complements the existing CSV and Fixed-Width AOT coverage.
- **Write-path generator-vs-reflection benchmark.** `benchmarks/HeroParser.Benchmarks/WriteGeneratorBenchmarks.cs` isolates the source-generated template writer from the reflection-based writer for both CSV and Fixed-Width by using two record types of identical shape (one with `[GenerateBinder]`, one without). Quantifies the throughput and allocation delta a user buys by adding the attribute.
- **CI: native AOT publish + run gate.** `ci.yml` now runs `dotnet publish --runtime linux-x64` on the AOT test project (ubuntu-latest + net10.0) and executes the resulting native binary. Previously CI only ran `dotnet run` (JIT), so IL2070 / IL2090 trim warnings and ILC codegen failures were invisible. This closes the feedback loop — future reflection regressions will fail CI rather than hide until a user hits them at publish time.

### Performance
- **UTF-8 AVX-512 read path now outpaces Sep.** Added a dedicated AVX-512 (64-byte chunk) and AVX2 (32-byte chunk) UTF-8 SIMD scanner in `CsvRowParser.cs`, allocation-free `ArrayPool` adapters across `CsvCharToByteBinderAdapter` and `CsvRecordBinderFactory`, and a UTF-8 byte path in the source-generated binder (`CsvRecordBinderGenerator`). On the 10k-row x 25-column reading benchmark (AMD Ryzen AI 9 HX PRO 370, .NET 10) HeroParser UTF-8 (`byte[]`) runs at **0.88x Sep's time — ~12% faster** on both quoted and unquoted data, at a fixed 112-byte allocation. **UTF-8 (`byte[]`) is now the recommended read API**; UTF-16 (`string`) stays within ~13% of Sep at the same 112-byte allocation.
- **Optimized UTF-16 SIMD CSV parsing loop**: Redesigned `TrySimdParseUtf16` in `CsvRowParser.cs` to process 32-character (AVX2) and 64-character (AVX-512) chunks at a time using unsigned saturation packing (`PackUnsignedSaturate`) and lane permutations (`Permute4x64`), resulting in a major performance boost (within 12-13% of the highly optimized competitor `Sep`) while maintaining a completely allocation-free (112 bytes) reading hot path.
- **Register-based slow path**: Replaced memory-accessing `Unsafe.Add` operations in `CsvRowParser.cs`'s masking loop with zero-memory-reload bitwise register checks, maximizing CPU cache and memory bandwidth during quote/delimiter tracking.
- **Excel zero-allocation shared string parsing**: Refactored `ReadStringItem` in `XlsxSharedStrings.cs` to bypass expensive subtree XML readers (`XmlReader.ReadSubtree()`), replacing it with direct sequential stream scanning to dramatically reduce GC pressure when parsing large spreadsheets.

### Fixed
- **AOT publish is now clean for the library.** A first-ever `dotnet publish -r linux-x64` of the AOT test project surfaced six pre-existing trim-analysis errors (IL2026 / IL2070 / IL2090) on the reflection-fallback paths that had been silent because CI only exercised the JIT path. Annotated each offending helper — `CsvRecordWriter.BuildAccessors`, `CsvRecordWriter.CreateGetter`, `FixedWidthRecordWriter.BuildFieldDefinitions`, `FixedWidthRecordWriter.BuildGetter`, `ExcelRecordWriter.BuildAccessors`, `ExcelRecordWriter.CreateGetter`, `FixedWidthRecordBinder.CreateTemplatesFromReflection`, `FixedWidthRecordBinder.BuildTemplates` — with `[RequiresUnreferencedCode]` + `[RequiresDynamicCode]` so the annotation chain is honest end-to-end. Added the same annotations to the reflection constructor of `FixedWidthRecordWriter` (they were missing; CSV and Excel constructors already had them). Suppressed IL2026/IL3050 on `FixedWidthRecordBinder.Bind` with a justification comment matching the `CsvRecordWriterFactory.GetWriter<T>` / `FixedWidthRecordWriterFactory.GetWriter<T>` pattern (reflection fallback only taken when no `[GenerateBinder]` is registered for T).

### Changed
- **Factory fallback annotations.** `CsvRecordWriterFactory.GetWriter<T>` and `FixedWidthRecordWriterFactory.GetWriter<T>` carry an `[UnconditionalSuppressMessage]` for `IL2026` and `IL3050` with a justification comment explaining that the reflection branch is only taken when no `[GenerateBinder]` is registered for `T`. Users decorating their types with `[GenerateBinder]` no longer see trimming/AOT warnings propagate from these factory methods.
- **NuGet dependencies refreshed.** `Microsoft.SourceLink.GitHub` 8.0.0 → 10.0.203 (build-time only, `PrivateAssets=all`), `Sep` 0.12.1 → 0.12.5 (benchmarks, improves comparison accuracy), `Microsoft.NET.Test.Sdk` 18.0.1 → 18.4.0, `xunit.v3` 3.2.0/3.2.1 → 3.2.2 (unifies the previously inconsistent versions across the two test projects), `Microsoft.CodeAnalysis.CSharp` 5.0.0 → 5.3.0, `coverlet.collector` 6.0.0 → 10.0.0 (major version bump aligning coverlet with .NET release cadence; coverage collector only). Runtime-facing dependency `System.IO.Pipelines` deliberately kept at 8.0.0 — it ships transitively to consumers and 8.0.0 is the correct floor version for a library that multi-targets `net8.0`.

## [2.1.3] - 2026-04-24

Documentation and CI hardening release. No runtime code changes — functionally identical to 2.1.2.

### Fixed
- **Assembly / package version drift in the release workflow.** `create-release.yml` passed `-p:Version` only to the `dotnet pack --no-build` step, not to the preceding `dotnet build`. The result: the shipped DLL was stamped with whatever `<Version>` happened to be in `HeroParser.csproj` (often stale), while the `.nupkg` was labeled with the release input. Anyone calling `Assembly.GetName().Version` or reading `FileVersionInfo.FileVersion` would see a number that disagreed with the NuGet package version. The `dotnet build` step now also receives `-p:Version=${{ inputs.version }}`, so assembly metadata and package metadata can never diverge.

### Changed
- **GitHub Actions hardened.** Every external `uses:` in `.github/workflows/*.yml` and `.github/actions/*` pinned to an immutable 40-character commit SHA with a `# <version>` comment. Floating `@v4` / `@v5` / `@v6` tags can no longer be silently repointed by an upstream compromise.
- **GitHub Actions bumped to latest stable**: `actions/checkout` v6.0.2, `actions/setup-dotnet` v5.2.0, `actions/upload-artifact` v7.0.1, `actions/download-artifact` v8.0.1, `actions/github-script` v9.0.0 (major — Node 24 runtime), `actions/attest-build-provenance` v4.1.0, `actions/dependency-review-action` v4.9.0, `codecov/codecov-action` v6.0.0 (major), `EnricoMi/publish-unit-test-result-action` v2.23.0, `NuGet/login` v1.1.0.

### Documentation
- Added `docs/migration-v1-to-v2.md` — attribute rename map from 1.x to 2.x (`[CsvColumn]` → `[TabularMap]` + `[Validate]`, `[FixedWidthColumn]` → `[PositionalMap]`, etc.), before/after samples for CSV / Fixed-Width / combined records, behavioral callouts, and a mechanical migration recipe. Written for anyone still on 1.x; was missing at the time of the 2.0.0 release.
- Added repository development guidelines (`CLAUDE.md`, `AGENTS.md`) covering project structure, build commands, code style, performance lessons, and architecture overview.
- Swept `docs/csv.md` and `docs/fixed-width.md` to replace lingering v1 attribute references (`[CsvColumn]`, `[CsvGenerateBinder]`, `[FixedWidthColumn]`) with current v2 names. Removed stale "legacy X" transition notes now that the legacy attributes are gone.
- Restructured this CHANGELOG with per-version entries for 2.0.0, 2.1.0, 2.1.1, and 2.1.2 (previously all lumped under `Unreleased`).

## [2.1.2] - 2026-03-17

### Added
- Comprehensive unit and integration tests for Excel reading and writing features.

### Changed
- QA skill validation: checks for `qa-only SKILL.md` and enhanced skill-structure validation.

## [2.1.1] - 2026-03-16

### Changed
- README and NuGet package description enhanced to reflect Excel support.
- Minor validation-handling refactor in `ExcelRecordWriter` and `CsvRecordBinderGenerator`.

## [2.1.0] - 2026-03-16

### Added
- **Validation mode for record reading**: `ValidationMode.Strict` (default) and `ValidationMode.Lenient`. Strict throws on first validation failure; lenient collects errors and continues.
- **Write-side validation**: `[Validate]` rules now enforced for Excel and Fixed-Width writers. Previously only read paths ran validation; writers could emit records that would fail to read back.
- **`ExcelReadOptions`** with validation enforcement controls.

### Performance
- **`XlsxWriter` zero-allocation cell writing**: restructured the cell emission path to avoid per-cell allocations.

### Changed
- Enhanced XML documentation and access modifiers for `ExcelRecordWriter` and `XlsxWriter`.

### Tests
- `CsvWriteValidationTests` for CSV write-side validation scenarios.
- Comprehensive Excel write tests covering quoting, formatting, multi-sheet, progress, and error handling.

## [2.0.0] - 2026-03-14

### Breaking Changes

- **Unified attribute model.** The format-specific attributes from 1.x are removed and replaced by six concern-separated attributes that work across CSV, Excel, and Fixed-Width. See [docs/migration-v1-to-v2.md](https://github.com/KoalaFacts/HeroParser/blob/87b0091b31bbba95cea9a8fb3202b664fc0fc799/docs/migration-v1-to-v2.md) for the rename map and mechanical migration recipe.
  - Removed: `[CsvColumn]`, `[FixedWidthColumn]`, `[CsvGenerateBinder]`, `[FixedWidthGenerateBinder]`, `[FixedWidthRequired]`, `[FixedWidthStringLength]`, `[FixedWidthRange]`, `[FixedWidthRegex]`.
  - Added: `[GenerateBinder]`, `[TabularMap]`, `[PositionalMap]`, `[Parse]`, `[Format]`, `[Validate]`.
- **HERO008 build diagnostic.** When `[GenerateBinder]` is applied, every `[TabularMap]` must specify either `Name` or `Index`. Omitting both is a hard build error (was a silent fallback in 1.x).

### Added

#### Excel (.xlsx) reading — new in 2.0
- **Read**: `Excel.Read<T>()` fluent builder — sheet selection, culture, validation, progress, error handling. Zero extra dependencies (uses only `System.IO.Compression` + `System.Xml`).
- **Read variants**: `FromSheet(name|index)`, `AllSheets()` returning `Dictionary<string, List<T>>`, multi-sheet different-type reads via `Excel.Read().WithSheet<T>(name)`.
- **Row-level read**: `Excel.Read().FromFile(...)` for untyped row iteration via `ExcelRowReaderBuilder`.
- **DataReader**: `Excel.CreateDataReader(stream|path)` — `DbDataReader` for streaming into `SqlBulkCopy` and ADO.NET consumers.
- **XLSX infrastructure**: `XlsxReader`, `XlsxWorkbook` (sheet name/index mapping), `XlsxSheetReader` (streaming rows), `XlsxStylesheet` (date-format detection), `XlsxSharedStrings` (shared-string table), `XlsxRowAdapter` bridge, `ExcelException`, `ExcelReadOptions`, `ExcelProgress`, `XlsxCellType`.

#### Unified attribute system
- **`[GenerateBinder]`** — single source-generator trigger for CSV, Fixed-Width, and Excel record binding (replaces `[CsvGenerateBinder]` + `[FixedWidthGenerateBinder]`).
- **`[TabularMap(Name, Index)]`** — column mapping for CSV and Excel.
- **`[PositionalMap(Start, Length, End, PadChar, Alignment)]`** — position mapping for Fixed-Width.
- **`[Parse(Format)]`** — read-side type conversion.
- **`[Format(WriteFormat, ExcludeIfAllEmpty)]`** — write-side formatting and empty-column pruning.
- **`[Validate(NotNull, NotEmpty, MinLength, MaxLength, RangeMin, RangeMax, Pattern, PatternTimeoutMs)]`** — cross-format field validation.
- Compile-time diagnostics `HERO004`–`HERO008` for invalid attribute usage.

### Changed
- **Attribute handling simplified** in CSV and Fixed-Width record binder generators.
- **Excel XML parsing hardened**, shared code deduplicated across the Excel read path.

### Fixed
- v2 release gaps: duplicate type guard, dead type removal, shortcut API cleanup.

## [1.x] — 2025-11 through 2026-03

Pre-2.0 releases (1.0.0 through 1.7.1) added, incrementally, everything from the 1.0 foundation to the 1.x feature set that was carried into 2.0: CSV writing with RFC 4180 compliance, SIMD-accelerated writing (AVX2/SSE2), fluent reader/writer builders (`Csv.Read<T>()`, `Csv.Write<T>()`), non-generic builders, `CsvAsyncStreamWriter`, Fixed-Width read and write (`FixedWidth.Read<T>()` / `Write<T>()` with `[PositionalMap]`, alignment, padding, `AllowShortRows`, `MaxRecordCount`, `MaxInputSize`, async streaming), LINQ-style extensions on CSV readers, CSV injection protection, source line number tracking (`CsvRow.SourceLineNumber`), source-generated multi-schema dispatch, delimiter auto-detection, CSV structural validation, schema inference, CSV↔Fixed-Width converters, PipeReader integration, `IDataReader`/`DbDataReader` bridges, CLMUL-based branchless quote tracking (PCLMULQDQ), `ArrayPool<T>` buffer reuse, `stackalloc` fast paths for small column counts, and DoS-resistant stream reader buffer caps.

Per-version detail for 1.1.0 through 1.7.1 lives in the GitHub release notes: <https://github.com/KoalaFacts/HeroParser/releases>. This CHANGELOG was not maintained during that period; it will be kept current from 2.0.0 forward.

## [1.0.0] - 2025-11-20

- Added configurable RFC compliance options (newlines-in-quotes opt-in, ability to disable quote parsing for speed).
- Expanded parsing helpers: culture-aware and format overloads for date/time types; enum parsing; numeric helpers across byte/short/int/long/float/decimal; timezone parsing.
- Improved UTF-8 parsing consistency and clarified allocation behavior (UTF-8 culture/format parsing decodes to UTF-16).
- Updated CI permissions for publishing test results; benchmarks now toggle RFC options for comparison.
