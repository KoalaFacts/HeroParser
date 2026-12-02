```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
INTEL XEON PLATINUM 8573C 2.99GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 7.37 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-INMAZI : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

IterationCount=5  RunStrategy=Throughput  WarmupCount=3  

```
| Method                       | Rows  | Columns | WithQuotes | Mean       | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|----------------------------- |------ |-------- |----------- |-----------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| **Sep**                          | **10000** | **25**      | **False**      |   **764.6 μs** |  **7.19 μs** |  **1.87 μs** |  **1.00** |    **0.00** |      **-** |     **312 B** |        **1.00** |
| Sylvan                       | 10000 | 25      | False      |   792.0 μs | 23.95 μs |  6.22 μs |  1.04 |    0.01 | 3.9063 |   41633 B |      133.44 |
| CsvHelper                    | 10000 | 25      | False      |   801.8 μs | 15.28 μs |  3.97 μs |  1.05 |    0.01 |      - |     784 B |        2.51 |
| &#39;HeroParser UTF-16 (string)&#39; | 10000 | 25      | False      |   623.3 μs | 16.67 μs |  4.33 μs |  0.82 |    0.01 |      - |     144 B |        0.46 |
| &#39;HeroParser UTF-8 (byte[])&#39;  | 10000 | 25      | False      |   612.6 μs | 15.75 μs |  4.09 μs |  0.80 |    0.01 |      - |     144 B |        0.46 |
|                              |       |         |            |            |          |          |       |         |        |           |             |
| **Sep**                          | **10000** | **25**      | **True**       | **1,391.5 μs** | **18.78 μs** |  **4.88 μs** |  **1.00** |    **0.00** |      **-** |     **312 B** |        **1.00** |
| Sylvan                       | 10000 | 25      | True       | 4,890.4 μs | 89.98 μs | 23.37 μs |  3.51 |    0.02 |      - |   41818 B |      134.03 |
| CsvHelper                    | 10000 | 25      | True       | 1,734.7 μs | 36.94 μs |  9.59 μs |  1.25 |    0.01 |      - |     784 B |        2.51 |
| &#39;HeroParser UTF-16 (string)&#39; | 10000 | 25      | True       |   756.2 μs | 20.92 μs |  5.43 μs |  0.54 |    0.00 |      - |     144 B |        0.46 |
| &#39;HeroParser UTF-8 (byte[])&#39;  | 10000 | 25      | True       |   751.1 μs | 69.63 μs | 10.78 μs |  0.54 |    0.01 |      - |     144 B |        0.46 |
