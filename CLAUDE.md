# HeroParser Development Guidelines

Before claiming a change works, follow `.claude/skills/verification-first/SKILL.md` and exercise the product as `.claude/skills/verify-heroparser/SKILL.md` describes (CLI and AOT binary on real files, Wasm package and browser demo when they change). The scheduled maintenance task also follows `.claude/skills/advance-heroparser/SKILL.md` (goal, gate, work order, authority).

## Active Technologies
- C# with multi-framework targeting (net8.0, net9.0, net10.0, net11.0) + BenchmarkDotNet (performance validation), Source Generators (reflection-free mapping; application objects still allocate), Minimal dependencies (only System.IO.Pipelines, System.IO.Compression for Excel)

## Project Structure
```
src/
  HeroParser/                  # Core library (CSV, Fixed-Width, Excel, JSONL, HTB reading/writing)
  HeroParser.Generators/       # Source generators (netstandard2.0)
  HeroParser.Console/          # Console rendering engine
  HeroParser.Cli/              # `heroparser` command-line tool
  HeroParser.Wasm/             # WebAssembly build for the npm package and browser demo
tests/
  HeroParser.Tests/            # Unit and integration tests
  HeroParser.Generators.Tests/ # Source generator tests
  HeroParser.Console.Tests/    # Console engine tests
  HeroParser.AotTests/         # AOT compatibility tests
benchmarks/
  HeroParser.Benchmarks/       # BenchmarkDotNet perf tests (vs Sep 0.18.0)
npm/                           # npm workspace: WebAssembly package, browser demo, WASM tests
.github/
  workflows/                   # CI, benchmarks, security scan, release, NuGet publish
  scripts/                     # CI scripts, including check-docs.ts (Node 24)
```

## Commands
```bash
# Build all projects
dotnet build

# Run unit tests
# Tests run on Microsoft.Testing.Platform, so runner arguments go after `--`
# and use MTP names (--filter-trait, not --filter).
dotnet test tests/HeroParser.Tests --timeout 3m -- --filter-trait Category=Unit

# Run integration tests
dotnet test tests/HeroParser.Tests --timeout 3m -- --filter-trait Category=Integration

# Run all tests
dotnet test --timeout 3m

# Run source generator tests only
dotnet test tests/HeroParser.Generators.Tests --timeout 2m

# Run AOT compatibility tests (uses dotnet run, not dotnet test)
dotnet run --project tests/HeroParser.AotTests -c Release

# Check code formatting
dotnet format --verify-no-changes

# Run benchmarks
dotnet run -c Release --project benchmarks/HeroParser.Benchmarks

# Check docs (Node 24+): links, anchors, index, named paths, agent instructions
node .github/scripts/check-docs.ts

# Compile the C# examples in README.md and docs/*.md against the repo's projects
node .github/scripts/check-doc-snippets.ts README.md docs/excel.md   # or no arguments for all pages
```

**Docs examples compile**: every ```` ```csharp ```` block in README.md and docs/*.md is compiled by `check-doc-snippets.ts` (CI job "Docs Snippets Compile"). Blocks on a page share `using` directives top to bottom and see the page's types. Fix a failing example rather than removing it. Hidden context goes in HTML-comment markers directly above a block — `<!-- snippet: setup ... -->` (inputs the reader supplies), `<!-- snippet: alternatives -->` (paragraphs that are alternatives, each may redeclare a variable), `<!-- snippet: skip <reason> -->` (a deliberate fragment) — or once per page in `<!-- snippet: page-setup ... -->`. The script header documents them.

**CI notes**: CI builds in `Release` configuration across a matrix of 3 OSes (ubuntu, windows, macos) and 4 frameworks (net8.0, net9.0, net10.0, net11.0). Code coverage and benchmarks stay on ubuntu/net10.0 (the LTS target); native AOT publish runs on ubuntu for net10.0 and net11.0 (STS).

**Test platform**: The test projects run on Microsoft.Testing.Platform rather than VSTest. Practical consequences:
- `global.json` selects the runner (`"test": { "runner": "Microsoft.Testing.Platform" }`); without it `dotnet test` falls back to VSTest and fails on the .NET 10 SDK. It also sets the build SDK (`sdk.version` = the .NET 11 GA floor `11.0.100`, `rollForward: latestFeature`, `allowPrerelease: false`): CI installs the newest SDK on that channel through `.github/actions/setup-dotnet-build-sdk` (setup-dotnet's `A.B.x` resolution). Change the channel there, not in workflows.
- Test projects must set `<OutputType>Exe</OutputType>` — MTP test assemblies are executables. `Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio` and `coverlet.collector` are VSTest-only and are no longer referenced.
- Runner arguments follow `--`: `--filter-trait` (not `--filter`), `--report-trx --report-trx-filename` (not `--logger trx`), `--coverage --coverage-output-format cobertura` (not `--collect "XPlat Code Coverage"`).
- Each test binary is also directly runnable and accepts xunit's native single-dash options, which is handy for debugging: `./HeroParser.Tests -trait Category=Unit -list traits`.

**Every test needs a Category trait**: CI runs this assembly once per category, so a test with no `Category` trait is discovered and reported but never executed by any job — green precisely because it never ran. Mark each test `[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]` or `INTEGRATION`, or put the trait on the class when the whole class is one category. `TestCategoryCoverageTests` enforces this and fails with the offending method names, so an untagged test breaks the build rather than disappearing.

**Preventing hung tests**:
- `tests/HeroParser.Tests/xunit.runner.json` enables `diagnosticMessages` and `longRunningTestSeconds` (10s) so stuck tests emit their method names rather than failing silently, while CI passes `--timeout 5m` to MTP and enforces per-job `timeout-minutes` in `.github/workflows/ci.yml`.
- Async, cancellation, and synchronization tests must bound waits with a finite `TimeSpan` (e.g., `WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)` or linked `CancelAfter`) and annotate the test method with `[Fact(Timeout = 15_000)]`. `tests/HeroParser.Tests/CodeHygieneTests.cs` enforces that `tests/` never contains unbounded `.Wait()` / `.WaitOne()` / `.WaitAsync()` / `.WaitAsync(TestContext.Current.CancellationToken)` calls.
- When adding async or cancellation tests, run them targeted first (`-- --filter-method "..."`) with a short `--timeout` before running the full suite, and pass `--timeout 3m` locally when running full test suites.

## Code Style
- **Nullable reference types**: Enabled (`<Nullable>enable</Nullable>`)
- **Language version**: C# 14 (`<LangVersion>14.0</LangVersion>`), fixed across SDK versions. Building from source requires a .NET 11 SDK at or above `global.json`'s `sdk.version`, because the net11.0 target needs it; running the net8.0/net9.0/net10.0 tests also needs those runtimes.
- **Implicit usings**: Enabled
- **File-scoped namespaces**: Preferred (suggestion severity — won't fail build, but used consistently throughout)
- **Private fields**: `camelCase` (no `s_` prefix for static fields, no `_` prefix)
- **Constants**: `UPPER_CASE_WITH_UNDERSCORES`
- **Interfaces**: `IInterfaceName` (prefix `I`, PascalCase)
- **Types, Properties, Methods**: `PascalCase`
- **`var` usage**: At discretion (IDE0008 disabled)
- **Braces**: Optional for single-line blocks (IDE0011 disabled)
- **Build enforces code style**: `EnforceCodeStyleInBuild = true`, `TreatWarningsAsErrors = true`
- **Collection initialization**: Use modern syntax (IDE0300-0305 enforced as warnings)
- **Formatting**: Must pass `dotnet format --verify-no-changes` in CI
- **XML docs**: Required for public API members in `src/` (`CS1591` is warning-level; suppressed for test/benchmark projects)
- **NuGet packages**: versions are pinned in each `.csproj` (and `Directory.Build.props`); the repo has no `packages.lock.json` files and no `RestoreLockedMode`. After changing a version, build and test the whole solution (CI restores with `dotnet restore --force-evaluate`)
- **Dependency policy**: GPL-2.0, GPL-3.0, and AGPL-3.0 licenses are denied. High-severity vulnerabilities fail CI

## Unified Attribute System (v2)
HeroParser v2 uses concern-separated attributes instead of format-specific ones:
- **`[TabularMap(Name, Index)]`** — column mapping for CSV/Excel
- **`[PositionalMap(Start, Length, End, PadChar, Alignment)]`** — position mapping for FixedWidth
- **`[Parse(Format)]`** — read-side type conversion (e.g., date format)
- **`[Validate(NotNull, NotEmpty, MaxLength, MinLength, RangeMin, RangeMax, Pattern)]`** — bidirectional validation
- **`[Format(WriteFormat, ExcludeIfAllEmpty)]`** — write-side formatting
- **`[GenerateBinder]`** — triggers source generator for the class (replaces `[CsvGenerateBinder]` and `[FixedWidthGenerateBinder]`)

Convention-based mapping: unmarked properties default to `TabularMap(Name = propertyName)` for CSV/Excel. FixedWidth requires explicit `[PositionalMap]`.

A single record can have both `[TabularMap]` and `[PositionalMap]` to be read from CSV, Excel, and FixedWidth.

## Excel (.xlsx) Reading and Writing
Read and write Excel files with zero extra dependencies (uses `System.IO.Compression` + `System.Xml`):
```csharp
// --- Reading ---
// Typed record reading
var records = Excel.Read<MyRecord>().FromFile("data.xlsx");
var records = Excel.Read<MyRecord>().FromSheet("Sheet2").FromStream(stream);

