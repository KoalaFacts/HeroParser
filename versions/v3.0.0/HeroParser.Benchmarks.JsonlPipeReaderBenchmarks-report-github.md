```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V45 4.26GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 7.69 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-INMAZI : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

IterationCount=5  RunStrategy=Throughput  WarmupCount=3  

```
| Method              | Rows   | Mean        | Error      | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------------------- |------- |------------:|-----------:|----------:|------:|--------:|----------:|------------:|
| **ParseFromStream**     | **10000**  |    **64.04 μs** |   **1.473 μs** |  **0.383 μs** |  **1.00** |    **0.00** |     **128 B** |        **1.00** |
| ParseFromPipeReader | 10000  |   165.05 μs |  16.161 μs |  4.197 μs |  2.58 |    0.06 |     680 B |        5.31 |
|                     |        |             |            |           |       |         |           |             |
| **ParseFromStream**     | **100000** |   **678.53 μs** |  **23.278 μs** |  **6.045 μs** |  **1.00** |    **0.00** |     **128 B** |        **1.00** |
| ParseFromPipeReader | 100000 | 1,693.65 μs | 181.281 μs | 47.078 μs |  2.50 |    0.07 |     680 B |        5.31 |
