# JSONL API Reference

[Back to README](../README.md)

JSONL (JSON Lines, also called NDJSON) — one JSON object per line — is the dominant interchange format for LLM fine-tuning datasets (OpenAI, Anthropic, HuggingFace), model evaluations, synthetic data, and streamed AI responses. HeroParser ships a first-class JSONL reader/writer that mirrors the `Csv` and `Excel` builder pattern, plus a `DbDataReader` adapter, CSV↔JSONL converters, a `VectorParser` for inline embedding columns, and an async `BatchAsync` extension for embedding-API pipelines.

The primary entry point is the `Jsonl` static class.

---

## Table of Contents

1. [JSONL Reading](#1-jsonl-reading)
   - [Quick start](#11-quick-start)
   - [Fluent builder options](#12-fluent-builder-options)
   - [Async streaming](#13-async-streaming)
   - [Raw line iteration](#14-raw-line-iteration)
   - [PipeReader integration](#15-pipereader-integration)
   - [DataReader for database bulk loading](#16-datareader-for-database-bulk-loading)
   - [OnError callback](#17-onerror-callback)
   - [Progress reporting](#18-progress-reporting)
   - [AOT / trimming support](#19-aot--trimming-support)
2. [JSONL Writing](#2-jsonl-writing)
   - [Quick start](#21-quick-start)
   - [Fluent builder options](#22-fluent-builder-options)
   - [Async writing](#23-async-writing)
   - [OnError callback](#24-onerror-callback)
3. [Options Reference](#3-options-reference)
   - [JsonlReadOptions](#31-jsonlreadoptions)
   - [JsonlWriteOptions](#32-jsonlwriteoptions)
   - [JsonlDataReaderOptions](#33-jsonldatareaderoptions)
4. [CSV ↔ JSONL Conversion](#4-csv--jsonl-conversion)
   - [CSV → JSONL (flat)](#41-csv--jsonl-flat)
   - [CSV → JSONL (OpenAI chat shape)](#42-csv--jsonl-openai-chat-shape)
   - [CSV → JSONL (Anthropic messages shape)](#43-csv--jsonl-anthropic-messages-shape)
   - [JSONL → CSV](#44-jsonl--csv)
5. [BatchAsync — Embedding API Pipelines](#5-batchasync--embedding-api-pipelines)
6. [VectorParser — Inline Embedding Columns](#6-vectorparser--inline-embedding-columns)
7. [Errors, Security, and DoS Limits](#7-errors-security-and-dos-limits)

---

<!-- snippet: page-setup
public interface IEmbeddingClient { Task<float[][]> EmbedAsync(IEnumerable<string> inputs); }
public interface IVectorStore { Task UpsertAsync<T>(IEnumerable<(T Record, float[] Vector)> items); }
static IEmbeddingClient embeddingClient = null!;
static IVectorStore vectorDb = null!;
static HttpClient httpClient = new();
static string url = "https://example.com/training.jsonl";
static Stream stream = Stream.Null, socketStream = Stream.Null, target = Stream.Null, csvStream = Stream.Null, jsonlStream = Stream.Null;
static string csv = "", jsonl = "";
-->
The examples on this page assume these `using` directives:

```csharp
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using HeroParser;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.JsonLines.Reading.Data;
using HeroParser.JsonLines.Writing;
using HeroParser.Conversion;
using HeroParser.Validation;
```

## 1. JSONL Reading

### 1.1 Quick start

```csharp
public sealed class ChatExample
{
    public List<ChatMessage>? Messages { get; set; }
}

public sealed class ChatMessage
{
    public string? Role { get; set; }
    public string? Content { get; set; }
}

// Sync — load to list
List<ChatExample> all = Jsonl.Read<ChatExample>()
    .FromFile("training.jsonl")
    .ToList();

// Async streaming — process millions of lines without buffering
await foreach (ChatExample example in Jsonl.Read<ChatExample>().FromFileAsync("training.jsonl"))
{
    Console.WriteLine(example.Messages?[^1].Content);
}
```

Records are read as `System.Text.Json` reads them. For types with `[GenerateBinder]`, generated code reads and writes common lines itself, which is faster, and leaves unusual input and custom serializer settings to `System.Text.Json`. Types without it start on `System.Text.Json`. Once a type has been used for 10,000 records in a process, HeroParser compiles code for it in the background and reads and writes the rest with that. The results are the same. When that code or generated code meets something unusual in a record, `System.Text.Json` starts that record again, so a constructor, getter, or setter with side effects outside the record can run twice. This needs a runtime that can compile code, so with Native AOT only `[GenerateBinder]` is faster, and it also skips the slower start. JSONL is line-delimited: HeroParser splits on `\n`, transparently strips `\r` from `\r\n`, removes any UTF-8 BOM, and enforces a per-line size cap (default 1 MiB).

> **.NET 8 and .NET 9:** if you reference `System.Text.Json` directly, stay on 10.0.x. Version 11 has no build for these targets, and the fallback build does not support `DateOnly` and `TimeOnly`. Such values can be written in the wrong format without an error, and reading them without `[GenerateBinder]` fails.

### 1.2 Fluent builder options

```csharp
var records = Jsonl.Read<ChatExample>()
    .WithJsonOptions(new JsonSerializerOptions(JsonSerializerDefaults.Web))
    .SkipEmptyLines(true)            // default true
    .WithMaxLineSize(4 * 1024 * 1024) // 4 MiB cap (default 1 MiB)
    .WithMaxRows(5_000_000)
    .SkipRows(1)                      // skip a custom header line
    .WithValidationMode(ValidationMode.Lenient)
    .WithProgress(new Progress<JsonlProgress>(p =>
        Console.WriteLine($"line {p.LineNumber:N0} - {p.BytesRead:N0} bytes - {p.RecordsRead:N0} records")))
    .OnError((ctx, ex) =>
    {
        Console.WriteLine($"line {ctx.LineNumber}: {ex.Message}");
        return JsonlDeserializeErrorAction.SkipRecord;
    })
    .FromFile("training.jsonl")
    .ToList();
```

### 1.3 Async streaming

```csharp
// From a file
await foreach (ChatExample r in Jsonl.Read<ChatExample>().FromFileAsync("training.jsonl"))
{
    // ...
}

// From any Stream (e.g. an HttpResponse content stream)
await using Stream http = await httpClient.GetStreamAsync(url);
await foreach (ChatExample r in Jsonl.Read<ChatExample>().FromStreamAsync(http))
{
    // ...
}
```

`FromFileAsync` opens the file with `FileOptions.Asynchronous | FileOptions.SequentialScan` and routes through a `PipeReader` — line splitting uses `ReadOnlySequence<byte>.PositionOf((byte)'\n')` so partial-line buffering happens inside `System.IO.Pipelines` without per-line allocations.

### 1.4 Raw line iteration

If you need the raw UTF-8 bytes of each line (e.g. to forward them unparsed to another service):

```csharp
PipeReader pipe = PipeReader.Create(stream);
await foreach (JsonlLine line in Jsonl.ReadLinesAsync(pipe))
{
    // line.Utf8 is ReadOnlyMemory<byte> — valid only for this iteration (call line.Clone() to retain across iterations)
    // line.LineNumber starts at 1
    await target.WriteAsync(line.Utf8);
}
```

### 1.5 PipeReader integration

```csharp
PipeReader pipe = PipeReader.Create(socketStream);
await foreach (ChatExample r in Jsonl.DeserializeRecordsAsync<ChatExample>(pipe))
{
    // streaming straight off the wire
}
```

### 1.6 DataReader for database bulk loading

`Jsonl.CreateDataReader` returns a `DbDataReader` adapter — drop-in for `SqlBulkCopy.WriteToServer` or any tool that consumes `IDataReader`.

<!-- snippet: skip needs the Microsoft.Data.SqlClient package for SqlBulkCopy -->
```csharp
// Schema inferred from the first line
using var reader = Jsonl.CreateDataReader("inputs.jsonl");

using var bulk = new SqlBulkCopy(conn);
bulk.DestinationTableName = "Inputs";
bulk.WriteToServer(reader);
```

For explicit projection (recommended when the JSON is nested or has optional fields):

```csharp
var options = new JsonlDataReaderOptions
{
    Columns =
    [
        new JsonlColumnDefinition("id", "id", typeof(long)),
        new JsonlColumnDefinition("question", "messages[0].content", typeof(string)),
        new JsonlColumnDefinition("answer",   "messages[1].content", typeof(string)),
    ]
};

using var reader = Jsonl.CreateDataReader("training.jsonl", readerOptions: options);
```

The JSONPath syntax supports dotted keys and bracket-indexed arrays (`key.key[idx].key`). Missing keys produce `DBNull`.

**Exporting an `IDataReader` / `DbDataReader` to JSONL (no reflection, non-boxing):**

`Jsonl.WriteFromDataReader*` inspects column schemas once on the first row and streams each row directly to `Utf8JsonWriter` without boxing `ISpanFormattable` values:

```csharp
using System.Data;

using var table = new DataTable();
table.Columns.Add("Id", typeof(int));
table.Columns.Add("Captured", typeof(DateOnly));
table.Rows.Add(7, new DateOnly(2026, 4, 1));

using var reader = table.CreateDataReader();
string jsonlOutput = Jsonl.WriteFromDataReaderToText(reader);

// Or configure options via the non-generic fluent builder:
using var builderReader = table.CreateDataReader();
string formattedJsonl = Jsonl.Write().WithFinalNewline().ToText(builderReader);

// Also supports compressed files (.gz, .br, .zst/.zstd), streams, and async DbDataReader
using var fileReader = table.CreateDataReader();
Jsonl.WriteFromDataReaderToFile("export.jsonl.gz", fileReader);
```

### 1.7 OnError callback

```csharp
Jsonl.Read<ChatExample>()
    .OnError((ctx, ex) =>
    {
        // ctx.LineNumber, ctx.RecordIndex, ctx.RawLine, ctx.TargetType, ex
        return ex is JsonException
            ? JsonlDeserializeErrorAction.SkipRecord
            : JsonlDeserializeErrorAction.Throw;
    })
    .FromFile("training.jsonl");
```

Returning `SkipRecord` continues enumeration; `Throw` wraps the exception in a `JsonlException` with `JsonlErrorCode.DeserializeError` and the offending line number.

### 1.8 Progress reporting

```csharp
Jsonl.Read<ChatExample>()
    .WithProgress(
        new Progress<JsonlProgress>(p => Console.WriteLine($"{p.RecordsRead:N0} records")),
        intervalRows: 10_000)
    .FromFile("training.jsonl");
```

### 1.9 AOT / trimming support

HeroParser offers two AOT- and trim-safe options for JSONL:

1. **`[GenerateBinder]` (low/zero-allocation direct `Utf8JsonReader` binder)** — recommended for flat typed schemas with scalar, temporal (`DateOnly`, `TimeOnly`, `DateTimeOffset`, `TimeSpan`), wide numeric (`Half`, `Int128`, `UInt128`, `BigInteger`), or `float[]` embedding fields. Unescaped tokens decode on the stack (`stackalloc`) and `float[]` arrays stage via `ArrayPool<float>.Shared`:

```csharp
[GenerateBinder]
public sealed class FlatTrainingRow
{
    public int Id { get; set; }
    public DateOnly Date { get; set; }
    public float[]? Embedding { get; set; }
}

List<FlatTrainingRow> flatRows = Jsonl.Read<FlatTrainingRow>()
    .FromFile("training.jsonl.gz")
    .ToList();
```

2. **`JsonTypeInfo<T>` from `System.Text.Json`'s source generator** — recommended for deeply nested object graphs such as multi-turn chat transcripts:

```csharp
using System.Text.Json.Serialization;

[JsonSerializable(typeof(ChatExample))]
[JsonSerializable(typeof(ChatMessage))]
public partial class TrainingContext : JsonSerializerContext;

// Fluent entry points starting with JsonTypeInfo<T> (zero AOT/trimming warnings):
var records = Jsonl.Read(TrainingContext.Default.ChatExample)
    .FromFile("training.jsonl")
    .ToList();

// Or switch to the AOT-safe builder mid-chain via .WithTypeInfo(...):
var recordsFromChain = Jsonl.Read<ChatExample>()
    .WithMaxRows(10_000)
    .WithTypeInfo(TrainingContext.Default.ChatExample)
    .FromFile("training.jsonl")
    .ToList();
```

`Jsonl.Read(typeInfo)` / `Jsonl.Write(typeInfo)` and `.WithTypeInfo(...)` return dedicated `JsonlAotRecordReaderBuilder<T>` / `JsonlAotWriterBuilder<T>` builders with zero `[RequiresUnreferencedCode]` or `[RequiresDynamicCode]` attributes, giving zero `IL2026`/`IL3050` warnings under `PublishAot=true`. Reflection-based overloads carry `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]` so AOT/trim users get a clear build warning telling them to add `[GenerateBinder]` or pass `WithTypeInfo`. Both `[GenerateBinder]` and `JsonTypeInfo<T>` are fully trim/AOT-safe.

> **.NET 8 with Native AOT:** add `[GenerateBinder]` to records that have `[Validate]` rules. Without it, reading through `JsonTypeInfo<T>` does not check those rules and reports no error, because the rules are not available in the native program. Writing in `Strict` mode, the default, throws a `JsonlException` for any record type without `[GenerateBinder]`, even one without rules; see [below](#23-async-writing). .NET 9 and later check the rules in both directions.

---

## 2. JSONL Writing

### 2.1 Quick start

<!-- snippet: setup
static IEnumerable<ChatExample> BuildTrainingData() => [];
IAsyncEnumerable<ChatExample> asyncRecords = AsyncEnumerable.Empty<ChatExample>();
-->
```csharp
IEnumerable<ChatExample> records = BuildTrainingData();

// To a file (`.gz`, `.br`, and `.zst`/`.zstd` extensions compress transparently)
Jsonl.Write<ChatExample>().ToFile("out.jsonl", records);

// To a string
string text = Jsonl.Write<ChatExample>().ToText(records);

// Async, from an IEnumerable<T> or IAsyncEnumerable<T> source
await Jsonl.Write<ChatExample>().ToFileAsync("out.jsonl", records);
await Jsonl.Write<ChatExample>().ToFileAsync("out.jsonl.gz", asyncRecords);
```

### 2.2 Fluent builder options

<!-- snippet: setup
List<ChatExample> records = [];
-->
```csharp
Jsonl.Write<ChatExample>()
    .WithJsonOptions(new JsonSerializerOptions(JsonSerializerDefaults.Web))
    .WithNewLine("\n")               // "\n" (default) or "\r\n"
    .WithEncoding(Encoding.UTF8)
    .WithFinalNewline()              // emit trailing "\n" (default false)
    .WithMaxRows(100_000)
    .WithMaxOutputSize(50L * 1024 * 1024) // 50 MiB cap
    .OnError((ctx, ex) =>
    {
        Console.WriteLine($"record {ctx.RecordIndex}: {ex.Message}");
        return JsonlSerializeErrorAction.SkipRecord;
    })
    .ToFile("out.jsonl", records);
```

Output is UTF-8 without BOM by default. Each record is serialized with a fresh `Utf8JsonWriter` reset between rows so cross-record state never leaks.

### 2.3 Async writing

<!-- snippet: setup
IAsyncEnumerable<ChatExample> asyncRecords = AsyncEnumerable.Empty<ChatExample>();
-->
```csharp
await using FileStream output = File.Create("out.jsonl");

await Jsonl.Write<ChatExample>()
    .WithFinalNewline()
    .ToStreamAsync(output, asyncRecords);
```

For AOT and trimming compatibility when writing, pass a source-generated `JsonTypeInfo<T>` via `.WithTypeInfo(...)` (or use the typed `Jsonl.WriteToText`, `Jsonl.WriteToFile*`, and `Jsonl.WriteToStream*` overloads). Adding `[GenerateBinder]` on the record type is optional for writing on .NET 9+ when `JsonTypeInfo<T>` includes property metadata, and generates a trim/AOT-safe `[Validate]` validator (in addition to fast-path reading). In `Strict` validation mode, writing with `JsonTypeInfo<T>` without `[GenerateBinder]` validates `[Validate]` rules via property metadata (so `JsonSourceGenerationMode.Serialization` is rejected unless `[GenerateBinder]` or `ValidationMode.Lenient` is used; on .NET 8 NativeAOT, also add `[GenerateBinder]` or use `ValidationMode.Lenient` because `.NET 8`'s `System.Text.Json` source generator does not emit `JsonPropertyInfo.AttributeProvider`). Both `IEnumerable<T>` and `IAsyncEnumerable<T>` are supported for async writes.

### 2.4 OnError callback

<!-- snippet: setup
List<ChatExample> records = [];
-->
```csharp
Jsonl.Write<ChatExample>()
    .OnError((ctx, ex) => JsonlSerializeErrorAction.SkipRecord)
    .ToFile("out.jsonl", records);
```

Skipping does **not** emit an empty line — the offending record disappears.

---

## 3. Options Reference

### 3.1 `JsonlReadOptions`

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `SerializerOptions` | `JsonSerializerOptions?` | `null` | `System.Text.Json` options for the reflection deserialization path. |
| `MaxLineSizeBytes` | `int` | `1 MiB` | Hard cap per line. Exceeding throws `JsonlException(LineTooLong)` — **not** skippable. |
| `MaxRowCount` | `int` | `1_000_000` | Hard cap on total records. Exceeding throws `JsonlException(TooManyRows)`. |
| `SkipEmptyLines` | `bool` | `true` | Silently skip blank lines. |
| `SkipRows` | `int` | `0` | Skip the first N records before yielding. |
| `ValidationMode` | `ValidationMode` | `Strict` | `Strict` throws at end-of-stream when skipped errors were collected; `Lenient` does not. |
| `OnError` | `JsonlDeserializeErrorHandler?` | `null` | Per-line callback. |
| `Progress` | `IProgress<JsonlProgress>?` | `null` | Progress reporter. |
| `ProgressIntervalRows` | `int` | `1000` | Rows between progress callbacks. |

### 3.2 `JsonlWriteOptions`

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `SerializerOptions` | `JsonSerializerOptions?` | `null` | Serializer options for the reflection path. |
| `NewLine` | `string` | `"\n"` | Line separator. |
| `Encoding` | `Encoding?` | UTF-8 (no BOM) | Output encoding. |
| `MaxRowCount` | `int?` | `null` | Optional record cap. |
| `MaxOutputSize` | `long?` | `null` | Optional byte cap (DoS protection). |
| `WriteFinalNewline` | `bool` | `false` | Emit a trailing newline after the last record. |
| `ValidationMode` | `ValidationMode` | `Strict` | `Strict` throws `ValidationException` when `[Validate]` rules fail; `Lenient` skips write-time validation. |
| `OnError` | `JsonlSerializeErrorHandler?` | `null` | Per-record callback. |

### 3.3 `JsonlDataReaderOptions`

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Columns` | `IReadOnlyList<JsonlColumnDefinition>?` | `null` | Explicit projection. When `null`, schema is inferred from the first non-empty line. |
| `InferSchemaFromFirstLine` | `bool` | `true` | Inferred-schema toggle. |
| `SkipRows` | `int` | `0` | Skip leading records. |

`JsonlColumnDefinition(string Name, string JsonPath, Type DataType)` — `JsonPath` supports `key.key[idx].key`.

---

## 4. CSV ↔ JSONL Conversion

`CsvToJsonlConverter` projects each CSV row into a JSONL record using a `CsvToJsonlShape` descriptor. Three shapes ship:

- `CsvToJsonlShape.FlatObject()` — one JSON property per CSV column.
- `CsvToJsonlShape.OpenAiChat(systemColumn, userColumn, assistantColumn)` — OpenAI fine-tuning shape.
- `CsvToJsonlShape.AnthropicMessages(userColumn, assistantColumn)` — Anthropic messages shape (no system role).

Shape descriptors carry no SDK dependencies and make no network calls — they only describe the JSON layout.

### 4.1 CSV → JSONL (flat)

```csharp
string jsonl = CsvToJsonlConverter.Convert(csv, CsvToJsonlShape.FlatObject());
// {"Id":"1","Customer":"Acme","Amount":"99.50"}
// {"Id":"2","Customer":"Foo","Amount":"42.00"}
```

### 4.2 CSV → JSONL (OpenAI chat shape)

```csharp
string csv = """
    System,Question,Answer
    "You are a math tutor.","What is 2+2?","4"
    """;

string jsonl = CsvToJsonlConverter.Convert(
    csv,
    CsvToJsonlShape.OpenAiChat(systemColumn: "System", userColumn: "Question", assistantColumn: "Answer"));

// {"messages":[
//   {"role":"system","content":"You are a math tutor."},
//   {"role":"user","content":"What is 2+2?"},
//   {"role":"assistant","content":"4"}
// ]}
```

Use `systemColumn: null` to omit the system role entirely.

### 4.3 CSV → JSONL (Anthropic messages shape)

```csharp
string jsonl = CsvToJsonlConverter.Convert(
    csv,
    CsvToJsonlShape.AnthropicMessages(userColumn: "Question", assistantColumn: "Answer"));
```

File-path and async stream overloads:

```csharp
CsvToJsonlConverter.Convert("train.csv", "train.jsonl", CsvToJsonlShape.OpenAiChat(null, "q", "a"));
await CsvToJsonlConverter.ConvertAsync(csvStream, jsonlStream, CsvToJsonlShape.FlatObject());
```

All scalar CSV values are emitted as JSON strings. Numeric type inference is intentionally out of scope; if you need typed numerics, project through a CLR record first and use `Jsonl.Write<T>()`.

### 4.4 JSONL → CSV

```csharp
string csv = JsonlToCsvConverter.Convert(jsonl);
JsonlToCsvConverter.Convert("training.jsonl", "out.csv");
```

The CSV column set is inferred from the union of top-level keys observed in the first `SchemaInferencePeekRows` lines (default 100). Nested objects/arrays are emitted as JSON-encoded strings in their cell.

---

## 5. BatchAsync — Embedding API Pipelines

`HeroParser.Streaming.AsyncEnumerableExtensions.BatchAsync(int size)` groups an `IAsyncEnumerable<T>` into fixed-size batches. The classic use case is feeding records into an embedding API — OpenAI, Voyage, Cohere, and Anthropic all accept inputs in batches.

```csharp
using HeroParser.Streaming;

const int BatchSize = 100;

await foreach (IReadOnlyList<ChatExample> batch in
    Jsonl.Read<ChatExample>()
        .FromFileAsync("inputs.jsonl")
        .BatchAsync(BatchSize))
{
    // Ship batch to /v1/embeddings, then write vectors to disk or a vector DB.
    var vectors = await embeddingClient.EmbedAsync(batch.Select(x => x.Messages![^1].Content!));
    await vectorDb.UpsertAsync(batch.Zip(vectors));
}
```

Semantics:

- The final partial batch is yielded if the source ends mid-batch.
- `size <= 0` throws `ArgumentOutOfRangeException`.
- Each yielded list is a freshly allocated `List<T>` — callers may retain it past the next iteration.
- Cancellation is honored between items.

`BatchAsync` is not JSONL-specific — it works on any `IAsyncEnumerable<T>`. Pair it with `Csv.Read<T>().FromFileAsync(...)` or `Excel.Read<T>().FromFileAsync(...)` just as easily.

---

## 6. VectorParser — Inline Embedding Columns

`HeroParser.Vectors.VectorParser` parses inline vector columns — the format AI/ML datasets use for pre-computed embeddings.

Accepted shapes (square brackets optional, separators may be comma, semicolon, or whitespace):

```text
[0.1, 0.2, 0.3]
0.1,0.2,0.3
0.1 0.2 0.3
[]                  (empty vector)
```

<!-- snippet: setup
var rows = Csv.ReadFromText("1,a,b,[0.1 0.2]");
rows.MoveNext();
var row = rows.Current;
-->
```csharp
using HeroParser.Vectors;

float[]  fv = VectorParser.ParseFloats(row[3].Span);
double[] dv = VectorParser.ParseDoubles(row[3].Span);

if (VectorParser.TryParseFloats(row[3].Span, out float[]? result))
{
    // ...
}
```

A `CultureInfo` overload lets you parse vectors written with comma-as-decimal-separator (`"1,5;2,5;3,5"` with `de-DE`):

```csharp
float[] vec = VectorParser.ParseFloats("1,5;2,5;3,5", CultureInfo.GetCultureInfo("de-DE"));
```

When comma is the decimal separator, it is **not** treated as a value separator — use `;` or whitespace between elements.

---

## 7. Errors, Security, and DoS Limits

`JsonlException` is thrown for HeroParser-specific failures and carries a `JsonlErrorCode`:

| Code | When |
|------|------|
| `LineTooLong` | A line exceeds `MaxLineSizeBytes`. Always thrown; not skippable via `OnError`. |
| `TooManyRows` | Reader produced more than `MaxRowCount` records. |
| `InvalidOptions` | `JsonlReadOptions.Validate()` or `JsonlWriteOptions.Validate()` rejected a value. |
| `DeserializeError` | `System.Text.Json` threw — wraps the original exception. |
| `SerializeError` | Writer-side serialize failure. |

`LineTooLong` is a security cap (defaults to 1 MiB) — it is unconditional and not skippable, which prevents an adversary from forcing unbounded buffering. Use `WithMaxLineSize(int.MaxValue)` only when input is fully trusted.

JSONL forbids raw newlines inside values, so splitting on `\n` is always safe regardless of escaped sequences inside strings.

---

[Back to README](../README.md)
