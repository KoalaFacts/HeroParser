# HeroParser agent instructions

This file is the single source of development guidance for every coding agent in this repository (Codex, Claude Code and others). `CLAUDE.md` only imports it; `node .github/scripts/check-docs.ts` fails if guidance is copied there.

Before claiming a change works, follow the `verification-first` skill and exercise the product as the `verify-heroparser` skill describes (CLI and AOT binary on real files, Wasm package and browser demo when they change). The scheduled maintenance task also follows the `advance-heroparser` skill (goal, gate, work order, authority). [Skills and agent files](#skills-and-agent-files) says where these live.

## Project

HeroParser is a .NET library that reads and writes CSV, Fixed-Width, Excel, JSONL and HTB, with a source generator, a console rendering engine, the `heroparser` CLI, a WebAssembly npm package and a browser demo.

- C# 14, multi-targeted to net8.0, net9.0, net10.0 and net11.0.
- Minimal dependencies: the library uses only `System.IO.Pipelines`; Excel uses the framework's `System.IO.Compression` and `System.Xml`. The CLI also uses `ModelContextProtocol.Core`, on net10.0 and later only.
- Source generators give reflection-free mapping (application objects still allocate).
- BenchmarkDotNet validates performance.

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
  HeroParser.Benchmarks/       # BenchmarkDotNet perf tests (vs Sep 0.19.0)
  HeroParser.Comparisons/      # Every format against the other .NET libraries; run by hand, not a release requirement
examples/                      # Example projects
docs/                          # User documentation, one page per format; docs/perf/ holds benchmark evidence
npm/                           # npm workspace: WebAssembly package, browser demo, WASM tests
.github/
  workflows/                   # CI, benchmarks, security scan, release, NuGet publish
  scripts/                     # CI scripts, including check-docs.ts (Node 24)
```

User-visible changes go in `CHANGELOG.md` under `[Unreleased]`.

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
dotnet run --project tests/HeroParser.AotTests -c Release -f net11.0

# Check code formatting
dotnet format --verify-no-changes

# Run benchmarks (these projects are multi-targeted, so `dotnet run` needs a framework)
dotnet run -c Release -f net10.0 --project benchmarks/HeroParser.Benchmarks

# Check docs (Node 24+): links, anchors, index, named paths, agent instructions
node .github/scripts/check-docs.ts

# Compile the C# examples in README.md and docs/*.md against the repo's projects
node .github/scripts/check-doc-snippets.ts README.md docs/excel.md   # or no arguments for all pages
```

## Testing

**Test platform**: The test projects run on Microsoft.Testing.Platform rather than VSTest. Practical consequences:
- `global.json` selects the runner (`"test": { "runner": "Microsoft.Testing.Platform" }`); without it `dotnet test` falls back to VSTest and fails on the .NET 10 SDK. It also sets the build SDK (`sdk.version` = the .NET 11 GA floor `11.0.100`, `rollForward: latestFeature`, `allowPrerelease: false`): CI installs the newest SDK on that channel through `.github/actions/setup-dotnet-build-sdk` (setup-dotnet's `A.B.x` resolution). Change the channel there, not in workflows.
- Test projects must set `<OutputType>Exe</OutputType>` — MTP test assemblies are executables. `Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio` and `coverlet.collector` are VSTest-only; don't add them.
- Runner arguments follow `--`: `--filter-trait` (not `--filter`), `--report-trx --report-trx-filename` (not `--logger trx`), `--coverage --coverage-output-format cobertura` (not `--collect "XPlat Code Coverage"`).
- Each test binary is also directly runnable and accepts xunit's native single-dash options, which is handy for debugging: `./HeroParser.Tests -trait Category=Unit -list traits`.

**Every test needs a Category trait**: CI runs this assembly once per category, so a test with no `Category` trait is discovered and reported but never executed by any job — green precisely because it never ran. Mark each test `[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]` or `INTEGRATION`, or put the trait on the class when the whole class is one category. `TestCategoryCoverageTests` enforces this and fails with the offending method names, so an untagged test breaks the build rather than disappearing.

**Preventing hung tests**:
- `tests/HeroParser.Tests/xunit.runner.json` enables `diagnosticMessages` and `longRunningTestSeconds` (10s) so stuck tests emit their method names rather than failing silently, while CI passes `--timeout 5m` to MTP and enforces per-job `timeout-minutes` in `.github/workflows/ci.yml`.
- Async, cancellation, and synchronization tests must bound waits with a finite `TimeSpan` (e.g., `WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)` or linked `CancelAfter`) and annotate the test method with `[Fact(Timeout = 15_000)]`. `tests/HeroParser.Tests/CodeHygieneTests.cs` enforces that `tests/` never contains unbounded `.Wait()` / `.WaitOne()` / `.WaitAsync()` / `.WaitAsync(TestContext.Current.CancellationToken)` calls.
- When adding async or cancellation tests, run them targeted first (`-- --filter-method "..."`) with a short `--timeout` before running the full suite, and pass `--timeout 3m` locally when running full test suites.

**How much to run locally**: in a session with the owner, run the tests the change touches; CI runs the full suite, and `main` must be fully green before a release. The scheduled task runs the full gate in `advance-heroparser`.

**Merging and CI** (owner, 2026-12-22): fast feedback matters more than waiting. Once the local checks for the change pass, merge without waiting for CI or the benchmark report to finish, then read both and fix what they find. A check that has already failed is dealt with before merging. Before a release, every CI check on the release commit must have run and passed.

**CI notes**: CI builds in `Release` configuration across a matrix of 3 OSes (ubuntu, windows, macos) and 4 frameworks (net8.0, net9.0, net10.0, net11.0). Code coverage and benchmarks stay on ubuntu/net10.0 (the LTS target); native AOT publish runs on ubuntu for net10.0 and net11.0 (STS).

## Documentation

User documentation is `README.md` (the docs index) and the pages under `docs/`. API usage examples belong there, not in this file.

**Docs examples compile**: every ```` ```csharp ```` block in README.md and docs/*.md is compiled by `check-doc-snippets.ts` (CI job "Docs Snippets Compile"). Blocks on a page share `using` directives top to bottom and see the page's types. Fix a failing example rather than removing it. Hidden context goes in HTML-comment markers directly above a block — `<!-- snippet: setup ... -->` (inputs the reader supplies), `<!-- snippet: alternatives -->` (paragraphs that are alternatives, each may redeclare a variable), `<!-- snippet: skip <reason> -->` (a deliberate fragment) — or once per page in `<!-- snippet: page-setup ... -->`. The script header documents them.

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
- When a warning points at a real issue, fix the cause; don't silence it with `#pragma warning disable`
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

## API map

Where each area lives and which page documents it. Read the page before changing the area.

| Area | Code | Documentation |
|---|---|---|
| CSV reading and writing | `src/HeroParser/SeparatedValues/` | [docs/csv.md](docs/csv.md) |
| Multi-schema CSV (discriminator column; runtime `WithMultiSchema().WithDiscriminator("Type")` or source-generated `[CsvGenerateDispatcher]`, whose performance relative to runtime dispatch depends on the workload) | `src/HeroParser/SeparatedValues/Reading/Records/MultiSchema/` | [docs/csv.md](docs/csv.md) |
| Delimiter detection (`CsvDelimiterDetector.DetectDelimiter()`, confidence 0-100, UTF-8 and UTF-16) and structural validation (`Csv.Validate()`) | `src/HeroParser/SeparatedValues/Detection/`, `src/HeroParser/SeparatedValues/Validation/` | [docs/csv.md](docs/csv.md) |
| Fixed-Width | `src/HeroParser/FixedWidths/` | [docs/fixed-width.md](docs/fixed-width.md) |
| Excel (.xlsx), no extra dependencies. The internal namespace is `HeroParser.Excels` to avoid a conflict with the `Excel` static class | `src/HeroParser/Excels/` | [docs/excel.md](docs/excel.md) |
| JSONL | `src/HeroParser/JsonLines/` | [docs/jsonl.md](docs/jsonl.md) |
| HTB | `src/HeroParser/Htb/` | [docs/htb.md](docs/htb.md) |
| `DbDataReader` for bulk loading: `Csv.CreateDataReader`, `FixedWidth.CreateDataReader`, `Excel.CreateDataReader` (stream or path) | with each format | the format's page |
| Format conversion | `src/HeroParser/Conversion/` | [docs/cli.md](docs/cli.md) |
| Console engine | `src/HeroParser.Console/` | [docs/console.md](docs/console.md) |
| CLI | `src/HeroParser.Cli/` | [docs/cli.md](docs/cli.md) |
| CLI MCP server (`heroparser mcp`). Standard output carries protocol messages only, so its tools must not write to the console | `src/HeroParser.Cli/Mcp/` | [docs/cli.md](docs/cli.md) |

### Unified attribute system
HeroParser uses concern-separated attributes instead of format-specific ones:
- **`[TabularMap(Name, Index)]`** — column mapping for CSV/Excel
- **`[PositionalMap(Start, Length, End, PadChar, Alignment)]`** — position mapping for FixedWidth
- **`[Parse(Format)]`** — read-side type conversion (e.g., date format)
- **`[Validate(NotNull, NotEmpty, MaxLength, MinLength, RangeMin, RangeMax, Pattern)]`** — bidirectional validation
- **`[Format(WriteFormat, ExcludeIfAllEmpty)]`** — write-side formatting
- **`[GenerateBinder]`** — triggers source generator for the class

Convention-based mapping: unmarked properties default to `TabularMap(Name = propertyName)` for CSV/Excel. FixedWidth requires explicit `[PositionalMap]`.

A single record can have both `[TabularMap]` and `[PositionalMap]` to be read from CSV, Excel, and FixedWidth.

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
- **Scan-ahead scanner** (`CsvRowBatchScanner` + `CsvRowBatchCursor`): one SIMD pass records a batch of rows' column ends into a pooled buffer; the cursor drives the batch / refill / fallback protocol for the span readers, the streaming readers (`CsvAsyncStreamReader`, `CsvMultiSchemaStreamingRecordReader`) and the pipe reader (`CsvPipeSequenceReader`, which `ReadFromPipeReaderAsync` wraps), which scan their buffered window and never emit a partial row mid-stream. The pipe reader batches over one buffer segment at a time and falls back to its per-row `ReadOnlySequence` path only for rows that straddle segments. UTF-16 chunks are packed to bytes with saturation and share the byte dispatch. Errors are delegated to `ParseRow` for identical diagnostics. Used when the delimiter and quote are ASCII and no comment/escape character is set.
- **Per-row parser** (`CsvRowParser.ParseRow`): the one-row contract used by every reader for configurations the batch scanner declines, by the pipe reader for rows that straddle segments, and by the batched readers to re-parse a flagged row so its exception is the same. Its SIMD work is one `CsvRowBatchScanner.Scan` call in single-row mode (`IsSupportedForRow`: ASCII specials, no escape character; a comment character is fine because the parser handles comment lines first). The scalar loop is the oracle for diagnostics and the path for escape characters, non-ASCII specials and SIMD off. Callers size `columnEnds` with `CsvRowBatchScanner.MinEndsCapacity` or the SIMD path is skipped.
- **Column Extraction**: ends-only `columnEnds[]` (sentinel, delimiter positions, row end); `CsvRow<T>` carries a base offset so it can point into a shared batch buffer.
- **Binding**: `ICsvSourceBinder<TElement, T>` maps columns to record properties. Source-generated binders inline type parsing.
- **UTF-16 binding**: `CsvRowBatchScanner` scans chars directly (pack-and-saturate). `CsvCharToByteBinderAdapter` converts a row to UTF-8 via `ArrayPool` + `stackalloc` only when a byte binder serves char input; it is not the UTF-16 scanning path.

### Write Path
```
Records → PropertyAccessor (compiled expression trees) → CsvStreamWriter (buffered) → TextWriter
                                                              │
                                                         Quote analysis (SIMD AVX-512/AVX2/SSE2)
```

### Key Abstractions
- `CsvRowReader<T>` — ref struct row iterator (T = byte or char); batches via `CsvRowBatchCursor`, falls back to `CsvRowParser.ParseRow`
- `CsvRecordReader<TElement, T>` — ref struct that wraps row reader + binder
- `CsvStreamWriter` — buffered writer with `ArrayPool<char>` management
- `CsvAsyncStreamWriter` — async variant with `char[]` + `byte[]` dual buffers
- `ICsvSourceBinder<TElement, T>` — interface for source-generated and reflection binders

## Performance Optimization Lessons

### How to measure

- **Only the same-runner A/B counts.** The PR benchmark job builds the PR base in a worktree and runs base and head back to back across all comparison groups (`Sep`, `Sep AVX2`, `Streaming`, `PipeReader`, `Fixed-Width PipeReader`, and `JSONL PipeReader`), posting each pair plus `Throughput` in the PR benchmark comment. GitHub-hosted runners land on different CPUs from run to run (EPYC 7763 Zen 3 without AVX-512, EPYC 9V74 Zen 4, Xeon 6973P-C all seen within a week), so numbers from different runs, from the published docs, or from a laptop are not comparable. Unchanged controls (such as Sep's own number or `ParseFromByteSpan`) should agree within a few percent between base and head; if not, the runner was unstable and the run should be repeated.
- **Read the full PR benchmark report, after the merge if it isn't ready before.** A green `Run Performance Benchmarks` check only means the job did not crash — it never proves there is no regression. Merging doesn't wait for the report (see "Merging and CI" under Testing), but a PR that claims a speedup states no numbers until its report shows them. Whenever a PR triggers the benchmark workflow (`src/`, `benchmarks/`, build props), inspect **every table** in the PR benchmark comment (`Throughput`, `Sep`, `Sep AVX2`, `Streaming`, `PipeReader`, `Fixed-Width PipeReader`, `JSONL PipeReader`), and finish this before a release:
  1. Check **latency (`Mean` / `Ratio`)** regressions against base on the same runner.
  2. Check **`Allocated` bytes** on every row — treat even small fixed allocation increases (e.g., `+8 B` / `+32 B` on low-allocation span/streaming/pipe readers) or large per-row allocation spikes as findings to investigate.
  3. Check **GC generations (`Gen0` / `Gen1` / `Gen2`) and diagnoser anomalies** — unexpected `Gen1`/`Gen2` spikes, `-` / `0 B` on allocating methods, or wildly truncated `Allocated` numbers are signals of allocation pressure or `MemoryDiagnoser` corruption and must be investigated rather than ignored.
  4. Fix any real regression or explicitly explain and document accepted trade-offs in the PR, in a follow-up PR if this one is already merged.
- Local laptop runs are too noisy for effects under ~20%: Sep drifted 25% between consecutive local runs while the same-runner job resolved a 3% change. The same-runner A/B caught a 14% regression that three local trials had read as an improvement.
- Cheap way to test a per-row hypothesis: sweep the row/column split at constant cell count (50000x5, 10000x25, 2500x100). If the ratio to Sep tracks row count, the cost is per-row, not per-byte.

### What Works

The timings and percentages in these implementation notes describe historical experiments, not current API guarantees. Some used the legacy count-only fixture described in [docs/benchmarks.md](docs/benchmarks.md), whose library options differed; they do not establish a fair current library ranking or a baseline for the corrected fixture.

- **Scan-ahead row batches** (`CsvRowBatchScanner`): one SIMD pass fills a pooled `ends` buffer with many rows' column ends (ends-only encoding, absolute offsets, a sentinel per row) and `MoveNext` only advances an index. Per-row entry into the parser was ~58 ns against Sep's ~15 ns and was the entire gap at 5-25 columns.
- **Inline "quotes but no line ending" chunk path**: most chunks in a quoted row have quotes and no newline. Handling them in the dispatch (CLMUL mask, filter, bare append, flip parity) instead of calling the state machine is what made the quoted cases win. A non-inlined call per chunk cancels per-row savings.
- **UTF-16 pack-and-saturate**: pack two `short` vectors into one byte vector with `PackUnsignedSaturate` plus a lane permute, then reuse the byte dispatch. Halves compares per element; loads are identical either way. (Same-runner A/B: -20% unquoted, -15% quoted.) Requires ASCII specials so saturated chars (0xFF / 0x00) can never alias them.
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

4. **`Unsafe.Add` for the `columnEnds` writes in `CsvRowParser.AppendColumn`**: no gain there, because the JIT already eliminates bounds checks it can prove. The scanner's `AppendDelimiters` loop is the exception and uses it on purpose (see "count by value" above).

5. **Hoisting maxFieldLength checks** into a boolean costs more than the nullable check.

6. **Vector pairs in the unquoted 4-chunk block on AVX2**: four pair chunks plus their line-ending compares plus the broadcast constants exceed the sixteen 256-bit registers, and the spills cost +41% (UTF-8) to +49% (UTF-16) unquoted with AVX-512 disabled on EPYC 9V74, while the same pairs gained 12-13% on the quoted path. Width is chosen per quote policy; keep register pressure in mind before widening any unrolled block.

7. **Per-row SIMD entry for short rows**: entering the scanner once per row (context setup, three call levels, tail scan) cost 20-25 ns more per row than the old per-row SIMD on the PipeReader path, 24-28% on 40-byte rows. Batching the pipe reader through the cursor removed the per-row entry and made the path 13-25% faster than before instead (three runners). Structure (per row vs per batch) beats trimming the entry.

8. **Vector pairs in a two-chunk unquoted block on AVX2** (PR #90): same bytes and register footprint as the four-chunk single-vector block, chunks dispatched at 64 elements. Neutral (+1-2%, noise) on an EPYC 9V74 VM running x86-64-v3. Per-chunk overhead is not what limits the unquoted path; its cost is the per-delimiter store loop, which pairing does not change. The Zen 3 gap that motivated it turned out to be the `ref` count in that loop (see "count by value" above): guess less, profile the CPU in question first.

**Key insight**: the .NET JIT is very good at simple, idiomatic code. Structure (what runs per row vs per chunk vs per byte, what stays inline) moves the numbers; micro-tricks mostly don't.

### Input representation

UTF-8 and UTF-16 span APIs are both supported directly; UTF-16 is not deprecated. Prefer the representation already available to avoid an unnecessary encoding conversion. Typed binding, string decoding, streaming, and cold pool growth have separate allocation profiles.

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

### WebAssembly (WASM) & JS Workspace

#### Build & Compile WASM Engine
Compiles C# assemblies to Webcil-wrapped `.wasm` binary modules and copies them directly to the NPM workspace:
```bash
dotnet publish src/HeroParser.Wasm/HeroParser.Wasm.csproj -c Release
```

#### Compile Browser Playground Demo
Builds the client application bundle using Vite+ and Vue 3.6 Vapor:
```bash
# From the repository root
npm install --prefix npm --legacy-peer-deps
npm run build --prefix npm --workspace=browser-demo --legacy-peer-deps
```

#### Version Synchronization
The version number is centrally defined in `Directory.Build.props`. To propagate bumps to NPM `package.json`, snap recipes, installers, and documentation files, run:
```bash
npm run sync-version --prefix npm
```

## Skills and agent files

- `AGENTS.md` (this file) is the source of agent guidance. `CLAUDE.md` is a pointer that imports it for Claude Code.
- Skills exist in two identical copies, `.agents/skills/` (read by Codex and other agents) and `.claude/skills/` (read by Claude Code). Edit both in the same change; `check-docs.ts` fails when they differ.

| Skill | Use it |
|---|---|
| `verification-first` | Before claiming any change works: done criteria, real behaviour, evidence, and an independent verdict for risky changes |
| `verify-heroparser` | How to exercise the CLI, the AOT binary, the Wasm package and the browser demo, and the local gate |
| `check-ci-ready` | Run the CI-equivalent checks locally before pushing (invoked by name) |
| `run-benchmarks` | Run the benchmark suite locally and judge it with "How to measure" above (invoked by name) |
| `advance-heroparser` | Rules of the scheduled maintenance task; `harness-memory.md` beside it records why the harness changed |

- `.claude/agents/performance-analyzer.md` is a Claude Code review agent for allocation and hot-path regressions.
- `.claude/settings.json` holds Claude Code hooks: `dotnet format` on each edited `.cs` file, a guard on `packages.lock.json`, `.editorconfig` and `Directory.Build.props`, and `.claude/hooks/session-start.sh`, which installs the .NET SDKs in Claude Code on the web.

## Maintenance ledger

Goal: keep `.NET` / `npm` dependencies current, preserve v3.x compatibility and test coverage, and keep docs accurate. User-visible changes go in `CHANGELOG.md` under `[Unreleased]`.

| Id | Item | Why it matters | Status | Evidence |
|---|---|---|---|---|
| M1 | Merging maintenance PRs | Nothing lands until a PR is merged | ongoing (`current_user_can_bypass: always` on `main` ruleset; merge when the review gates pass and no check has failed; don't wait for running checks, see "Merging and CI") | [#169 comment](https://github.com/KoalaFacts/HeroParser/pull/169#issuecomment-6665774085) |
| H1–H2 / L1–L4 | .NET 11 GA readiness (`net11.0`, SDK `11.0.100`), `check-docs.ts`, `check-doc-snippets.ts`, browser demo `wasm-tools-net10` CI, and `csv-pipe-history.yml` PR-trigger retirement | Baseline build, docs, and CI reliability across all 4 TFMs | done (`v2.9.0`, `#167`–`#194`) | Release build + tests across `net8.0`–`net11.0`, `check-docs.ts`, `check-doc-snippets.ts` |
| L5 | `AnalysisLevel=latest-all` sweep plus culture, quoting, resource-key, handle-leak, and validation hardening (`L5a`–`L5p`, `C1`–`C2`, `E1`, `W1`) | Prevent analyzer obsoletions and locale/quoting regressions | done (`v2.9.0`–`v2.10.0`, `#171`–`#216`) | 0 SYSLIB/CS obsoletions. Intentionally kept diagnostics: `CA1305` on non-negative counts/indices (`XlsxWriter`, `CsvValidator`); `CA1307` on `char` overloads of `IndexOf`/`Contains`/`StartsWith`; `CA1849` `Utf8JsonWriter.Flush()` in `JsonlStreamWriter` (in-memory `ArrayBufferWriter`); `CA1065` on row indexers and `CsvColumn.ToString`; `CA2000`/`CA2213` false positives (`CreateDataReader`, `PooledColumnEnds`); Generators `CA1310`/`CA1305` |
| R1–R2 | `v2.10.0` (ARM64/Vector128 SIMD, O(1) `PipeReader`, compression, extended types) and `v3.0.0` (cross-format API unification, `TabularMap`, AOT JSONL, generator/exporter decomposition, GitHub Release auto-publish including npm OIDC) | Core v2.10–v3.0 runtime, architecture, and release pipeline | released (`v2.10.0` `#227`; `v3.0.0` `#229`–`#259`) | Released on GitHub Releases, NuGet, npm (`heroparser@3.0.0`), Homebrew, Scoop, and WinGet |
| R3 | `v3.1.0` preparation: pipe reader and streaming performance, CLI CSV → JSONL fixes, the `heroparser mcp` command (read-only tools plus format conversion that writes new files), then the release PR | Next release | in progress (merged: performance and fixes `#275`–`#294`, `#301`–`#303`, `#305`; `mcp` command `#307`, faster pipe reader and stream reads `#308`, multi-schema comment fix `#309`, agent guidance `#310`, CLI conversion limits and safe output `#311`. The release PR is in progress in a session the owner started) | Owner scope decision 2026-12-24; the owner starts Create Release |
| L6 | Dependency upkeep (NuGet, npm) | Security and currency | ongoing | Held back: `Microsoft.CodeAnalysis.CSharp` `5.9.0` (consumer compiler floor: SDK 10.0.403 has compiler 5.9, SDKs 11.0.100 and 11.0.101 have 5.12, and a newer reference makes the compiler skip the generator with CS9057; revisit when a released SDK ships 5.13); `System.IO.Pipelines` `10.0.16` on `net8.0`–`net10.0` (11.0.1 on `net11.0`; 11.x ships no net8/net9 assets, and on `net10.0` it would add a package dependency that replaces the shared framework's copy); `System.Text.Json` (tests and benchmarks only) `10.0.16` on `net8.0`–`net10.0` (11.0.1 on `net11.0`; `net10.0` tests use the version in its shared framework, and the `netstandard2.0` build that `net8.0`/`net9.0` would get lacks `DateOnly`/`TimeOnly` support); `Microsoft.SourceLink.GitHub` `10.0.405` (`11.0.101` pulls `System.IO.Hashing 11.0.1`, which warns on `net8.0`/`net9.0`); `onnxruntime-web` `1.20.1` (override + postinstall patches; with `1.31.1` the demo builds and passes the smoke test, but neither patch applies and the smoke test does not cover the AI feature); `TypeScript ~6.0.3` until `vue-tsc` supports `7` (`3.4.4` still cannot load TS 7: `ERR_PACKAGE_PATH_NOT_EXPORTED` for `./lib/tsc`); `BenchmarkDotNet` `0.16.0-preview.2` until stable `0.16.x` ships; `Spectre.Console` `0.57.2` (only `0.57.3-alpha` is newer) |
| L7 | Docs accuracy audit (README, `docs/*.md`, npm README, `.github/workflows/README.md`) | Docs match the code | ongoing | Synced through `v3.0.0` (`#243`, `#257`, `#259`); keep aligned on code/workflow changes |