// Row-level reading (string arrays)
var rows = Excel.Read().FromFile("data.xlsx");

// All sheets (same type)
var dict = Excel.Read<MyRecord>().AllSheets().FromFile("data.xlsx");  // Dictionary<string, List<T>>

// Multi-sheet (different types)
var result = Excel.Read()
    .WithSheet<OrderRecord>("Orders")
    .WithSheet<CustomerRecord>("Customers")
    .FromFile("data.xlsx");

// DataReader for database bulk loading
using var reader = Excel.CreateDataReader("data.xlsx");

// --- Writing ---
// Typed record writing (fluent builder)
Excel.Write<MyRecord>().ToFile("out.xlsx", records);
Excel.Write<MyRecord>().WithSheetName("Sheet1").ToStream(stream, records);

// Static convenience
Excel.WriteToFile("out.xlsx", records);
Excel.WriteToStream(stream, records);
byte[] bytes = Excel.SerializeRecords(records);

// Async variants (IEnumerable or IAsyncEnumerable)
await Excel.Write<MyRecord>().ToFileAsync("out.xlsx", records);
await Excel.Write<MyRecord>().ToStreamAsync(stream, records);
await Excel.WriteToFileAsync("out.xlsx", records);

// Multi-sheet output
Excel.WriteMultiSheet()
    .WithSheet("Orders", orderRecords)
    .WithSheet("Customers", customerRecords)
    .ToFile("out.xlsx");
```

Key files in `src/HeroParser/Excels/` (internal namespace uses `HeroParser.Excels` to avoid conflict with the `Excel` static class).

## Multi-Schema CSV Parsing
Supports mapping rows to different record types via a discriminator column.
- **Runtime**: Flexible, uses `WithMultiSchema().WithDiscriminator("Type")`.
- **Source-Generated**: `[CsvGenerateDispatcher]` emits typed dispatch; its performance relative to runtime dispatch depends on the workload.
Key files in `src/HeroParser/SeparatedValues/Reading/Records/MultiSchema/`.

## Delimiter Detection & CSV Validation
- **Delimiter Detection**: `CsvDelimiterDetector.DetectDelimiter()` analyzes sample rows to identify delimiter (`,`, `;`, `|`, `\t`). Returns confidence score 0-100. Supports UTF-8 and UTF-16 input.
- **CSV Validation**: `Csv.Validate()` checks structural integrity - consistent column counts, required headers, row limits, empty files. Auto-detects delimiter if not specified.
Key files in `src/HeroParser/SeparatedValues/Detection/` and `src/HeroParser/SeparatedValues/Validation/`.

## IDataReader Support
CSV, Fixed-Width, and Excel support `DbDataReader` for streaming large files into databases.
- `Csv.CreateDataReader(stream|path)` - CSV streaming reader
- `FixedWidth.CreateDataReader(stream|path)` - Fixed-width streaming reader
- `Excel.CreateDataReader(stream|path)` - Excel streaming reader
- Supports header mapping, null value detection, column name overrides, case-insensitive headers.

## Code Quality Rules

### Avoid Static Helper / Utility Classes
- Avoid introducing new `static class` helpers or `*Helper` / `*Utilities` classes (both `public` and `internal`)
- Prefer cohesive domain/value types (`readonly struct` or `sealed class`) that own their state and operations (e.g., `CompressedFile` wrapping a file path instead of `FileCompressionHelper`), or private methods directly on the owning type
- Existing top-level API entry-point facades (`Csv`, `Excel`, `FixedWidth`, `Jsonl`, `Htb`, `Hardware`) remain static by public API design; do not add new static helper/utility classes

### Never Use `#region` / `#endregion` Directives
- Do not use `#region` or `#endregion` preprocessor directives anywhere in `src/`, `tests/`, `benchmarks/`, or `examples/`
- `#region` hides oversized classes and masks missing decomposition; split cohesive responsibilities into smaller types or `partial` files instead
- Enforced automatically by `tests/HeroParser.Tests/CodeHygieneTests.cs`

### Keep Source Files Small and Cohesive
- Aim for roughly **~200 lines of real code** (excluding comments and XML documentation) per `.cs` file; treat files exceeding **~400 total lines** as a design-smell signal to review responsibility boundaries
- This is a pragmatic guideline rather than a rigid limit: public API entry-point facades with extensive overloads/XML docs or tightly coupled hot-path parsers/generators may justifiably run longer when they keep a single cohesive responsibility
- When a file grows large because it mixes distinct concerns (e.g. sync vs. async paths, direct vs. staged writing, multiple formats, or unrelated test areas), split into cohesive domain/value types (without introducing new `static *Helper` classes) or `partial` files
- Keep test files focused by feature/scenario rather than appending unrelated regression tests to a single catch-all test file

### Never Suppress Warnings to Bypass Issues
- **NEVER use `#pragma warning disable` to suppress warnings that indicate real issues**
- Fix the underlying problem instead of hiding it
- Acceptable suppressions are only for:
  - False positives with clear justification comments
  - Intentional API design decisions (e.g., `IDE0060` for API compatibility where parameter is intentionally unused)
  - Framework limitations that cannot be resolved (e.g., `IsExternalInit` for older frameworks)
- For xUnit tests: Use `TestContext.Current.CancellationToken` instead of suppressing `xUnit1051`
- For lambdas: Prefer method groups over trivial lambdas (e.g., `reports.Add` instead of `p => reports.Add(p)`) to satisfy `IDE0200`
- Always include a justification comment explaining WHY the suppression is acceptable

### Avoid ToString() Allocations in Hot Paths
- Use `ReadOnlySpan<char>` or `ReadOnlySpan<byte>` comparisons instead of converting to strings
- For integer discriminator keys, compare numeric values directly rather than calling `ToString()`
- Prefer `stackalloc` or `ArrayPool` over heap allocations in tight loops

### Minimum CodeQL / Static-Analysis Standards (always follow)
These are the patterns CodeQL flags as `cs/useless-assignment-to-local` and
`cs/local-not-disposed`. Apply them everywhere — `src/`, `tests/`,
`benchmarks/`, and example projects:

1. **Dispose every locally-created `IDisposable` deterministically.** Use
   `using var x = new T()` (or `await using var` for `IAsyncDisposable`)
   instead of bare `var x = new T()`. This includes `CancellationTokenSource`
   — even in tests where the process is about to exit.
2. **For locally-created streams in `IAsyncEnumerable` methods, prefer
   `await using` at the declaration site** rather than disposing in a
   `finally` block. CodeQL cannot trace disposal through iterator state
   machines, and the `await using` form also guarantees disposal if a later
   constructor (e.g. `PipeReader.Create`) throws before the `try` block.
3. **Never write `var _ = expr;`.** If the value is genuinely discarded,
   write `_ = expr;` (no `var`). If the value is used, name it.
4. **Never write `foreach (var _name in source)` for an unused loop
   variable.** Use `foreach (var _ in source)` — the discard pattern.
