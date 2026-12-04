# Migrating to HeroParser v3.0

[Back to README](../README.md)

HeroParser v3.0 unifies method names, parameter ordering, stream ownership defaults, async return types, fluent mapping abstractions, Native AOT JSONL safety, and the preview npm API across all five supported formats (CSV, Excel, Fixed-Width, JSONL, and HTB).

<!-- snippet: page-setup
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HeroParser;
using HeroParser.Conversion;
using HeroParser.Excels.Core;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Writing;
using HeroParser.Mapping;
using HeroParser.SeparatedValues;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Records;
using HeroParser.SeparatedValues.Writing;

[GenerateBinder]
public class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
}

[GenerateBinder]
public class Employee
{
    [PositionalMap(Start = 0, Length = 10)]
    public string Id { get; set; } = "";

    [PositionalMap(Start = 10, Length = 20)]
    public string Name { get; set; } = "";
}

[JsonSerializable(typeof(Product))]
internal partial class MigrationProductJsonContext : JsonSerializerContext { }

static List<Product> products = [];
static async IAsyncEnumerable<Product> FetchProductsAsync() { await Task.CompletedTask; yield break; }
static Stream stream = Stream.Null, csvStream = Stream.Null, htbStream = Stream.Null;
static DbDataReader dataReader = null!;
static CancellationToken cancellationToken = CancellationToken.None;
static byte[] utf8Bytes = [];
static string csvText = "Id,Name,Price\n1,Widget,9.99";
static string fixedText = "0000000001Alice               ";
static IReadOnlyList<FixedWidthFieldDefinition> fieldDefs = [new("Id", 10), new("Name", 20)];
-->

## Summary of Breaking Changes

