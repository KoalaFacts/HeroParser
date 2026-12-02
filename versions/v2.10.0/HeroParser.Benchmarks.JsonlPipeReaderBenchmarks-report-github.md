```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
INTEL XEON PLATINUM 8573C 3.00GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 8.12 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-INMAZI : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

IterationCount=5  RunStrategy=Throughput  WarmupCount=3  

```
| Method              | Rows   | Mean       | Error     | StdDev   | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------------------- |------- |-----------:|----------:|---------:|------:|--------:|----------:|------------:|
| **ParseFromStream**     | **10000**  |   **133.9 μs** |  **14.31 μs** |  **3.72 μs** |  **1.00** |    **0.00** |     **128 B** |        **1.00** |
| ParseFromPipeReader | 10000  |   270.9 μs |   1.99 μs |  0.31 μs |  2.02 |    0.05 |     680 B |        5.31 |
|                     |        |            |           |          |       |         |           |             |
| **ParseFromStream**     | **100000** | **1,248.3 μs** |  **10.20 μs** |  **2.65 μs** |  **1.00** |    **0.00** |     **128 B** |        **1.00** |
| ParseFromPipeReader | 100000 | 2,970.5 μs | 133.48 μs | 20.66 μs |  2.38 |    0.02 |     680 B |        5.31 |
