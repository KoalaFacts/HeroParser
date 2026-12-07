```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V45 4.31GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 7.49 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-INMAZI : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

IterationCount=5  RunStrategy=Throughput  WarmupCount=3  

```
| Method                                    | Rows   | Fields | Mean        | Error       | StdDev      | Ratio | RatioSD | Gen0      | Gen1      | Gen2     | Allocated  | Alloc Ratio |
|------------------------------------------ |------- |------- |------------:|------------:|------------:|------:|--------:|----------:|----------:|---------:|-----------:|------------:|
| **ParseFromText**                             | **10000**  | **4**      |    **123.5 μs** |     **7.33 μs** |     **1.90 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 10000  | 4      |    248.7 μs |    28.50 μs |     4.41 μs |  2.01 |    0.04 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 10000  | 4      |    330.4 μs |    13.88 μs |     3.61 μs |  2.68 |    0.05 |         - |         - |        - |     1852 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 10000  | 4      |    876.1 μs |   166.53 μs |    43.25 μs |  7.10 |    0.34 |  184.5703 |  120.1172 |  72.2656 |  2381674 B |          NA |
| ParseTypedFromBufferedFileStream          | 10000  | 4      |    956.6 μs |    60.67 μs |     9.39 μs |  7.75 |    0.13 |  186.5234 |  117.1875 |  75.1953 |  2385976 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 10000  | 4      |    939.3 μs |    34.52 μs |     5.34 μs |  7.61 |    0.12 |  125.9766 |         - |        - |   642313 B |          NA |
|                                           |        |        |             |             |             |       |         |           |           |          |            |             |
| **ParseFromText**                             | **10000**  | **8**      |    **129.3 μs** |     **4.46 μs** |     **1.16 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 10000  | 8      |    267.2 μs |    22.89 μs |     5.94 μs |  2.07 |    0.05 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 10000  | 8      |    382.8 μs |    19.10 μs |     2.96 μs |  2.96 |    0.03 |         - |         - |        - |     1894 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 10000  | 8      |  1,759.4 μs |   232.72 μs |    60.44 μs | 13.61 |    0.44 |  324.2188 |  302.7344 | 162.1094 |  4066124 B |          NA |
| ParseTypedFromBufferedFileStream          | 10000  | 8      |  1,974.0 μs |   497.59 μs |   129.22 μs | 15.26 |    0.92 |  324.2188 |  285.1563 | 160.1563 |  4070224 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 10000  | 8      |  1,015.4 μs |    77.46 μs |    20.12 μs |  7.85 |    0.16 |  110.3516 |    0.9766 |   0.9766 |          - |          NA |
|                                           |        |        |             |             |             |       |         |           |           |          |            |             |
| **ParseFromText**                             | **100000** | **4**      |  **1,201.9 μs** |    **46.04 μs** |    **11.96 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 100000 | 4      |  2,599.9 μs |   118.30 μs |    30.72 μs |  2.16 |    0.03 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 100000 | 4      |  3,083.6 μs |   237.52 μs |    61.68 μs |  2.57 |    0.05 |         - |         - |        - |     1858 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 100000 | 4      | 13,371.2 μs |   703.05 μs |   182.58 μs | 11.13 |    0.17 | 1828.1250 | 1156.2500 | 781.2500 | 23673076 B |          NA |
| ParseTypedFromBufferedFileStream          | 100000 | 4      | 14,155.5 μs |   928.28 μs |   241.07 μs | 11.78 |    0.21 | 1875.0000 | 1265.6250 | 843.7500 | 23677112 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 100000 | 4      |  8,574.1 μs |   651.31 μs |   100.79 μs |  7.13 |    0.10 |  906.2500 |   15.6250 |  15.6250 |          - |          NA |
|                                           |        |        |             |             |             |       |         |           |           |          |            |             |
| **ParseFromText**                             | **100000** | **8**      |  **1,214.6 μs** |    **43.32 μs** |    **11.25 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 100000 | 8      |  2,738.5 μs |   258.94 μs |    40.07 μs |  2.25 |    0.04 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 100000 | 8      |  3,606.2 μs |   158.25 μs |    41.10 μs |  2.97 |    0.04 |         - |         - |        - |     2018 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 100000 | 8      | 19,513.7 μs | 4,119.74 μs | 1,069.88 μs | 16.07 |    0.82 | 2437.5000 | 1500.0000 | 875.0000 | 40511194 B |          NA |
| ParseTypedFromBufferedFileStream          | 100000 | 8      | 21,413.6 μs | 5,286.35 μs | 1,372.85 μs | 17.63 |    1.04 | 2562.5000 | 1593.7500 | 937.5000 | 40513850 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 100000 | 8      | 10,099.1 μs |   764.68 μs |   198.58 μs |  8.32 |    0.17 |  703.1250 |   15.6250 |  15.6250 |          - |          NA |
