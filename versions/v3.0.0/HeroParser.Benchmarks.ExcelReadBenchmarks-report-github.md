```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V45 4.39GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 7.62 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-INMAZI : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

IterationCount=5  RunStrategy=Throughput  WarmupCount=3  

```
| Method                            | Mean     | Error    | StdDev   | Ratio | Gen0      | Gen1     | Gen2     | Allocated | Alloc Ratio |
|---------------------------------- |---------:|---------:|---------:|------:|----------:|---------:|---------:|----------:|------------:|
| ReadWithGeneratedCharBinder       | 29.87 ms | 0.905 ms | 0.235 ms |  1.00 | 1156.2500 | 468.7500 | 218.7500 |  14.32 MB |        1.00 |
| ReadWithFallbackCharToByteAdapter | 29.92 ms | 0.526 ms | 0.081 ms |  1.00 | 1093.7500 | 468.7500 | 218.7500 |  14.07 MB |        0.98 |