1. [Unified `leaveOpen = true` stream defaults](#1-unified-leaveopen--true-stream-defaults)
2. [Unified `WithMaxRows` row-limit naming](#2-unified-withmaxrows-row-limit-naming)
3. [Unified `ValueTask` async writers, `cancellationToken`, and overloads](#3-unified-valuetask-async-writers-cancellationtoken-and-overloads)
4. [Unified static serialization names (`WriteToText` / `WriteToBytes`)](#4-unified-static-serialization-names-writetotext--writetobytes)
5. [Destination-first `WriteFromDataReader*` & fluent `Format.Write()` builders](#5-destination-first-writefromdatareader-and-fluent-formatwrite-builders)
6. [Format-agnostic `TabularMap<T>` (`HeroParser.Mapping`)](#6-format-agnostic-tabulermap-abstraction)
7. [AOT-safe JSONL fluent builders (`JsonTypeInfo<T>`)](#7-aot-safe-jsonl-fluent-builders)
8. [Removal of CSV `out byte[]` parameters & new `FromUtf8Span`](#8-removal-of-csv-out-byte-parameters-and-new-fromutf8span)
9. [Converter symmetry & `ValueTask` async converters](#9-converter-symmetry-and-valuetask-async-converters)
10. [`heroparser@3.0.0` npm options objects](#10-heroparser300-npm-options-objects)

---

## 1. Unified `leaveOpen = true` Stream Defaults

In v2.x, some high-level fluent builders and static `CreateDataReader` helpers defaulted `leaveOpen` to `false` (disposing caller-owned streams automatically) while others defaulted to `true`. In v3.0, high-level fluent `FromStream` / `ToStream` / `CreateDataReader` / `WriteFromDataReader` / converter entry points across CSV, Excel, Fixed-Width, JSONL, and HTB default `leaveOpen` to `true`, keeping caller-owned streams open unless you opt in to disposal.

Pass `leaveOpen: false` explicitly if you want HeroParser to dispose the stream on completion:

> [!NOTE]
> **Remaining `leaveOpen = false` exceptions:**
> - `CsvMultiSchemaReaderBuilder.FromStreamAsync` still defaults `leaveOpen` to `false` — pass `leaveOpen: true` if you want to reuse the stream after async multi-schema enumeration.
> - Direct constructors of low-level reader, writer, and DataReader classes (`XlsxReader`, `XlsxWriter`, `CsvStreamWriter(TextWriter)`, `CsvAsyncStreamWriter`, `FixedWidthStreamWriter(TextWriter)`, `FixedWidthAsyncStreamWriter`, `JsonlStreamWriter`, `JsonlDataReader`, `HtbRecordReader<T>`, `HtbStreamReader`, `HtbRecordWriter<T>`, `HtbStreamWriter`, and `HtbDataReader`), plus `Csv.CreateWriter(TextWriter)`, `FixedWidth.CreateWriter(TextWriter)`, and `FixedWidth.CreateAsyncStreamWriter(Stream)`, continue to default `leaveOpen` to `false`.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
// v2.x defaulted leaveOpen to false in HTB and Excel DataReader
var htbRecords = Htb.Read<Product>().FromStream(stream).ToList();
using var reader = Excel.CreateDataReader(stream);
```

**After (v3.0):**
```csharp
// Pass leaveOpen: false when HeroParser should own and dispose the stream
var htbRecords = Htb.Read<Product>().FromStream(stream, leaveOpen: false).ToList();
using var dataReaderFromExcel = Excel.CreateDataReader(stream, leaveOpen: false);
```

---

## 2. Unified `WithMaxRows` Row-Limit Naming

`WithMaxRecords` (`FixedWidthReaderBuilder`) and `WithMaxRowCount` (CSV multi-schema, CSV/Fixed-Width/Excel/JSONL/HTB builders) are renamed to `WithMaxRows`.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
var rows = FixedWidth.Read<Employee>().WithMaxRecords(1_000).FromText(fixedText).Records;
Csv.Write<Product>().WithMaxRowCount(1_000).ToText(products);
```

**After (v3.0):**
```csharp
var fixedResult = FixedWidth.Read<Employee>().WithMaxRows(1_000).FromText(fixedText).Records;
string limitedCsv = Csv.Write<Product>().WithMaxRows(1_000).ToText(products);
```

---

## 3. Unified `ValueTask` Async Writers, `cancellationToken`, and Overloads

- `Excel` and `Htb` async writers return `ValueTask` / `ValueTask<byte[]>` instead of `Task` / `Task<byte[]>`.
- `CancellationToken ct` parameters on `Excel.Write*` and `ExcelWriterBuilder<T>` are renamed to `cancellationToken`.
- `ToStreamAsyncStreaming`, `ToFileFromEnumerableAsync`, `ToStreamFromEnumerableAsync`, `WriteEnumerableToFileAsync`, and `WriteEnumerableToStreamAsync` are removed in favor of overloaded `ToFileAsync` / `ToStreamAsync` / `WriteToFileAsync` / `WriteToStreamAsync`.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
await Csv.Write<Product>().ToStreamAsyncStreaming(stream, FetchProductsAsync(), ct: cancellationToken);
await Excel.WriteToFileAsync("out.xlsx", products, ct: cancellationToken);
await Htb.Write<Product>().ToStreamFromEnumerableAsync(stream, FetchProductsAsync());
```

**After (v3.0):**
```csharp
await Csv.Write<Product>().ToStreamAsync(stream, FetchProductsAsync(), cancellationToken: cancellationToken);
await Excel.WriteToFileAsync("out.xlsx", products, cancellationToken: cancellationToken);
await Htb.Write<Product>().ToStreamAsync(stream, FetchProductsAsync(), cancellationToken: cancellationToken);
```

---

## 4. Unified Static Serialization Names (`WriteToText` / `WriteToBytes`)

Duplicate `SerializeRecords<T>` aliases on `Csv`, `FixedWidth`, and `Jsonl` are removed (keep `WriteToText<T>`). On binary formats, `Excel.SerializeRecords<T>` / `SerializeRecordsAsync<T>` are renamed to `Excel.WriteToBytes<T>` / `WriteToBytesAsync<T>`, matching new `Htb.WriteToBytes*` helpers.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
string text = Csv.SerializeRecords(products);
byte[] workbookBytes = Excel.SerializeRecords(products);
```

**After (v3.0):**
```csharp
string csvOut = Csv.WriteToText(products);
byte[] workbookBytes = Excel.WriteToBytes(products);
byte[] htbBytes = Htb.WriteToBytes(products);
```

---

## 5. Destination-First `WriteFromDataReader*` and Fluent `Format.Write()` Builders

`WriteFromDataReader` and `WriteFromDataReaderAsync` across all five formats now take the destination (`Stream` or `TextWriter`) **before** `IDataReader` / `DbDataReader`. Redundant `bool writeHeader` parameters on `Csv.WriteFromDataReader*` and `FixedWidth.WriteFromDataReader*` are replaced by `CsvWriteOptions.WriteHeader` and `FixedWidthWriteOptions.WriteHeader`. Non-generic `Format.Write()` builders provide symmetric AOT-safe fluent export terminals.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
Csv.WriteFromDataReader(dataReader, stream, writeHeader: true);
await Excel.WriteFromDataReaderAsync(dataReader, stream, ct: cancellationToken);
```

**After (v3.0):**
```csharp
Csv.WriteFromDataReader(stream, dataReader, new CsvWriteOptions { WriteHeader = true });
await Excel.WriteFromDataReaderAsync(stream, dataReader, cancellationToken: cancellationToken);

// Equivalent fluent non-generic DataReader builders
Csv.Write().WithDelimiter(';').ToStream(stream, dataReader);
Excel.Write().WithHeader().ToFile("export.xlsx", dataReader);
```

---

## 6. <a id="6-format-agnostic-tabulermap-abstraction"></a>Format-Agnostic `TabularMap<T>` Abstraction

CSV-specific map types (`ICsvReadMapSource<T>`, `ICsvWriteMapSource<T>`, `CsvColumnBuilder`, `InlineCsvMapWrapper<T>`) are replaced by format-agnostic equivalents in `HeroParser.Mapping` (`TabularMap<T>`, `ITabularReadMapSource<T>`, `ITabularWriteMapSource<T>`, `TabularColumnBuilder`). `CsvMap<T>` now inherits directly from `TabularMap<T>` and works with both CSV and Excel.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
// Old ICsvReadMapSource<T> / ICsvWriteMapSource<T> interfaces
```

**After (v3.0):**
```csharp
using HeroParser.Mapping;

public sealed class ProductTabularMap : TabularMap<Product>
{
    public ProductTabularMap()
    {
        Map(p => p.Id, c => c.Name("id"));
        Map(p => p.Name, c => c.Name("name"));
    }
}

var map = new ProductTabularMap();
var fromCsv = Csv.Read<Product>().WithMap(map).FromText(csvText).ToList();
Excel.Write<Product>().WithMap(map).ToFile("products.xlsx", fromCsv);
```

---

## 7. AOT-Safe JSONL Fluent Builders

Calling `.WithTypeInfo(JsonTypeInfo<T>)` on `JsonlRecordReaderBuilder<T>` / `JsonlWriterBuilder<T>` now returns dedicated AOT-safe builders (`JsonlAotRecordReaderBuilder<T>` / `JsonlAotWriterBuilder<T>`) without `[RequiresUnreferencedCode]` or `[RequiresDynamicCode]` attributes. You can also pass `JsonTypeInfo<T>` directly to `Jsonl.Read(...)` and `Jsonl.Write(...)`.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
Jsonl.Write<Product>().ToFile("out.jsonl", products, ProductJsonContext.Default.Product);
```

**After (v3.0):**
```csharp
Jsonl.Write(MigrationProductJsonContext.Default.Product).ToFile("out.jsonl", products);
List<Product> aotProducts = Jsonl.Read(MigrationProductJsonContext.Default.Product)
    .FromFile("out.jsonl")
    .ToList();
```

---

## 8. Removal of CSV `out byte[]` Parameters and New `FromUtf8Span`

Overloads exposing internal `out byte[] textBytes`, `out byte[] fileBytes`, and `out byte[] streamBytes` buffers are removed across `Csv` and CSV builders. Use `FromUtf8Span(ReadOnlySpan<byte>)` on `Csv.Read()` / `Csv.Read<T>()` to parse UTF-8 spans directly.

**Before (v2.x):**
<!-- snippet: skip v2 API removed in v3.0.0 -->
```csharp
var reader = Csv.ReadFromText(csvText, out byte[] backingBytes);
```

**After (v3.0):**
```csharp
var rowReader = Csv.ReadFromByteSpan(utf8Bytes);
var spanRecords = new List<Product>();
foreach (var item in Csv.Read<Product>().FromUtf8Span(utf8Bytes))
    spanRecords.Add(item);
```

---

## 9. Converter Symmetry and `ValueTask` Async Converters

- `CsvToHtbConverter.ConvertAsync`, `HtbToCsvConverter.ConvertAsync`, `Htb.ConvertFromCsvAsync`, and `Htb.ConvertToCsvAsync` return `ValueTask`.
- `CsvToHtbConverter` and `Htb.ConvertFromCsv*` now support automatic schema inference when no `HtbSchema` is supplied.
- `CsvToFixedWidthConverter` and `FixedWidthToCsvConverter` now offer `ConvertFile`, `ConvertAsync` (`ValueTask`, `leaveOpen: true`), and `ConvertFileAsync` (`ValueTask`) with transparent `.gz` / `.br` / `.zst` compression.

**After (v3.0):**
```csharp
await CsvToFixedWidthConverter.ConvertFileAsync(
    "input.csv.gz",
    "output.txt.br",
    fieldDefs,
    cancellationToken: cancellationToken);

await Htb.ConvertFromCsvAsync(csvStream, htbStream, cancellationToken: cancellationToken);
```

---

## 10. `heroparser@3.0.0` npm Options Objects

In `npm/packages/heroparser`, positional optional parameters on `readExcel`, `writeExcel`, `writeExcelMultiSheet`, and `writeJsonl` are replaced with structured options objects (`ExcelReadOptions`, `ExcelWriteOptions`, `ExcelMultiSheetWriteOptions`, `JsonlWriteOptions`):

```ts
import { readExcel, writeExcel, writeExcelMultiSheet, writeJsonl } from "heroparser";

const rows = readExcel(xlsxBytes, { sheetName: "Sales", hasHeader: true });
const outXlsx = writeExcel(rows, { sheetName: "Sales", hasHeader: true });
const multiXlsx = writeExcelMultiSheet({ Sales: rows }, { hasHeader: true });
const jsonl = writeJsonl(rows, { isObjectRows: true });
```
