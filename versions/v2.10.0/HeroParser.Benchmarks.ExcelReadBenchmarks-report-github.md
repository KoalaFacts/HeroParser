```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
INTEL XEON PLATINUM 8573C 3.00GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 7.66 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-INMAZI : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

IterationCount=5  RunStrategy=Throughput  WarmupCount=3  

```
| Method                            | Mean     | Error    | StdDev   | Ratio | RatioSD | Gen0      | Gen1     | Gen2     | Allocated | Alloc Ratio |
|---------------------------------- |---------:|---------:|---------:|------:|--------:|----------:|---------:|---------:|----------:|------------:|
| ReadWithGeneratedCharBinder       | 49.23 ms | 3.248 ms | 0.844 ms |  1.00 |    0.00 | 1000.0000 | 454.5455 | 181.8182 |  14.32 MB |        1.00 |
| ReadWithFallbackCharToByteAdapter | 49.63 ms | 0.923 ms | 0.240 ms |  1.01 |    0.02 | 1181.8182 | 545.4545 | 272.7273 |  14.07 MB |        0.98 |
