```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
INTEL XEON PLATINUM 8573C 3.00GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 7.41 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-INMAZI : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

IterationCount=5  RunStrategy=Throughput  WarmupCount=3  

```
| Method                                    | Rows   | Fields | Mean        | Error       | StdDev      | Ratio | RatioSD | Gen0      | Gen1      | Gen2     | Allocated  | Alloc Ratio |
|------------------------------------------ |------- |------- |------------:|------------:|------------:|------:|--------:|----------:|----------:|---------:|-----------:|------------:|
| **ParseFromText**                             | **10000**  | **4**      |    **188.4 μs** |     **2.94 μs** |     **0.46 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 10000  | 4      |    408.5 μs |     6.09 μs |     0.94 μs |  2.17 |    0.01 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 10000  | 4      |    611.8 μs |    43.27 μs |    11.24 μs |  3.25 |    0.06 |         - |         - |        - |     1885 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 10000  | 4      |  1,101.2 μs |    78.94 μs |    20.50 μs |  5.85 |    0.10 |  179.6875 |  119.1406 |  74.2188 |  2381662 B |          NA |
| ParseTypedFromBufferedFileStream          | 10000  | 4      |  1,225.8 μs |   142.84 μs |    37.10 μs |  6.51 |    0.18 |  183.5938 |  117.1875 |  74.2188 |  2385920 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 10000  | 4      |  1,721.9 μs |   151.52 μs |    39.35 μs |  9.14 |    0.19 |  103.5156 |    1.9531 |   1.9531 |          - |          NA |
|                                           |        |        |             |             |             |       |         |           |           |          |            |             |
| **ParseFromText**                             | **10000**  | **8**      |    **221.0 μs** |     **1.30 μs** |     **0.34 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 10000  | 8      |    440.4 μs |     4.27 μs |     1.11 μs |  1.99 |    0.01 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 10000  | 8      |    764.3 μs |    42.97 μs |    11.16 μs |  3.46 |    0.05 |         - |         - |        - |     1883 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 10000  | 8      |  2,219.2 μs |   401.08 μs |    62.07 μs | 10.04 |    0.25 |  328.1250 |  304.6875 | 164.0625 |  4066176 B |          NA |
| ParseTypedFromBufferedFileStream          | 10000  | 8      |  2,474.6 μs |   274.03 μs |    71.16 μs | 11.19 |    0.29 |  328.1250 |  292.9688 | 164.0625 |  4070393 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 10000  | 8      |  2,070.9 μs |   202.15 μs |    52.50 μs |  9.37 |    0.22 |   82.0313 |         - |        - |   642219 B |          NA |
|                                           |        |        |             |             |             |       |         |           |           |          |            |             |
| **ParseFromText**                             | **100000** | **4**      |  **2,053.8 μs** |   **153.89 μs** |    **23.81 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 100000 | 4      |  6,730.2 μs |    64.31 μs |    16.70 μs |  3.28 |    0.03 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 100000 | 4      |  5,520.1 μs |   686.79 μs |   178.36 μs |  2.69 |    0.08 |         - |         - |        - |     1900 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 100000 | 4      | 19,094.9 μs | 1,632.65 μs |   423.99 μs |  9.30 |    0.21 | 1781.2500 | 1062.5000 | 750.0000 | 23672779 B |          NA |
| ParseTypedFromBufferedFileStream          | 100000 | 4      | 19,478.1 μs | 1,544.60 μs |   401.13 μs |  9.48 |    0.20 | 1812.5000 | 1093.7500 | 781.2500 | 23677252 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 100000 | 4      | 15,793.1 μs | 1,701.41 μs |   441.85 μs |  7.69 |    0.21 |  812.5000 |         - |        - |  6402481 B |          NA |
|                                           |        |        |             |             |             |       |         |           |           |          |            |             |
| **ParseFromText**                             | **100000** | **8**      |  **2,267.1 μs** |    **65.34 μs** |    **10.11 μs** |  **1.00** |    **0.00** |         **-** |         **-** |        **-** |          **-** |          **NA** |
| ParseFromAsyncStreamReader_MemoryStream   | 100000 | 8      |  4,589.9 μs |    45.95 μs |     7.11 μs |  2.02 |    0.01 |         - |         - |        - |      480 B |          NA |
| ParseFromAsyncStreamReader_File           | 100000 | 8      |  6,370.8 μs | 1,043.95 μs |   271.11 μs |  2.81 |    0.11 |         - |         - |        - |     1925 B |          NA |
| ParseTypedFromBufferedStreamMemory        | 100000 | 8      | 28,637.1 μs | 5,133.79 μs | 1,333.23 μs | 12.63 |    0.54 | 2562.5000 | 1718.7500 | 937.5000 | 40508700 B |          NA |
| ParseTypedFromBufferedFileStream          | 100000 | 8      | 29,010.8 μs | 4,347.36 μs |   672.76 μs | 12.80 |    0.27 | 2593.7500 | 1593.7500 | 968.7500 | 40514799 B |          NA |
| ParseTypedFromBufferedFileAsyncEnumerable | 100000 | 8      | 20,921.5 μs | 1,109.49 μs |   171.69 μs |  9.23 |    0.08 |  625.0000 |         - |        - |  6402439 B |          NA |