5. **Don't write redundant null assertions after the variable has already
   been dereferenced.** `Assert.True(x is not null)` *after* `x.ToList()`
   tells CodeQL that `x` could have been null at the prior dereference; it
   either adds nothing (the dereference would have NRE'd) or it masks the
   real bug. Assert on the actual outcome (`Assert.Equal(5, result.Count)`).

## Performance Optimization Lessons

### How to measure

- **Only the same-runner A/B counts.** The PR benchmark job builds the PR base in a worktree and runs base and head back to back across all comparison groups (`Sep`, `Sep AVX2`, `Streaming`, `PipeReader`, `Fixed-Width PipeReader`, and `JSONL PipeReader`), posting each pair plus `Throughput` in the PR benchmark comment. GitHub-hosted runners land on different CPUs from run to run (EPYC 7763 Zen 3 without AVX-512, EPYC 9V74 Zen 4, Xeon 6973P-C all seen within a week), so numbers from different runs, from the published docs, or from a laptop are not comparable. Unchanged controls (such as Sep's own number or `ParseFromByteSpan`) should agree within a few percent between base and head; if not, the runner was unstable and the run should be repeated.
- **Read the full PR benchmark report before recommending or merging any PR.** A green `Run Performance Benchmarks` check only means the job did not crash — it never proves there is no regression. Whenever a PR triggers the benchmark workflow (`src/`, `benchmarks/`, build props), inspect **every table** in the PR benchmark comment (`Throughput`, `Sep`, `Sep AVX2`, `Streaming`, `PipeReader`, `Fixed-Width PipeReader`, `JSONL PipeReader`) before calling the PR merge-ready:
  1. Check **latency (`Mean` / `Ratio`)** regressions against base on the same runner.
  2. Check **`Allocated` bytes** on every row — treat even small fixed allocation increases (e.g., `+8 B` / `+32 B` on low-allocation span/streaming/pipe readers) or large per-row allocation spikes as findings to investigate.
  3. Check **GC generations (`Gen0` / `Gen1` / `Gen2`) and diagnoser anomalies** — unexpected `Gen1`/`Gen2` spikes, `-` / `0 B` on allocating methods, or wildly truncated `Allocated` numbers are signals of allocation pressure or `MemoryDiagnoser` corruption and must be investigated rather than ignored.
  4. Fix any real regression or explicitly explain and document accepted trade-offs in the PR before merging.
- Local laptop runs are too noisy for effects under ~20%: Sep drifted 25% between consecutive local runs while the same-runner job resolved a 3% change. The same-runner A/B caught a 14% regression that three local trials had read as an improvement.
- Cheap way to test a per-row hypothesis: sweep the row/column split at constant cell count (50000x5, 10000x25, 2500x100). If the ratio to Sep tracks row count, the cost is per-row, not per-byte.

### What Works

The timings and percentages in these implementation notes describe historical experiments, not current API guarantees. Some used the legacy count-only fixture described below, whose library options differed; they do not establish a fair current library ranking or a baseline for the corrected fixture.

- **Scan-ahead row batches** (`CsvRowBatchScanner`): one SIMD pass fills a pooled `ends` buffer with many rows' column ends (ends-only encoding, absolute offsets, a sentinel per row) and `MoveNext` only advances an index. Per-row entry into the parser was ~58 ns against Sep's ~15 ns and was the entire gap at 5-25 columns.
- **Inline "quotes but no line ending" chunk path**: most chunks in a quoted row have quotes and no newline. Handling them in the dispatch (CLMUL mask, filter, bare append, flip parity) instead of calling the state machine is what made the quoted cases win. A non-inlined call per chunk cancels per-row savings.
- **UTF-16 pack-and-saturate**: pack two `short` vectors into one byte vector with `PackUnsignedSaturate` plus a lane permute, then reuse the byte dispatch. Halves compares per element; loads are identical either way. (An older note said this was abandoned for memory traffic; the same-runner A/B showed -20% unquoted, -15% quoted.) Requires ASCII specials so saturated chars (0xFF / 0x00) can never alias them.
- **64-element chunks on AVX2 for the quoted path** (`Avx2PairLanes`): two 256-bit vectors per chunk halve the per-chunk cost (mask extraction, dispatch, CLMUL) where chunks are dispatched one at a time. Same runner: quoted -13% UTF-16 / -10% UTF-8 on EPYC 7763 (native AVX2), -12% / -13% on EPYC 9V74 with AVX-512 disabled; unquoted unchanged. Selected per quote policy in `Scan`; see "What Doesn't Work" for why the unquoted block keeps single vectors.
- **Vector tail scan**: the elements that do not fill a chunk are copied into a zero-padded stack buffer and scanned with the same compares as a full chunk; zero never equals a special, and the UTF-16 pack turns padding into 0x00.
- **Bare delimiter loops on true locals, count by value**: `Unsafe.Add(ref endsBase, endsCount++) = base + bit` with the count passed *by value* into the inlined append and returned, never by `ref`. An address-taken local is kept in memory by the JIT even after inlining: the Zen 3 profile showed twelve instructions per delimiter with a stack reload, increment, store and bounds check, a memory-carried dependency that Zen 3 pays store-forwarding latency for on every delimiter while Zen 4 and the Xeons hide it. Passing the count by value made the loop register-only: Zen 3 unquoted -18% UTF-8, -12% UTF-16 (same instance, interleaved), from 1.10-1.16x Sep to 0.90-1.01x. The per-chunk reserve makes the unchecked write safe.
- **Profile on the CPU that matters** (`profile-zen3.yml`, manual dispatch): fans out jobs, keeps the ones whose runner matches the requested CPU, samples the driver under `perf`, resolves samples against the perf map and dumps the hot methods' code from `/proc/<pid>/mem` for a per-instruction listing (perf's own JIT support cannot see the runtime's code heap). With `compare_ref` it also interleaves base and head timings on that instance: an on-demand A/B for a chosen CPU instead of the runner lottery.
- **Delegated error diagnostics**: when the scanner detects a violation it stops and the reader re-parses that row with `ParseRow`, so exceptions, messages and positions stay byte-identical without duplicating diagnostics code.
- **Pooled buffers behind a class** (`PooledColumnEnds`, `CsvRowBatchCursor`): the reader struct is copied by `foreach` and disposed per copy; a class with an idempotent return prevents double-returning arrays to `ArrayPool`, which otherwise hands the same array to two owners.
- **CLMUL-based quote handling**: PCLMULQDQ prefix XOR for branchless in-quotes masks.
- **Compile-time specialization**: `TQuotePolicy`, `TTrack` and the element type let the JIT eliminate dead paths.
- **`AppendColumn` method** (`CsvRowParser`): the JIT already optimizes it well; don't try to "improve" it.
- **ArrayPool for buffer reuse** (`CsvCharToByteBinderAdapter` uses `ArrayPool<byte>.Shared` for char-to-byte conversion buffers) and **stackalloc for small arrays**: column byte lengths use stackalloc up to 128 columns (`MAX_STACK_ALLOC_COLUMNS`).

### What Doesn't Work

Attempted optimizations that caused regressions, all caught by the same-runner A/B:

1. **Early exit on a combined mask**: the unquoted block loop tested `d0 | le0` and broke whenever vector 0 held any delimiter, which on dense CSV is always, so the whole block's loads and compares were discarded and redone. Combine masks before a branch only when the combined event is rare.

2. **Per-delimiter stores through a `ref` parameter in the block path**: routing the no-newline block through a helper that stored `currentStart` per delimiter and did a popcount per vector regressed unquoted 10k x 25 by 14% (540 us to 617 us). Keep validation on a cold path behind one `HasValue` branch per block.

3. **Batch validation with PopCount** per vector adds overhead over one check per block; the per-delimiter check in `AppendColumn` is already well optimized by the JIT.

4. **Unsafe.Add for columnEnds writes**: the JIT already eliminates bounds checks it can prove.

5. **Hoisting maxFieldLength checks** into a boolean costs more than the nullable check.

6. **Vector pairs in the unquoted 4-chunk block on AVX2**: four pair chunks plus their line-ending compares plus the broadcast constants exceed the sixteen 256-bit registers, and the spills cost +41% (UTF-8) to +49% (UTF-16) unquoted with AVX-512 disabled on EPYC 9V74, while the same pairs gained 12-13% on the quoted path. Width is chosen per quote policy; keep register pressure in mind before widening any unrolled block.

8. **Vector pairs in a two-chunk unquoted block on AVX2** (PR #90): same bytes and register footprint as the four-chunk single-vector block, chunks dispatched at 64 elements. Neutral (+1-2%, noise) on an EPYC 9V74 VM running x86-64-v3. Per-chunk overhead is not what limits the unquoted path; its cost is the per-delimiter store loop, which pairing does not change. The Zen 3 gap that motivated it turned out to be the `ref` count in that loop (see "count by value" above): guess less, profile the CPU in question first.

7. **Per-row SIMD entry for short rows**: entering the scanner once per row (context setup, three call levels, tail scan) cost 20-25 ns more per row than the old per-row SIMD on the PipeReader path, 24-28% on 40-byte rows. Batching the pipe reader through the cursor removed the per-row entry and made the path 13-25% faster than before instead (three runners). Structure (per row vs per batch) beats trimming the entry.

**Key insight**: the .NET JIT is very good at simple, idiomatic code. Structure (what runs per row vs per chunk vs per byte, what stays inline) moves the numbers; micro-tricks mostly don't.

### Historical Benchmark Reference (Sep 0.17.1)

The [2026-10-23 CI report, Base `cba2bcd`](https://github.com/KoalaFacts/HeroParser/pull/156#issuecomment-6355972696) measured the legacy 10,000-row × 25-column count-only fixture on AMD EPYC 7763 (AVX2), Ubuntu 24.04.5, .NET 10.0.13 / SDK 10.0.402, BenchmarkDotNet 0.15.8:

| Input | Unquoted mean | Quoted mean | Allocated per operation |
|---|---:|---:|---:|
| HeroParser UTF-8 | 588.9 µs | 746.9 µs | 176 B |
| HeroParser UTF-16 | 666.0 µs | 853.0 µs | 176 B |

Input generation and encoding occurred outside timing; the methods summed column counts without decoding every field, typed materialization, or I/O. Header defaults and unquoted quote-policy settings differed between libraries. These are historical observations, not a fair ranking or a fixed allocation promise. The corrected fixture requires a new baseline; it cannot establish a parser improvement by comparison with this table. Full scope, competitor data, and run commands are in [docs/benchmarks.md](docs/benchmarks.md).

UTF-8 and UTF-16 span APIs are both supported directly; UTF-16 is not deprecated. Prefer the representation already available to avoid an unnecessary encoding conversion. Typed binding, string decoding, streaming, and cold pool growth have separate allocation profiles.

## Architecture Overview

### SIMD Parsing Pipeline (Read Path)
```
Input (UTF-8 bytes) → BOM detection → Row Scanner (SIMD) → Column Extraction → Binding → Records
                                         │
                                ┌────────┴─────────┐
                                │ AVX-512          │  (64-byte chunks)
                                │ AVX2             │  (32-byte / 64-byte paired chunks)
                                │ AdvSimd/Vector128│  (16-byte chunks, incl. ARM64)
                                │ Scalar           │  (fallback when SIMD unavailable)
                                └──────────────────┘
```
- **Scan-ahead scanner** (`CsvRowBatchScanner` + `CsvRowBatchCursor`): one SIMD pass records a batch of rows' column ends into a pooled buffer; the cursor drives the batch / refill / fallback protocol for the span readers, the streaming readers (`CsvAsyncStreamReader`, `CsvMultiSchemaStreamingRecordReader`) and the pipe reader (`CsvPipeSequenceReader`, which `ReadFromPipeReaderAsync` wraps), which scan their buffered window and never emit a partial row mid-stream. The pipe reader batches over a single-segment buffer and falls back to its per-row `ReadOnlySequence` path only for rows that straddle segments. UTF-16 chunks are packed to bytes with saturation and share the byte dispatch. Errors are delegated to `ParseRow` for identical diagnostics. Used when the delimiter and quote are ASCII and no comment/escape character is set.
- **Per-row parser** (`CsvRowParser.ParseRow`): the one-row contract used by every reader for configurations the batch scanner declines, by the pipe reader for rows that straddle segments, and by the batched readers to re-parse a flagged row so its exception is the same. Its SIMD work is one `CsvRowBatchScanner.Scan` call in single-row mode (`IsSupportedForRow`: ASCII specials, no escape character; a comment character is fine because the parser handles comment lines first). The scalar loop is the oracle for diagnostics and the path for escape characters, non-ASCII specials and SIMD off. Callers size `columnEnds` with `CsvRowBatchScanner.MinEndsCapacity` or the SIMD path is skipped.
- **Column Extraction**: ends-only `columnEnds[]` (sentinel, delimiter positions, row end); `CsvRow<T>` carries a base offset so it can point into a shared batch buffer.
- **Binding**: `ICsvSourceBinder<TElement, T>` maps columns to record properties. Source-generated binders inline type parsing.
- **UTF-16 binding**: `CsvRowBatchScanner` scans chars directly (pack-and-saturate). `CsvCharToByteBinderAdapter` converts a row to UTF-8 via `ArrayPool` + `stackalloc` only when a byte binder serves char input; it is not the UTF-16 scanning path.

### Write Path
```
Records → PropertyAccessor (compiled expression trees) → CsvStreamWriter (buffered) → TextWriter
                                                              │
                                                         Quote analysis (SIMD AVX2/SSE2)
```

### Key Abstractions
- `CsvRowReader<T>` — ref struct row iterator (T = byte or char); batches via `CsvRowBatchCursor`, falls back to `CsvRowParser.ParseRow`
- `CsvRecordReader<TElement, T>` — ref struct that wraps row reader + binder
- `CsvStreamWriter` — buffered writer with `ArrayPool<char>` management
- `CsvAsyncStreamWriter` — async variant with `char[]` + `byte[]` dual buffers
- `ICsvSourceBinder<TElement, T>` — interface for source-generated and reflection binders

## Troubleshooting

### AOT trim warnings
If `dotnet publish -r linux-x64 --self-contained` produces trim warnings:
- Ensure record types use `[GenerateBinder]` attribute
- Reflection-based binding is annotated with `[RequiresUnreferencedCode]` and will warn under trimming

### SIMD fallback behavior
HeroParser auto-detects CPU capabilities at runtime:
- AVX-512 → 64-byte chunk processing (best throughput)
- AVX2 → 32-byte / 64-byte paired chunks (common on modern x64)
- AdvSimd / Vector128 → 16-byte chunks on ARM64 (`AdvSimd`, e.g., Apple Silicon and AWS Graviton) and portable 128-bit hardware SIMD, with branchless 6-step software prefix-XOR quote tracking when `PCLMULQDQ` is unavailable
- Scalar → byte-by-byte fallback when hardware SIMD is unavailable (including scalar WebAssembly)

Set `CsvReadOptions.UseSimdIfAvailable = false` to force scalar mode for debugging.

### Common CI failures
- **Format check fails**: Run `dotnet format` locally and commit the changes
- **CS1591 (missing XML docs)**: Add `<summary>` XML docs to new public members in `src/`
- **IDE0300-0305 (collection init)**: Use `[1, 2, 3]` syntax instead of `new[] { 1, 2, 3 }`
- **TreatWarningsAsErrors**: Any analyzer warning becomes a build error; fix rather than suppress

### PipeReader integration
For streaming from network sockets or HTTP:
```csharp
await foreach (var row in Csv.ReadFromPipeReaderAsync(pipeReader))
{
    // Process row as it arrives
}
```

### Schema inference
Auto-detect column types from CSV data:
```csharp
var schema = Csv.InferSchema(csvData);
// Returns column names, types (Integer, Decimal, Boolean, DateTime, Guid, String), and nullability
```

### CSV/FixedWidth conversion
```csharp
// CSV → Fixed-Width
var fixedWidth = CsvToFixedWidthConverter.Convert(csv, columns);
// Fixed-Width → CSV
var csv = FixedWidthToCsvConverter.Convert(fixedWidthData, columns);
```

### WebAssembly (WASM) & JS Workspace

#### Build & Compile WASM Engine
Compiles C# assemblies to Webcil-wrapped `.wasm` binary modules and copies them directly to the NPM workspace:
```bash
dotnet publish src/HeroParser.Wasm/HeroParser.Wasm.csproj -c Release
```

#### Compile Browser Playground Demo
Builds the client application bundle using Vite+ and Vue 3.6 Vapor:
```bash
# From workspace root
npm install --prefix npm --legacy-peer-deps
npm run build --workspace=browser-demo --legacy-peer-deps
```

#### Version Synchronization
The version number is centrally defined in `Directory.Build.props`. To propagate bumps to NPM `package.json`, snap recipes, installers, and documentation files, run:
```bash
npm run sync-version --prefix npm
```


## Maintenance ledger

Goal: .NET 11 readiness before .NET 11 GA, current dependencies, and docs that stay true. Preparation only: no release, no `<Version>` change. The dated run log lives in the bodies of the maintenance PRs; user-visible changes go in CHANGELOG `[Unreleased]`.

| Id | Item | Why it matters | Status | Evidence |
|---|---|---|---|---|
| M1 | Merging the task's PRs | Nothing lands until a PR is merged | done (2026-11-07: the ruleset reports `current_user_can_bypass: always` for the task's token and #171/#174/#175 merged that way; maintenance PRs merge when the merge conditions hold) | [#169 comment](https://github.com/KoalaFacts/HeroParser/pull/169#issuecomment-6665774085) |
| L3 | Historical-evidence job (`csv-pipe-history.yml`) fails because artifact of run 36732093817 expired | PRs touching its paths fail for a reason unrelated to the change | done (`pull_request` trigger retired; `workflow_dispatch` / `workflow_call` retained) | Artifacts of runs 36732093817 and 36814110508 expired; experiment retired 2026-10-25 |
| L1 | net11.0 target, `global.json` floor, CI on newest 11.0 SDK, NuGet consumer check, dependency upgrades | Users can build and run on .NET 11 | done (#167, `2309336`); #162 closed as superseded | 4739 tests on net10.0/net11.0 |
| H1 | Docs checker (`check-docs.ts`), AGENTS.md as pointer, skill copies in sync, broken links fixed | Docs cannot silently rot | done ([#169](https://github.com/KoalaFacts/HeroParser/pull/169), `ae0b8f1`) | 15 checker tests; 49 Markdown files pass; docs 564,459 → 554,987 bytes (49 files) |
| H2 | `advance-heroparser` skill: the task's goal, gate, work order and authority from the owner's project rules | Every run follows the same written rules | done ([#190](https://github.com/KoalaFacts/HeroParser/pull/190), `3089f8a`) | `check-docs` 51 files OK |
| D1 | Browser demo deploy under the .NET 11 SDK: install `wasm-tools-net10` (the Wasm project targets net10.0) and validate the demo on PRs without deploying | The live demo stopped updating after #167 (NETSDK1147) | done ([#168](https://github.com/KoalaFacts/HeroParser/pull/168), `7def5de`) | Verifier PASS on `cc03b46`: NETSDK1147 reproduced with `wasm-tools`, publish + demo build pass with `wasm-tools-net10` |
| L2 | C# snippets in README.md and docs/*.md compile in CI | Copy-pasted examples work | done ([#170](https://github.com/KoalaFacts/HeroParser/pull/170), `a95ad33`) | 12 checker tests; 193 snippets compile (README.md + 6 guides), 5 marked partial; ~300 errors on the first run |
| L4 | After .NET 11 GA: GA SDK in CI, `global.json` floor to GA, stable BenchmarkDotNet 0.16.x, drop "RC" wording | 2.9.0 release gate | done ([#194](https://github.com/KoalaFacts/HeroParser/pull/194), `659fcda`; .NET 11.0.0 / SDK 11.0.100 GA 2026-11-10). BenchmarkDotNet stays on 0.16.0-preview.2: no stable 0.16.x on NuGet yet — move when one ships (L6) | Release build + tests on SDK 11.0.100, all four TFMs |
| L5 | `AnalysisLevel=latest-all` sweep on .NET 11 | Catch obsoletions before GA | done (fixes L5a–L5n; re-sweep 2026-11-14 on `cfc4671`, SDK 11.0.100, `src/HeroParser` net11.0) | 0 SYSLIB/CS obsoletions. Remaining diagnostics are intentionally left: CA1305 on `int.ToString`/`TryFormat` of non-negative counts and indices (`XlsxWriter`, `CsvValidator` Expected/Actual: digits are ASCII on every culture, only the negative sign varies); CA1307 on `char` overloads of `IndexOf`/`Contains`/`StartsWith` (already ordinal); CA1849 `Utf8JsonWriter.Flush()` in `JsonlStreamWriter` (writes to an in-memory `ArrayBufferWriter`, no I/O); CA1065 on row indexers and `CsvColumn.ToString` (deliberate API contract); CA2000 in `CreateDataReader` / CA2213 on `PooledColumnEnds` fields (false positives: disposed in `catch` / `Return()` in `DisposeAsync`). Generators: CA1310 `EndsWith("?")` on type names and CA1305 on non-negative indices |
| L5a | `MapFromToolCall` bound string arguments with the current culture (de-DE `"1.5"` → 15) | Correct values from LLM tool calls on non-English servers | done ([#171](https://github.com/KoalaFacts/HeroParser/pull/171), `21facc6`) | 5 new tests, 4744/4744 on net10.0/net11.0 |
| L5b | `GenerateContextCard` formatted numbers in the current culture (de-DE `[1.500,25 to 2.500,75]`); `LlmRepair.RepairText` matched the ```` ``` ```` fence linguistically (U+00AD ignored, first line dropped) | Prompt text and repaired CSV do not depend on the server locale | done ([#174](https://github.com/KoalaFacts/HeroParser/pull/174), `ad5b714`) | 8 new tests (6 failed first), 4747/4747 on net10.0/net11.0. |
| L5c | `[Validate]` range checks in the writers (`WriteValidationRunner`) and HTB read converted with the current culture (de-DE `"2.75"` → 275) | Strict write validation agrees with the writer's `Culture` and with the read side | done ([#175](https://github.com/KoalaFacts/HeroParser/pull/175), `12f9abf`) | 11 new tests (8 failed first), 4750/4750 on net10.0/net11.0. HTB's non-numeric `Range` text: L5p (message culture: L5m) |
| L5e | Path readers left the file open when configuration validation failed (multi-schema `FromFile`, HTB, JSONL) | No leaked handles on invalid options | done ([#177](https://github.com/KoalaFacts/HeroParser/pull/177), `f5b0fc8`) | 9 tests; 7/9 fail on old `src` |
| L5f | Integer discriminators (`MapRecord<T>(int)`, `DiscriminatorKey.FromInt`, `[CsvSchemaMapping(int, …)]`, the dispatcher generator) were formatted with the current culture: `-1` became `−1` (U+2212) and never matched | Negative integer discriminators match on every culture and generated dispatchers compile | done ([#178](https://github.com/KoalaFacts/HeroParser/pull/178), `1d84940`) | 5 tests (3 HeroParser.Tests, 2 Generators.Tests), each failing on old `src` |
| L5g | Source generators wrote `[Validate(RangeMin/RangeMax)]` bounds with the build culture: under de-DE `RangeMax = 999.99` became `999,99m` and the user's project failed to compile; the generated LLM schema had `"minimum": 0,5` | Records with fractional or negative range bounds compile on every build machine and the schema is valid JSON | done ([#179](https://github.com/KoalaFacts/HeroParser/pull/179)) | 4 `GeneratorCultureTests` (2 failed on old `src`); scratch project fails under de-DE on `main`, compiles and reads here |
| L5h | Generated JSONL binders parsed `DateOnly`/`TimeOnly` with the runtime culture: under th-TH `"2024-01-15"` read as 15 January 1481 | Generated JSONL reads ISO dates and times as System.Text.Json does, on every culture (non-ISO input stays accepted, as before) | done ([#180](https://github.com/KoalaFacts/HeroParser/pull/180), `70742b3`) | `JsonlGeneratedBinderCultureTests` fail on old `src` |
| L5i | `[GenerateBinder]` records with a `TimeZoneInfo` or `ReadOnlyMemory<char>` property failed to compile (CS0029/CS0023): the shared support list accepted both but no generator converts them | A record with an unconvertible property builds; the generators report their unsupported-type warning (HERO001/HERO002/HERO101) instead | done ([#181](https://github.com/KoalaFacts/HeroParser/pull/181), `f1953a6`) | `TabularOnlyTypeGeneratorTests` cases fail on old `src` |
| L5j | `[GenerateBinder]` records with a nullable enum property (`MyEnum?`) failed to compile (CS0453): the CSV, Fixed-Width and JSONL generators passed `MyEnum?` to `TryParseEnum<TEnum>` | Nullable enum properties work with generated binders | done ([#183](https://github.com/KoalaFacts/HeroParser/pull/183), `fdd86c6`) | `NullableEnumGeneratorTests` + `GeneratedNullableEnumBindingTests` (fail to build on old `src`) |
| L5l-a | `Csv.Validate` / `ValidateFileAsync` took header names from the raw CSV text: a quoted header `"Name"` failed `RequiredHeaders = ["Name"]` and `Headers` kept the quotes | Files with quoted headers (common in exports) validate; quoting follows `ParseOptions` | done ([#185](https://github.com/KoalaFacts/HeroParser/pull/185), `8843821`) | `CsvStreamingValidationTests` quoted-header cases fail on old `src`; follow-ups L5l-b..d: #187 (HTB converter), #186 (DataReader), #188 (Wasm) |
| L5k | Schema inference, `CsvToFixedWidthConverter` and the CLI (`schema`, `profile`, `convert`, AI row batches) used a field's raw CSV text: quoted headers kept their quotes, `"30"` inferred as `String`, the CLI `schema` emitted `[TabularMap(Name = "\"Product Name\"")]` | Quoted CSV (common in exports) infers, converts and profiles by its values | done ([#184](https://github.com/KoalaFacts/HeroParser/pull/184), `7da9319`) | 5 new tests fail on old `src`; native AOT CLI on a real quoted CSV |
| L5l-c | `Csv.CreateDataReader` reported quoted header names with their quotes (`GetName`, `GetOrdinal`, `GetSchemaTable`), so lookups and bulk-copy mappings by the plain name failed | Database loads from exports with quoted headers map columns by name | done ([#186](https://github.com/KoalaFacts/HeroParser/pull/186), `8272fc3`) | `CsvDataReaderTests` quoted-header cases: 6/8 fail on old `src` |
| L5l-b | `CsvToHtbConverter` took header names and values from the raw CSV text, so quoted headers did not map and quoted values kept their quotes in the HTB output | CSV with quoted fields converts to HTB by its values | done ([#187](https://github.com/KoalaFacts/HeroParser/pull/187), `92cbbb6`) | New converter tests fail on old `src` |
| L5l-d | npm package `readCsv` (Wasm `ParseCsvToJson`) returned raw CSV text: quoted headers became object keys with the quotes in them (`record.Name` was `undefined`) and values kept their quotes | Browser and Node users get unquoted keys and values | done ([#188](https://github.com/KoalaFacts/HeroParser/pull/188), `dca8035`) | `test-wasm.js` Test 2b fails on old `src` |
| L5l-e | `CsvToHtbConverter` wrote a quoted empty field (`""`) in a nullable typed column as a parse failure instead of null (follow-up from #187's verifier) | Exports that quote every field, empty ones included, convert to HTB | done ([#193](https://github.com/KoalaFacts/HeroParser/pull/193), `7d6c0c3`) | 3 `HtbConversionTests` (sync, async, non-nullable) fail on old `src` |
| C1 | The CLI (`dotnet tool` and native binary) printed .NET errors as resource keys (`Inspection failed: IO_FileExists_Name, <path>`) because the Release build set `UseSystemResourceKeys` | Users read an error sentence, not a key | done ([#196](https://github.com/KoalaFacts/HeroParser/pull/196), `b88c33e`) | `CliRuntimeConfigTests` fails on old `src`; native binary prints `The file '<path>' already exists.` |
| L5m | Validation messages formatted numbers with the current culture (de-DE "value 1234,5 exceeds maximum 100,5") in `PropertyValidationRunner`, `WriteValidationRunner`, HTB Strict read and `MapFromToolCall` (L5c open note) | Messages read the same on every server and match the invariant numbers elsewhere | done ([#199](https://github.com/KoalaFacts/HeroParser/pull/199), `0fd20ec`) | 18 tests in `ValidationMessageCultureTests` (12 failed first under de-DE/fr-FR). Generated binders' range messages are #179's scope |
| L5n | Size/limit error messages used `:N0` with the current culture (de-DE "1.048.576", fr-FR "1 048 576") in 24 library messages: CSV (`CsvReadOptions`, `CsvException`, `Csv.Read`, `Csv.PipeReader`, multi-schema streaming, `CsvValidator.File`), Fixed-Width (`FixedWidthReadOptions`, async stream reader) and JSONL (line readers, record readers, `JsonlStreamWriter`) | Same messages on every server | done ([#200](https://github.com/KoalaFacts/HeroParser/pull/200), `cfc4671`) | `LimitMessageCultureTests`: 14/21 fail on old `src` (de-DE, fr-FR). The CLI's own `:N0` output (`inspect`, `profile`) is console display and stays in the user's culture |
| L5o | `Excel.Read<T>().WithCulture(...)` parsed numeric cells (stored in invariant notation) with the reader's culture: de-DE `1234.5` → `12345`, fr-FR / sv-SE failed to parse | Spreadsheets read with a regional culture bind the numbers Excel stored | done ([#204](https://github.com/KoalaFacts/HeroParser/pull/204), `48c7af2`) | `ExcelReadCultureTests`: 5/8 fail on old `src`. Date cells (ISO text) already bind under th-TH, ar-SA, fa-IR, de-DE: `ExcelReadDateCultureTests` pins it |
| L5p | HTB Strict/Lenient read threw a raw `FormatException` for a range-validated `string` property holding `""`, whitespace or `n/a` (L5c open note) | HTB files with empty text in a range-checked column read instead of failing | done ([#216](https://github.com/KoalaFacts/HeroParser/pull/216), `aa8524b`) | `HtbTests` non-numeric range cases: 4/4 fail on `main` `7431184` |
| L6 | Dependency upkeep (NuGet, npm) | Security and currency | ongoing (2026-11-16: Dependabot #206 (CodeAnalysis 5.12.0), #207 (Pipelines 11.0.0 on `net8`–`net10`), #208 (SourceLink 11.0.100, still warns `System.IO.Hashing 11.0.0 doesn't support net8.0/net9.0`) closed as held back; latest: `System.IO.Pipelines` 11.0.0 on `net11.0` / 10.0.15 on `net8.0`–`net10.0`, `SourceLink` 10.0.404, `TrxReport` 2.5.3, `Sep` 0.18.0 and `CsvHelper` 34.1.0 in benchmarks, `Microsoft.Diagnostics.Tracing.TraceEvent` 4.0.0 in `CsvPipeDiagnostics`) | Held back: `Microsoft.CodeAnalysis.CSharp` 5.9.0 in the generator (raising it raises the consumer's minimum compiler), `System.IO.Pipelines` 11.0.0 for `net8/9/10` targets (keeps `net8/9/10` consumers off an 11.0 package), `Microsoft.SourceLink.GitHub` 11.0.100 (pulls `System.IO.Hashing` 11.0.0 across `net8.0`/`net9.0` targets and triggers unsupported-TFM warnings); `onnxruntime-web` 1.20.1 (override + postinstall patches), TypeScript 6.x until vue-tsc supports 7 |
| L7 | Docs accuracy audit, one area per PR (README, docs/*.md, npm README, demo text, workflows README) | Docs match the code | in progress | npm package README: done ([#172](https://github.com/KoalaFacts/HeroParser/pull/172), `b239600`). Benchmarks & workflows READMEs: `CsvHelper` v34.0.0 in `docs/benchmarks.md`, retired `csv-pipe-history.yml` PR trigger in `.github/workflows/README.md`. SIMD claims: done ([#173](https://github.com/KoalaFacts/HeroParser/pull/173), `a1729fe`) — README.md, CLAUDE.md (pipeline diagram, "SIMD fallback behavior") and the CSV guide claimed ARM NEON SIMD, but the parser's SIMD paths use only x86 AVX2/AVX-512 (`CsvRowBatchScanner`) and SSE2+ (`CsvWriterQuoting`); `Hardware.cs` only reports NEON. ARM64 and WebAssembly run the scalar paths |
| W1 | npm package: `writeCsv`/`writeFixedWidth` return `stringWriter.ToString()` before the writer is disposed (`HeroParserWasm.cs`), so buffered output is lost (README Quick Start 4 returns `""`; 5000 rows gave 4720 of 5001 lines); `readExcel` with `hasHeader` drops the header and the first data row | The npm package writes empty or truncated output and misreads Excel headers | done ([#191](https://github.com/KoalaFacts/HeroParser/pull/191), `235c773`) | Found by the #172 verifier on main `12f9abf`; `test-wasm.js` covers only the read functions |
| C2 | CSV parse errors from generated binders said the row, column and value twice (`... at row 3, column 2. Value: 'x' Value: 'x'`); the fluent-map binder put the value in untruncated (5,000-char field → 5,170-char message) | Error messages read cleanly and stay bounded | done ([#209](https://github.com/KoalaFacts/HeroParser/pull/209), `d27a58d`) | `ParseErrorMessageTests`: 5/5 fail on `main` `a4a245a` |
| E1 | `Excel.Read<T>().WithCulture("fa-IR" / "ar-SA" / "he-IL")` fails on negative non-integer numeric cells: these cultures' negative sign is not a bare `-` (U+200E U+2212, U+061C `-`, U+200E `-`) and `decimal`/`double` binders parse with the culture, while integer binders parse invariantly, so no single text form of the stored `-1.5` satisfies both | Spreadsheets with negative amounts read under those cultures | done ([#210](https://github.com/KoalaFacts/HeroParser/pull/210) CSV and Excel; [#211](https://github.com/KoalaFacts/HeroParser/pull/211) E1b Fixed-Width; [#212](https://github.com/KoalaFacts/HeroParser/pull/212) E1c range validation) — decided under the decision policy: number parsing also accepts the ASCII `-` when the culture's sign is a bidi-marked minus (`CultureNumberParser`) | Reproduced 2026-11-16 on `a4a245a`; `AsciiMinusCultureTests` + `ExcelReadCultureTests`: 15/31 fail on `main` `d27a58d`; `FixedWidthAsciiMinusCultureTests`: 9/19 fail on #210's head (generated text/stream and attribute-only binders; the fluent-map cases already passed there); `ValidationAsciiMinusCultureTests`: 15/21 fail on `main` `76e7949` (`-5` passed `.Range(0, 100)`) |
| M2 | `submit-nuget` (Automatic Dependency Submission, a repository setting) failed on every branch and `main` from 2026-11-08 08:40 UTC: the downloaded `component-detection` binary was not executable | A failed hosted check on every PR head blocks merging | done (transient: passed again on #191 at 13:43 UTC with no settings change; if it recurs: turn the setting off, or treat a `submit-nuget` failure that also fails on `main` as non-blocking) | [#181 comment](https://github.com/KoalaFacts/HeroParser/pull/181#issuecomment-6720021379) |
| R1 | 2.10.0 release ([#227](https://github.com/KoalaFacts/HeroParser/pull/227)): release-prep + Codex review fixes ready; dispatch `Create Release` `2.10.0` next | Users get the 2.10 features (ARM64 and Vector128 SIMD, O(1) `PipeReader` streaming, incremental Fixed-Width async streaming, compression, DataReader export, extended types, npm exports) | ready (owner approved Option A on [#221](https://github.com/KoalaFacts/HeroParser/issues/221) — ship `2.10.0` as minor, defer larger breaking changes to `3.0.0`); `#215` (`4b690f7`), `#224`, `#225` (`622c47e`), and `#226` (`9fa2f2b`) merged; `CHANGELOG.md` dated `2026-11-29` and `src/HeroParser/HeroParser.csproj` release notes qualified; local Codex review fixes applied (pre-canceled `FixedWidth` `PipeReader` completion, `FixedWidthAsyncStreamReader` non-blocking decoder with snapshotted O(N) incremental configured-preamble matching, armed short-read `StreamReader`-parity BOM detection, incomplete-preamble EOF flush with original decoder, single EOF fallback invocation, BOM fallback parity, long-preamble buffer growth and logical chunk bound, unpadded 4096-char minimum buffer bucket, atomic `leaseState` guarding all pooled buffers across active stream reads and `Decoder.GetChars` decoding on concurrent disposal, `DefaultDecoder` intact read-boundary decoding via `stagedChars` before growing `buffer` so UTF-8 `N+1` upper bounds never prematurely double buffers that already fit and EOF flush, multi-unit EOF staging across CR and CRLF record boundaries, separate-read trailing CR lookahead and cap-length terminated records with cancellation-safe CR and staged terminator persistence via `ResolveStagedTerminatorAtCapAsync` + `CommitStagedTerminator`, cancellation checks before stream refills and post-read/pre-publish cancellation preserving read bytes and atomic fixed-length header and skip source line tracking, unbounded-record `CreateDeserializationStreamReader` (`Array.MaxLength`) for typed async file/stream reads while keeping the 128 Mi raw stream cap, fixed-length partial header validation and `MaxRecordCount` EOF trailing-partial parity across span, stream, and pipe readers and physical-line header semantics (`SkipEmptyLines` after header, never before) across span, stream, pipe, and `ExtractHeaderRowText` and `FromPipeReaderAsync` terminal EOF `completed` guard and zero-copy borrowed UTF-8 byte-offset and decoded char-offset header-name validation via `TryReadHeaderRowAsync`/`ConsumeCapturedHeaderRow` honoring all `FieldAlignment` modes and multibyte UTF-8 `PadChar` parity with `FixedWidthByteSpanRow.GetField(..., char, ...)` and UTF-8 byte-offset preservation alongside cached-per-input `ResolveEffectivePipeEncoding` (`Preamble.SequenceEqual(utf8Bom)`) + zero-allocation valid-UTF-8 `AreAllFieldsValidUtf8` byte fast path + pooled/`stackalloc` `BindDecodedBytes` in `FixedWidthDescriptorBinder`/`FixedWidthRecordBinder` decoding raw byte slices then trimming padding after decoding for all non-default UTF-8 fallbacks + stream BOM parity (including UTF-8 BOM stripping with `Encoding.Latin1`/`Encoding.ASCII`) and full-header invalid-UTF-8 validation in `InlineFixedWidthMapWrapper` plus line-mode-only stream delegation (`!options.RecordLength.HasValue`), decoder-only-safe `IsAsciiNewlineCompatible`, O(1)-resume multi-segment UTF-16/UTF-32/custom non-UTF-8 BOM stripping via `TryProcessNonUtf8Bom` (`nonUtf8BomMatched`, `nonUtf8BomStartPosition`, `nonUtf8BomResumePosition`) forwarded from both builder and static `FixedWidth.DeserializeRecordsAsync<T>` preserving fixed-length UTF-16/MBCS byte framing, immediate `PipeReader` completion on terminal `MaxInputSize`/`MaxRowCount`/fast-path/`FixedWidthException`/`CsvException`/`IOException` failures before `MoveNextAsync()` throws, `leaveOpen: true` + explicit `CompleteAsync()`, post-progress cancellation recheck and null-before-return buffer resize in `FixedWidthRecordBinder`, logical `readChunkSize` preservation, O(N) incremental scan, `stream.CanRead` check, `DecoderNLS` zero-growth bound, synchronous `FixedWidthDataReader` and failed `CreateDataReader` disposal via internal `FixedWidthAsyncStreamReader.Dispose`, extracted shared `PipePendingRead<TOwner>` (`IPipePendingReadHost` with `HasCompletedPipeReader`) using `UnsafeOnCompleted` + zero-alloc `callbackExecutionContext`/`registeringThreadId` flow restoration (eliminating real-`Pipe` 48 B/read closure allocations) + `PendingMoveNext` with O(1) stack trampoline and `TryEnsureSufficientExecutionStack` async-continuation fallback and atomic single-invoke `PipeSynchronizationContextContinuation` `SynchronizationContext.Post` thread-pool fallback for `PipeScheduler.Inline` and outer-try-catch completion publishing and `TryRegisterAwaiterLoop` registration-failure handling with `HANDOFF_ABORTED`/`HANDOFF_CALLBACK_ACTIVE`/`HANDOFF_ABORT_REQUESTED`/`HANDOFF_ABORT_DRAINING`/`HANDOFF_ABORT_DELAYED_DRAIN`/`HANDOFF_ABORT_DRAINING_NOTIFIED` dispatch-then-throw race and lost-wakeup guard and throwing-`CancelPendingRead()` drain preservation, deferred already-parsed row replay bypassing `TryMoveNextBorrowedRow` while `hasDeferredResult` is set, post-materialization commit of `bufferedData`/`firstLineEmitted`/`lineNumber` in `JsonlPipeLineReader`, queued/delayed/disposed-JSONL/in-flight/2nd-read-abort/pre-registration-throw read draining across CSV/Fixed-Width/JSONL (`DrainOrDeferPendingAwaiter` + `TryDrainCompleted`), and atomic pending-read drain guard (`TryBeginAbortDrain`), `MoveNextSlowScope` and `DisposeScope` and `CreateRowScope` and `CallbackScope` CoreCLR context isolation across buffered `AdvanceTo` and `DisposeAsync` including pending and completed `IValueTaskSource` `CompleteAsync` unwrapping in both enumerators and sequence readers and callbacks under `SuppressFlow` and custom `MemoryManager` segments and `SynchronizationContext`, throwing-`AdvanceTo` `CompleteAsync` recovery, terminal `completed` flag on enumerator disposal, pooled-buffer ownership preservation and `ValueTask` fault surfacing on failed multi-segment row copy, state clearing before `AdvanceTo` and `finally` resource cleanup on disposal, synchronous post-read and pre-publish cancellation checks and immediate skip-progress commit before publishing CSV, Fixed-Width (including EOF partial header), and JSONL `PipeReader` rows, single-pass partial Fixed-Width refill, single-scan incomplete JSONL refills and oversized fast-path `LineTooLong` preservation via `TakeBufferedResult`, `ExecutionContext.Run` and `SuppressFlow` handoff preservation, atomic completion publication, `AsyncValueTaskMethodBuilder` cancellation fidelity on `CancelPendingRead`, linked-CTS disposal on synchronous `CompleteAsync` throw, `OutOfMemoryException` fault propagation with CodeQL `cs/catch-of-all-exceptions` guards eliminating `.NET 11` `runtime-async=on` suspending-read allocations across CSV, Fixed-Width, and JSONL `PipeReader` pipelines, progress-before-yield in `FixedWidthRecordBinder`, deterministic multi-chunk `ScriptedChunkPipeReader` accounting test, focused split into `FixedWidthAndJsonlPipeAllocationTests`, `FixedWidthAndJsonlPipeLifecycleTests`, and `FixedWidthPipeReaderParsingTests`, 100k `JsonlPipeReaderBenchmarks` fairness coverage, benchmark CI error-preserving `.base-expected` guard and error-preserving `deploy-benchmarks` version extraction, `CsvPipeSequenceReader` XML doc) | Local gate (Release): `5,315` of `5,315` `HeroParser.Tests` passed on `net10.0` and `5,324` of `5,324` passed on `net11.0` (including `PipeReaders_SuspendingReads_ZeroPerRowGrowth`, real-`Pipe` suspended-read zero-closure allocation tests across JSONL/Fixed-Width/CSV, 30,000-row `PipeScheduler.Inline` no-stack-overflow test, throwing-`SynchronizationContext` single-invocation thread-pool fallback delivery tests, queued, real-pipe wrapper drain-on-queued-throw, delayed-delivery real-pipe wrapper drain, disposed-JSONL delayed drain, concurrent-dispose/delayed-delivery wakeup stress test, throwing-`CancelPendingRead` drain-for-reuse test, JSONL copy-interruption retry line/BOM preservation test, terminal read-failure & CSV buffered fast-path `MaxRowCount` pre-throw writer-unblock tests, delayed 2nd-read `TryBeginAbortDrain`, throw-before-registering `OnCompleted` one-shot & unconditional retry/JSONL-reopen, active-callback, CSV batch deferred-row order replay, pending-second-read-drain, and drain-oncompleted-throw `OnCompleted` dispatch-then-throw race guard tests, 2nd-read `OnCompleted` failure test, deterministic cross-thread suspended fragmented refills, 320-refill O(1) stack trampoline, `ExecutionContext` and `SynchronizationContext` caller isolation across `AdvanceTo`, gated pending and completed `IValueTaskSource` `DisposeAsync` on enumerators and `CsvPipeSequenceReader`, throwing-`AdvanceTo` completion recovery, fresh-disposed enumerator terminal `MoveNextAsync`, `SuppressFlow` read callbacks, custom `MemoryManager` segments, failed multi-segment copy buffer ownership and faulted `ValueTask` surfacing, partial Fixed-Width pipe refill, synchronous and suspended `Jsonl` read and CSV/FixedWidth successful-read and decoder-fallback-header cancellation checks, skipped-row cancellation retry parity, JSONL single-scan incomplete refill and oversized fast-path `LineTooLong` and throwing-`AdvanceTo` cleanup, `ExecutionContext` and `SuppressFlow` callback handoff preservation, `OutOfMemoryException` fault completion, linked-CTS disposal verified via `ObjectDisposedException` on synchronous `CompleteAsync` throw, pre-signaled `CancelPendingRead` cancellation token and status fidelity, synchronous `FixedWidthDataReader` and failed `CreateDataReader` disposal on non-pumping `SynchronizationContext`, in-flight `byteBuffer` and active-decoder buffer deferred return on `DisposeAsync`, logical `readChunkSize`, odd fragmented preamble budget, post-comment-skip and post-read/pre-publish cancellation checks preserving rows and staged lookahead LF and skip source line tracking for retry, post-progress cancellation checks, UTF-8 `GetMaxCharCount` buffer non-growth parity, stateless `DefaultDecoder` multibyte read boundaries via `stagedChars` at cap, surrogate-pair and UTF-16LE two-replacement EOF cap overflow, newline and CR/CRLF-split and cap-length terminated record and canceled-CR retry and fixed-length partial header and `MaxRecordCount` trailing-partial and EOF-after-header single-read parity across stream and pipe and `SkipRows` and physical-header + post-header `SkipEmptyLines` and `FromPipeReaderAsync` UTF-8 byte-offset, strict UTF-8 byte-offset/zero-alloc valid ASCII numeric fields/mid-multibyte-slice/BOM/custom-preamble/per-field custom-replacement-fallback/post-decode-padding-trim/cached-preamble/unmapped-header `DecoderFallback` parity, `Encoding.Latin1`/`Encoding.ASCII` UTF-8 BOM stripping, 16 KiB single-segment & multi-segment 1-byte fragmented custom preamble O(N) test, unbounded `CreateDeserializationStreamReader` large-record parity, fixed-length BOM-less & BOM-prefixed UTF-16 via builder & `DeserializeRecordsAsync` & non-ASCII comment multibyte framing, decoder-only encoding stream routing, Latin1 char-offset and non-ASCII comment, UTF-16LE/BE line framing with cached-stream backpressured `CompleteAsync`, multibyte UTF-8 `PadChar`, `Center`/`None` alignment, and max-length range named-header parity, and 100k `JsonlPipeReaderBenchmarks` parity), `216` of `216` `HeroParser.Generators.Tests`, `8` of `8` `HeroParser.Console.Tests`, `0` warnings, `dotnet format --verify-no-changes`, `dotnet pack`, `check-docs`, and `check-doc-snippets` OK; same-machine A/B vs pre-#225 `6f3ac58` (`net10.0`): Fixed-Width `ParseFromPipeReader` dropped from `640,928 B`–`10,400,928 B` to `808 B` (`0` GC; ratio `4.34x`–`5.53x` vs span down to `3.07x`–`4.21x`), JSONL `ParseFromPipeReader` dropped from `930,096 B`–`9,570,096 B` (`1,355.4 μs` / `14,930.7 μs`) to `696 B` (`832.1 μs` / `11,726.1 μs`, `0` GC) |
