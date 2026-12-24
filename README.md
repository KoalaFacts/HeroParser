# HeroParser — High-Performance .NET Tabular Data Parser & Writer

[![Build and Test](https://github.com/KoalaFacts/HeroParser/actions/workflows/ci.yml/badge.svg)](https://github.com/KoalaFacts/HeroParser/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/HeroParser.svg)](https://www.nuget.org/packages/HeroParser)
[![npm](https://img.shields.io/npm/v/heroparser.svg)](https://www.npmjs.com/package/heroparser)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

**HeroParser** is a SIMD-accelerated, low-allocation parser and writer for **CSV, Fixed-Width, Excel (`.xlsx`), JSONL, and HTB** targeting .NET 8, 9, 10, and 11, with Native AOT compatibility and built-in AI/LLM pipeline helpers.

* **Cross-Platform SIMD**: AVX-512 / AVX2 (PCLMULQDQ), ARM64 `AdvSimd` (NEON), and portable `Vector128` CSV scanning, plus AVX-512/AVX2/SSE2 writer quoting and scalar fallback.
* **Low-Allocation & Native AOT**: Span-based primitive parsing, `ArrayPool` buffers, zero-copy `PipeReader` streaming, non-boxing `DbDataReader` import/export, and `[GenerateBinder]` source generation.
* **Five Formats, One Model**: Annotate a record class once for CSV, Excel (zero external dependencies), Fixed-Width, JSONL, and HTB, with transparent `.gz`, `.br`, and `.zst`/`.zstd` (.NET 11+) file compression.
* **AI-Native & Ecosystem**: Built-in LLM output repair, token-budgeted chunking, embedding batching, native `heroparser` CLI, `HeroParser.Console` terminal UI engine, and interactive WebAssembly playground.

---

## Install

```bash
dotnet add package HeroParser          # Core library (CSV, Excel, Fixed-Width, JSONL, HTB)
dotnet add package HeroParser.Console  # Native AOT terminal layout & interactive widgets
dotnet tool install --global HeroParser.Cli
```

> **SDK requirement:** `[GenerateBinder]` needs a .NET SDK with C# compiler 5.9 or later, such as 10.0.403 or 11.0.100. Older SDKs skip the source generator with warning `CS9057`, and reading then fails with `No byte binder found`. You can still target .NET 8, 9, 10, or 11.

* **Native CLI binaries** (Homebrew, WinGet, Scoop, shell installer, GitHub Releases archives): see the [CLI Guide](docs/cli.md) or [GitHub Releases](https://github.com/KoalaFacts/HeroParser/releases).
* **WebAssembly / JavaScript (`npm install heroparser`)**: install from [npm](https://www.npmjs.com/package/heroparser), try the **[Interactive Browser Playground](https://KoalaFacts.github.io/HeroParser/demo/)**, or see the [npm package README](npm/packages/heroparser/README.md).

---

## Quick Start

Define a record with `[GenerateBinder]` for reflection-free, Native AOT-safe binding:

```csharp
using HeroParser;

[GenerateBinder]
public class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = "";

    [Validate(RangeMin = 0)]
    public decimal Price { get; set; }

    [Parse(Format = "yyyy-MM-dd")]
    public DateTime ReleaseDate { get; set; }
}
```

### CSV
```csharp
using HeroParser.SeparatedValues.Reading.Records;

List<Product> products = Csv.Read<Product>().FromFile("products.csv").ToList();

await foreach (Product p in Csv.Read<Product>().FromFileAsync("products.csv"))
    Console.WriteLine($"{p.Name}: {p.Price:C}");

Csv.Write<Product>().ToFile("out.csv", products);
```

### Excel (`.xlsx`)
```csharp
using HeroParser.Excels.Core;

List<Product> excelProducts = Excel.Read<Product>().FromFile("products.xlsx");

var headerStyle = ExcelStyle.Create()
    .WithFont(f => f.WithName("Arial").WithSize(12).WithBold().WithColor("FFFFFF"))
    .WithFill(fill => fill.WithSolidColor("007ACC"));

Excel.Write<Product>()
    .WithHeaderStyle(headerStyle)
    .WithMergeDuplicates(p => p.Name)
    .ToFile("out.xlsx", excelProducts);
```

### Fixed-Width
```csharp
[GenerateBinder]
public class Employee
{
    [PositionalMap(Start = 0, Length = 10)]
    public string Id { get; set; } = "";

    [PositionalMap(Start = 10, Length = 30)]
    public string Name { get; set; } = "";

    [PositionalMap(Start = 40, Length = 10, Alignment = FieldAlignment.Right)]
    public decimal Salary { get; set; }
}

var employees = FixedWidth.Read<Employee>().FromFile("employees.dat").Records;
FixedWidth.Write<Employee>().ToFile("out.dat", employees);
```

### JSON Lines (JSONL)
```csharp
using System.Text.Json.Serialization;

// Reflection-free AOT-safe reading with [GenerateBinder]
using var binderReader = Jsonl.Read<Product>().FromFile("products.jsonl");
var jsonlProducts = binderReader.ToList();

// AOT-safe writing (and custom System.Text.Json options) via JsonTypeInfo<T>
Jsonl.Write(ProductJsonContext.Default.Product).ToFile("out.jsonl", jsonlProducts);

[JsonSerializable(typeof(Product))]
internal partial class ProductJsonContext : JsonSerializerContext { }
```

### HTB (High-Throughput Tabular Binary)
```csharp
using HeroParser.Htbs.Records;

List<Product> htbProducts = Htb.Read<Product>().FromFile("products.htb").ToList();
Htb.Write<Product>().ToFile("out.htb", htbProducts);
Htb.ConvertFromCsv("products.csv", "products.htb", HtbSchema.FromType<Product>());
```

> Terminal widgets (`AnsiConsole`, tables, panels, spinners, prompts): see the [Console Guide](docs/console.md).

---

## Unified Attribute System

| Attribute | Purpose | CSV | Excel | Fixed-Width | JSONL | HTB |
|---|---|---:|---:|---:|---:|---:|
| `[GenerateBinder]` | Emits source-generated, reflection-free binder | Yes | Yes | Yes | Yes (Read) | Yes |
| `[TabularMap(Name, Index)]` | Maps property to column header or index | Yes | Yes | No | Yes | Yes |
| `[PositionalMap(Start, Length...)]` | Declares character position, alignment, pad char | No | No | Yes | No | No |
| `[Parse(Format)]` | Configures read-side parsing (e.g. dates) | Yes | Yes | Yes | Yes | No |
| `[Format(WriteFormat...)]` | Configures write-side formatting | Yes | Yes | Yes | No | No |
| `[Validate(Range, Pattern...)]` | Enforces bidirectional validation rules | Yes | Yes | Yes | Yes (Read) | Yes |

---

## AI & LLM Pipelines

| API | Capability |
|---|---|
| `LlmRepair.ReadFromTextAsync<T>` | Repairs truncated quotes/escapes & markdown fences on streamed LLM output |
| `ToLlmEmbeddingsAsync` | Token-budgeted record chunking paired with async vector embedding calls |
| `SchemaMetadata.MapFromToolCall<T>` | Maps case-insensitive agent tool-call arguments into validated records |
| `GenerateContextCard` | Produces compact statistical dataset profile cards for system prompts |
| `ToJsonLlmChunksAsync` | Streams AOT-safe (`JsonTypeInfo<T>`), token-bounded JSON arrays for RAG |

<!-- snippet: setup
[GenerateBinder]
public class Developer
{
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
}
string rawLlmResponse = "";
-->
```csharp
using HeroParser.AI;

await foreach (var dev in LlmRepair.ReadFromTextAsync<Developer>(rawLlmResponse))
    Console.WriteLine($"{dev.Name} is a {dev.Role}");
```

See the runnable sample in `examples/HeroParser.Examples.AiPipeline/`.

---

## Performance

Span row readers (`Csv.ReadFromByteSpan`, `Csv.ReadFromText`, `Csv.ReadFromPipeReaderAsync`) parse primitives without allocating per-field strings; streaming readers, `[GenerateBinder]` paths, `WriteFromDataReader*`, and `.gz`/`.br`/`.zst` streams reuse pooled scratch buffers. Materialized outputs (`ToList()`, `ToText()`, decoded `string` properties) allocate the requested objects.

See the [Benchmarks Guide](docs/benchmarks.md) for methodology, dependencies, and reproducible numbers, or browse history on the [HeroParser Performance Portal](https://KoalaFacts.github.io/HeroParser/).

---

## Documentation

* [CSV Guide](docs/csv.md) — Fluent readers/writers, validation, `PipeReader`, and multi-schema dispatching.
* [Excel Guide](docs/excel.md) — Multi-sheet workbooks, custom styling, and `DataReader` streaming.
* [Fixed-Width Guide](docs/fixed-width.md) — Positional mapping, alignment, padding, and custom converters.
* [JSONL Guide](docs/jsonl.md) — Fine-tuning shapes, vector parsing, and Native AOT setups.
* [HTB Guide](docs/htb.md) — Binary format, `float[]` embeddings, CSV ↔ HTB conversion, and AOT.
* [Console Guide](docs/console.md) — ANSI markup, tables, panels, progress bars, and prompts.
* [CLI Guide](docs/cli.md) — `heroparser` commands, conversions, stdin streaming, AI workflows, and the local MCP server for AI clients.
* [Benchmarks Guide](docs/benchmarks.md) — Hardware environments, methodology, and comparisons.
* [Migrating to v3.0](docs/migrating-to-v3.md) — Breaking changes and upgrade guide from HeroParser v2.x.

---

## Building & Testing

```bash
dotnet build                                                     # Build all projects
dotnet test tests/HeroParser.Tests -- --filter-trait Category=Unit  # Run unit tests (MTP args follow --)
dotnet test                                                      # Run all tests
dotnet format --verify-no-changes                                # Check code formatting
dotnet run -c Release --project benchmarks/HeroParser.Benchmarks # Run benchmarks
```

---

## Support & Related Projects

* **Integration / Commercial Support**: [Open a GitHub issue](https://github.com/KoalaFacts/HeroParser/issues/new) with a minimal synthetic or redacted sample, format/TFM details, and expected output (no confidential data).
* **PDF Reports**: Need HTML/CSS report layouts? [FactsPDF](https://github.com/KoalaFacts/FactsPDF) is a separate experimental .NET renderer, free for any use (including commercial) under the [Apache License 2.0](https://github.com/KoalaFacts/FactsPDF/blob/main/LICENSE.md); see [template fit](https://github.com/KoalaFacts/FactsPDF/blob/main/docs/evaluation.md#check-template-fit-before-integration).

---

## License

[MIT](LICENSE)
